using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using ModificationsKnown.App.Services;
using ModificationsKnown.Infrastructure.Nexus;

namespace ModificationsKnown.App.Tests;

public sealed class InstalledUpdateBatchTests
{
    private const string Domain = "scavprototype";

    [Fact]
    public async Task Duplicate_targets_and_multi_file_mods_share_two_request_slots()
    {
        using var fixture = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Network.BeforeReply = async (path, token) =>
        {
            if (!path.EndsWith("/files")) return;
            if (fixture.Network.Paths.Count == 2) entered.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        var targets = new[] { Target(1), Target(1), Target(2), Target(3) };
        var check = fixture.Batch.CheckAsync(targets, default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, fixture.Network.Paths.Count);
        }
        finally { release.TrySetResult(); }
        var result = await check;
        Assert.Equal(2, fixture.Network.Peak);
        Assert.Equal(9, fixture.Network.Paths.Count);
        Assert.Equal("new-1", result.Completed[Target(1)]!.Version.GameScopedId);
        await fixture.Batch.CheckAsync(targets, default);
        Assert.Equal(9, fixture.Network.Paths.Count);
    }

    [Fact]
    public async Task Activity_filters_only_known_targets_inside_window_with_a_valid_list()
    {
        using var fixture = new Fixture();
        await fixture.Batch.CheckAsync([Target(1), Target(2)], default);
        Assert.DoesNotContain(fixture.Network.Paths, path => path.Contains("updated.json"));
        fixture.Clock.Advance(TimeSpan.FromDays(2));
        fixture.Network.Paths.Clear();
        fixture.Network.Activity = "[{\"mod_id\":2}]";
        await fixture.Batch.CheckAsync([Target(1), Target(2) with { GameScopedId = "02" }, Target(3)], default);
        Assert.Contains($"/v1/games/{Domain}/mods/updated.json?period=1w", fixture.Network.Paths);
        Assert.DoesNotContain("/v3/mods/1/files", fixture.Network.Paths);
        Assert.Contains("/v3/mods/2/files", fixture.Network.Paths);
        Assert.Contains("/v3/mods/3/files", fixture.Network.Paths);

        fixture.Clock.Advance(TimeSpan.FromHours(1));
        fixture.Network.Paths.Clear();
        fixture.Network.Activity = "[{\"wrong_field\":1}]";
        await fixture.Batch.CheckAsync([Target(1), Target(2)], default);
        Assert.Contains("/v3/mods/1/files", fixture.Network.Paths);
        Assert.Contains("/v3/mods/2/files", fixture.Network.Paths);

        fixture.Clock.Advance(TimeSpan.FromDays(31));
        fixture.Network.Paths.Clear();
        await fixture.Batch.CheckAsync([Target(1)], default);
        Assert.DoesNotContain(fixture.Network.Paths, path => path.Contains("updated.json"));
        Assert.Contains("/v3/mods/1/files", fixture.Network.Paths);
    }

    [Fact]
    public async Task Repeated_inactive_feeds_cannot_extend_the_exact_lookup_deadline()
    {
        using var fixture = new Fixture();
        await fixture.Batch.CheckAsync([Target(1)], default);
        fixture.Clock.Advance(TimeSpan.FromDays(26));
        fixture.Network.Paths.Clear();
        await fixture.Batch.CheckAsync([Target(1)], default);
        Assert.Equal($"/v1/games/{Domain}/mods/updated.json?period=1m", Assert.Single(fixture.Network.Paths));
        fixture.Clock.Advance(TimeSpan.FromDays(2));
        fixture.Network.Paths.Clear();
        await fixture.Batch.CheckAsync([Target(1)], default);
        Assert.Contains("/v3/mods/1/files", fixture.Network.Paths);
    }

    [Theory]
    [InlineData(Domain, null)]
    [InlineData("unknown", "fake")]
    public async Task No_key_or_unknown_game_uses_full_lookup_after_ttl(string game, string? key)
    {
        using var fixture = new Fixture(key);
        var target = Target(1) with { Domain = game };
        await fixture.Batch.CheckAsync([target], default);
        fixture.Clock.Advance(TimeSpan.FromHours(1));
        fixture.Network.Paths.Clear();
        await fixture.Batch.CheckAsync([target], default);
        Assert.DoesNotContain(fixture.Network.Paths, path => path.Contains("updated.json"));
        Assert.Contains("/v3/mods/1/files", fixture.Network.Paths);
    }

    [Fact]
    public async Task Rate_limited_activity_feed_never_falls_through_to_precise_requests()
    {
        using var fixture = new Fixture();
        await fixture.Batch.CheckAsync([Target(1)], default);
        fixture.Clock.Advance(TimeSpan.FromHours(1));
        fixture.Network.Paths.Clear();
        fixture.Network.ThrottledPath = $"/v1/games/{Domain}/mods/updated.json?period=1d";
        var result = await fixture.Batch.CheckAsync([Target(1), Target(2)], default);
        Assert.Equal(fixture.Network.ThrottledPath, Assert.Single(fixture.Network.Paths));
        Assert.Empty(result.Completed);
        Assert.NotNull(result.RetryAt);
    }

    [Fact]
    public async Task Throttling_drains_workers_and_respects_retry_after_while_retaining_finished_checks()
    {
        using var fixture = new Fixture();
        var thirdStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Network.BeforeReply = async (path, token) =>
        {
            if (path == "/v3/mods/2/files") await thirdStarted.Task.WaitAsync(token);
            if (path == "/v3/mods/3/files")
            {
                thirdStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
        };
        fixture.Network.ThrottledPath = "/v3/mods/2/files";
        var targets = new[] { Target(1), Target(2), Target(3), Target(4) };
        var result = await fixture.Batch.CheckAsync(targets, default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(result.Completed);
        Assert.Equal("new-1", result.Completed[Target(1)]!.Version.GameScopedId);
        Assert.DoesNotContain("/v3/mods/4/files", fixture.Network.Paths);
        Assert.Equal(fixture.Clock.GetUtcNow().AddSeconds(90), result.RetryAt);
        fixture.Network.Paths.Clear();
        fixture.Clock.Advance(TimeSpan.FromSeconds(80));
        await fixture.Batch.CheckAsync(targets, default);
        Assert.Empty(fixture.Network.Paths);
        fixture.Clock.Advance(TimeSpan.FromSeconds(11));
        fixture.Network.BeforeReply = null;
        fixture.Network.ThrottledPath = null;
        await fixture.Batch.CheckAsync(targets, default);
        Assert.DoesNotContain("/v3/mods/1/files", fixture.Network.Paths);
        Assert.Contains("/v3/mods/2/files", fixture.Network.Paths);
    }

    [Fact]
    public async Task Conflicting_remote_uids_stay_unresolved_and_clock_rollback_forces_lookup()
    {
        using var fixture = new Fixture();
        var first = Target(1);
        await fixture.Batch.CheckAsync([first], default);
        fixture.Clock.Advance(TimeSpan.FromMinutes(-1));
        fixture.Network.Paths.Clear();
        await fixture.Batch.CheckAsync([first], default);
        Assert.Contains("/v3/mods/1/files", fixture.Network.Paths);
        fixture.Network.Paths.Clear();
        var ambiguous = await fixture.Batch.CheckAsync([first, first with { ModUid = "other" }], default);
        Assert.Empty(ambiguous.Completed);
        Assert.Empty(fixture.Network.Paths);
    }

    [Fact]
    public async Task Search_limit_stops_its_fallback_and_blocks_http_from_otherClient_operations()
    {
        using var fixture = new Fixture();
        fixture.Network.ThrottledPath = "/v2/graphql";
        var query = new ModificationsKnown.Core.Nexus.NexusSearchQuery("test");
        var error = await Assert.ThrowsAsync<ModificationsKnown.Core.Nexus.NexusApiException>(() =>
            fixture.Client.SearchModsAsync(Domain, query));
        Assert.Equal(429, error.StatusCode);
        await Assert.ThrowsAsync<ModificationsKnown.Core.Nexus.NexusApiException>(() =>
            fixture.Client.GetNxmDownloadLinksAsync(Domain, 1, 2, null, null));
        var result = await fixture.Batch.CheckAsync([Target(1)], default);
        Assert.NotNull(result.RetryAt);
        Assert.Equal("/v2/graphql", Assert.Single(fixture.Network.Paths));
        fixture.Clock.Advance(TimeSpan.FromSeconds(91));
        await fixture.Batch.CheckAsync([Target(1)], default);
        Assert.Contains("/v3/mods/1/files", fixture.Network.Paths);
    }

    [Fact]
    public async Task Caller_cancellation_releases_inflight_requests_and_a_retry_can_complete()
    {
        using var fixture = new Fixture();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Network.BeforeReply = async (_, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        using var cancel = new CancellationTokenSource();
        var check = fixture.Batch.CheckAsync([Target(1)], cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
        fixture.Network.BeforeReply = null;
        var retry = await fixture.Batch.CheckAsync([Target(1)], default);
        Assert.Equal("new-1", retry.Completed[Target(1)]!.Version.GameScopedId);
    }

    private static NexusUpdateTarget Target(int id) => new(Domain, id.ToString(), id.ToString());

    internal sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan elapsed) => _now += elapsed;
    }

    private sealed class Fixture : IDisposable
    {
        public Clock Clock { get; } = new();
        public Network Network { get; } = new();
        public NexusModsClient Client { get; }
        public InstalledUpdateBatch Batch { get; }
        public Fixture(string? key = "fake")
        {
            Client = new NexusModsClient(() => key, httpClient: new HttpClient(Network), clock: Clock);
            Batch = new InstalledUpdateBatch(Client, new ModUpdateResolver(Client, null!), Clock);
        }
        public void Dispose() => Client.Dispose();
    }

    private sealed class Network : HttpMessageHandler
    {
        public ConcurrentQueue<string> Paths { get; } = new();
        public Func<string, CancellationToken, Task>? BeforeReply { get; set; }
        public string Activity { get; set; } = "[]";
        public string? ThrottledPath { get; set; }
        private int _active;
        public int Peak { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.PathAndQuery;
            lock (Paths)
            {
                Paths.Enqueue(path);
                Peak = Math.Max(Peak, ++_active);
            }
            try
            {
                if (BeforeReply is not null) await BeforeReply(path, token);
                if (path == ThrottledPath)
                {
                    var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    response.Headers.RetryAfter = new(TimeSpan.FromSeconds(90));
                    return response;
                }
                string json;
                var id = path.Split('/')[3];
                if (path.Contains("updated.json")) json = Activity;
                else if (path.EndsWith("/files"))
                    json = JsonSerializer.Serialize(new { data = new { mod_files = new[] { new { id = "old-" + id }, new { id = "new-" + id } } } });
                else
                    json = JsonSerializer.Serialize(new { data = new { versions = new[] { new { game_scoped_id = id, version = id.StartsWith("new-") ? "3.0" : "2.0" } } } });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            }
            finally { lock (Paths) _active--; }
        }
    }
}
