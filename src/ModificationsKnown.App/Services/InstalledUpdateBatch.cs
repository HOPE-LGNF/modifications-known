using System.Collections.Concurrent;
using ModificationsKnown.Core.Games;
using ModificationsKnown.Core.Nexus;

namespace ModificationsKnown.App.Services;

public sealed record NexusUpdateTarget(string Domain, string GameScopedId, string ModUid)
{
    internal (string Domain, string Id) RemoteId => (Domain.Trim().ToLowerInvariant(),
        long.TryParse(GameScopedId, out var numericId) && numericId > 0
            ? numericId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : GameScopedId.Trim());
}

/// <summary>Only successful checks appear in Completed. A successful null means no file.</summary>
public sealed record InstalledUpdateResult(IReadOnlyDictionary<NexusUpdateTarget, LatestFile?> Completed, DateTimeOffset? RetryAt);

public sealed class InstalledUpdateBatch(INexusModsClient client, ModUpdateResolver resolver, TimeProvider clock)
{
    private sealed record Entry(string ModUid, DateTimeOffset ResolvedAt, DateTimeOffset CheckedAt, LatestFile? Latest);
    internal static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FeedWindow = TimeSpan.FromDays(28);
    private readonly Dictionary<(string, string), Entry> _cache = [];
    private readonly SemaphoreSlim _batchGate = new(1, 1);
    private readonly object _cooldownLock = new();
    private DateTimeOffset _retryAt;

    public DateTimeOffset RecordRateLimit(NexusApiException exception)
    {
        var until = exception.GetRetryAt(clock.GetUtcNow());
        lock (_cooldownLock)
        {
            if (until > _retryAt) _retryAt = until;
            return _retryAt;
        }
    }

    public async Task<InstalledUpdateResult> CheckAsync(IReadOnlyList<NexusUpdateTarget> targets, CancellationToken token)
    {
        await _batchGate.WaitAsync(token).ConfigureAwait(false);
        try { return await CheckCoreAsync(targets, token).ConfigureAwait(false); }
        finally { _batchGate.Release(); }
    }

    private async Task<InstalledUpdateResult> CheckCoreAsync(IReadOnlyList<NexusUpdateTarget> targets, CancellationToken token)
    {
        var started = clock.GetUtcNow();
        foreach (var id in _cache.Where(pair => started < pair.Value.CheckedAt || started - pair.Value.ResolvedAt >= FeedWindow).Select(pair => pair.Key).ToList())
            _cache.Remove(id);
        var groups = targets.GroupBy(target => target.RemoteId).ToList();
        var unique = groups.Where(group => group.Select(target => target.ModUid)
                .Where(uid => !string.IsNullOrWhiteSpace(uid)).Distinct().Take(2).Count() <= 1)
            .Select(group => group.FirstOrDefault(target => !string.IsNullOrWhiteSpace(target.ModUid)) ?? group.First());
        var completed = new ConcurrentDictionary<(string, string), Entry>();
        var pending = new List<NexusUpdateTarget>();
        foreach (var target in unique)
        {
            if (_cache.TryGetValue(target.RemoteId, out var entry) && entry.ModUid == target.ModUid
                && started - entry.CheckedAt < FreshFor)
                completed[target.RemoteId] = entry;
            else
                pending.Add(target);
        }

        DateTimeOffset? retryAt;
        lock (_cooldownLock) retryAt = _retryAt > started ? _retryAt : null;
        if (retryAt is null)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                foreach (var domain in pending.GroupBy(target => target.RemoteId.Domain))
                    await ReuseInactiveAsync(domain.Key, domain, completed, started, stop.Token).ConfigureAwait(false);

                var candidates = pending.Where(target => !completed.ContainsKey(target.RemoteId));
                var options = new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = stop.Token };
                await Parallel.ForEachAsync(candidates, options, async (target, ct) =>
                {
                    try
                    {
                        var match = new NexusMatch(string.Empty, target.GameScopedId, target.ModUid);
                        var latest = await resolver.ResolveLatestAsync(match, ct, target.Domain).ConfigureAwait(false);
                        completed[target.RemoteId] = new Entry(target.ModUid, started, started, latest);
                    }
                    catch (NexusApiException ex) when (ex.StatusCode == 429)
                    {
                        RecordRateLimit(ex);
                        stop.Cancel();
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                        // Leave this target unresolved so the page retains its last result.
                    }
                }).ConfigureAwait(false);
            }
            catch (NexusApiException ex) when (ex.StatusCode == 429) { RecordRateLimit(ex); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && !token.IsCancellationRequested) { }
            lock (_cooldownLock) retryAt = _retryAt > started ? _retryAt : null;
        }

        token.ThrowIfCancellationRequested();
        var result = new Dictionary<NexusUpdateTarget, LatestFile?>();
        foreach (var group in groups)
        {
            if (!completed.TryGetValue(group.Key, out var entry))
            {
                _cache.Remove(group.Key);
                continue;
            }
            _cache[group.Key] = entry;
            foreach (var target in group)
                if (string.IsNullOrWhiteSpace(target.ModUid) || target.ModUid == entry.ModUid)
                    result[target] = entry.Latest;
        }
        return new InstalledUpdateResult(result, retryAt);
    }

    private async Task ReuseInactiveAsync(string domain, IEnumerable<NexusUpdateTarget> targets,
        ConcurrentDictionary<(string, string), Entry> completed, DateTimeOffset started, CancellationToken token)
    {
        if (!KnownGameProfiles.All.Any(profile => profile.NexusDomain.Equals(domain, StringComparison.OrdinalIgnoreCase))) return;
        var eligible = targets.Where(target => long.TryParse(target.GameScopedId, out var id) && id > 0
            && _cache.TryGetValue(target.RemoteId, out var entry) && entry.ModUid == target.ModUid).ToList();
        if (eligible.Count == 0) return;
        var age = eligible.Max(target => started - _cache[target.RemoteId].CheckedAt);
        var period = age <= TimeSpan.FromDays(1) ? "1d" : age <= TimeSpan.FromDays(7) ? "1w" : "1m";
        IReadOnlySet<string>? active;
        try { active = await client.GetRecentlyUpdatedIdsAsync(domain, period, token).ConfigureAwait(false); }
        catch (NexusApiException ex) when (ex.StatusCode == 429) { throw; }
        catch (Exception) when (!token.IsCancellationRequested) { return; }
        if (active is null) return;
        foreach (var target in eligible.Where(target => !active.Contains(target.RemoteId.Id)))
            completed[target.RemoteId] = _cache[target.RemoteId] with { CheckedAt = started };
    }
}
