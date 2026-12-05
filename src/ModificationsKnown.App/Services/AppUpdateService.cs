using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using ModificationsKnown.Core.Common;
using ModificationsKnown.Infrastructure.Storage;

namespace ModificationsKnown.App.Services;

public sealed record AppUpdateCheck(
    bool HasUpdate,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    string? AssetUrl,
    string? AssetSha256,
    string Message,
    DateTimeOffset? RetryAt = null,
    bool RequiresInstallVerification = false);

/// <summary>Checks the stable public GitHub release feed.</summary>
public sealed class AppUpdateService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    public const string OfficialReleasePage = GitHubRelease.LatestPage;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);
    private readonly HttpClient _http;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private Task<AppUpdateCheck>? _inFlight;
    // Only the single in-flight check reads or writes the cached state.
    private GitHubRelease? _release;
    private bool _receivedReleaseThisSession;
    private readonly string? _cachePath;
    private bool _loaded;
    private string? _failureReason;
    private EntityTagHeaderValue? _etag;
    private DateTimeOffset _verifiedAt;
    private AppUpdateCheck? _failure;
    private int _backoffStep;

    public AppUpdateService() : this(Http, TimeProvider.System, Path.Combine(AppPaths.CacheDirectory, "github-stable-release.json")) { }

    public AppUpdateService(HttpClient http, TimeProvider clock, string? cachePath = null)
    {
        _http = http;
        _clock = clock;
        _cachePath = cachePath;
    }

    public string CurrentVersion
    {
        get
        {
            var version = Assembly.GetEntryAssembly()?.GetName().Version;
            return version is null
                ? "0.0.0"
                : $"{version.Major}.{version.Minor}.{version.Build}";
        }
    }

    public async Task<AppUpdateCheck> CheckAsync(CancellationToken cancellationToken = default, bool forInstallation = false)
    {
        AppUpdateCheck result;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task<AppUpdateCheck> check;
            lock (_gate)
            {
                if (_inFlight is null || _inFlight.IsCompleted)
                    _inFlight = Task.Run(() => CheckReleaseAsync(forInstallation));
                check = _inFlight;
            }
            result = await check.WaitAsync(cancellationToken).ConfigureAwait(false);
            // An install may have joined a display-only check of the on-disk cache.
        } while (forInstallation && result.RequiresInstallVerification);
        return result;
    }

    public async Task<AppUpdateCheck> RecheckConfirmedInstallAsync(AppUpdateCheck confirmed)
    {
        var latest = await CheckAsync(forInstallation: true).ConfigureAwait(false);
        if (!latest.HasUpdate) return latest;
        if (confirmed.LatestVersion == latest.LatestVersion && confirmed.ReleaseUrl == latest.ReleaseUrl
            && confirmed.AssetUrl == latest.AssetUrl && string.Equals(confirmed.AssetSha256, latest.AssetSha256, StringComparison.OrdinalIgnoreCase))
            return latest;
        return latest with { AssetUrl = null, AssetSha256 = null, Message = $"Release 或安装文件已变更。请重新确认 v{latest.LatestVersion} 的更新。" };
    }

    private async Task<AppUpdateCheck> CheckReleaseAsync(bool forInstallation)
    {
        if (!_loaded)
        {
            LoadCache();
            _loaded = true;
        }
        var now = _clock.GetUtcNow();
        if (_failure?.RetryAt > now) return _failure;
        var requireBody = forInstallation && !_receivedReleaseThisSession;
        if (!requireBody && _failureReason is null && _release is not null
            && now - _verifiedAt >= TimeSpan.Zero && now - _verifiedAt < CacheLifetime)
        {
            var cached = Describe(_release);
            return cached with { Message = $"上次检查（本地时间 {LocalTime(_verifiedAt)}）：{cached.Message}" };
        }
        var result = await RefreshAsync(requireBody).ConfigureAwait(false);
        new GitHubReleaseCache(GitHubRelease.LatestFeed, _release, _etag?.ToString(), _verifiedAt,
            _failureReason, _failure?.RetryAt, _backoffStep).Save(_cachePath);
        return result;
    }

    private async Task<AppUpdateCheck> RefreshAsync(bool requireBody)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, GitHubRelease.LatestFeed);
            request.Headers.UserAgent.ParseAdd("ModificationsKnown/" + CurrentVersion);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            if (!requireBody && _etag is not null) request.Headers.IfNoneMatch.Add(_etag);

            using var response = await _http.SendAsync(request).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                if (_release is null || request.Headers.IfNoneMatch.Count == 0)
                    return Failure("GitHub 返回 304，但此次请求需要完整的 Release 信息。");
                if (response.Headers.ETag is { Tag: not "*" } newTag) _etag = newTag;
            }
            else
            {
                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK) return HttpFailure(response, body);
                _release = ParseRelease(body);
                _receivedReleaseThisSession = true;
                _etag = response.Headers.ETag is { Tag: not "*" } newTag ? newTag : null;
            }
            _verifiedAt = _clock.GetUtcNow();
            _failure = null;
            _failureReason = null;
            _backoffStep = 0;
            return Describe(_release);
        }
        catch (OperationCanceledException)
        {
            return Failure("GitHub 更新检查超时。");
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            return Failure($"GitHub 网络请求失败：{error.Message}");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return Failure("GitHub 返回的 Release 信息无效。");
        }
    }

    private AppUpdateCheck HttpFailure(HttpResponseMessage response, string body)
    {
        var status = (int)response.StatusCode;
        var now = _clock.GetUtcNow();
        var retry = response.Headers.RetryAfter;
        var retryAt = retry?.Date ?? (retry?.Delta is { } delay && delay <= DateTimeOffset.MaxValue - now ? now + delay : null);
        if (status is not (403 or 429)) return Failure($"GitHub 返回 HTTP {status}，检查失败。", retryAt);

        var exhausted = response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0");
        var secondary = body.Contains("secondary rate limit", StringComparison.OrdinalIgnoreCase)
            || body.Contains("abuse detection", StringComparison.OrdinalIgnoreCase);
        var primary = exhausted || body.Contains("API rate limit exceeded", StringComparison.OrdinalIgnoreCase);
        if (!primary && !secondary && retry is null && status == 403)
            return Failure("GitHub 拒绝访问（HTTP 403）。");

        if ((primary || status == 429 && !secondary && remaining is null)
            && response.Headers.TryGetValues("X-RateLimit-Reset", out var reset)
            && long.TryParse(reset.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            && seconds is >= 0 and <= 253402300799)
        {
            var resetAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
            if (retryAt is null || resetAt > retryAt && primary) retryAt = resetAt;
        }
        var reason = secondary || status == 403 && !primary ? "触发次级限流"
            : primary ? "主配额已用尽" : "请求过于频繁";
        return Failure($"GitHub {reason}（HTTP {status}）。", retryAt, limited: true);
    }

    private AppUpdateCheck Failure(string reason, DateTimeOffset? retryAt = null, bool limited = false)
    {
        var now = _clock.GetUtcNow();
        if (retryAt is null || retryAt <= now)
        {
            var seconds = (limited ? 60 : 15) * (1 << _backoffStep);
            retryAt = now.AddSeconds(seconds);
            _backoffStep = Math.Min(_backoffStep + 1, 4);
        }
        _failureReason = reason;
        var message = $"{reason}可于本地时间 {LocalTime(retryAt.Value)} 重试。";
        if (_release is not null) message += $" 上次确认的 Release 为 {_release.Tag}（{LocalTime(_verifiedAt)}）。";
        return _failure = new AppUpdateCheck(false, CurrentVersion, _release?.Tag.TrimStart('v', 'V') ?? string.Empty,
            OfficialReleasePage, null, null, message, retryAt);
    }

    private string LocalTime(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, _clock.LocalTimeZone).ToString("yyyy-MM-dd HH:mm:ss zzz");

    private void LoadCache()
    {
        var now = _clock.GetUtcNow();
        var entry = GitHubReleaseCache.Read(_cachePath, now);
        if (entry is null) return;
        _release = entry.Release;
        _verifiedAt = entry.VerifiedAt;
        if (EntityTagHeaderValue.TryParse(entry.ETag, out var etag) && etag.Tag != "*") _etag = etag;
        _backoffStep = Math.Clamp(entry.BackoffStep, 0, 4);
        _failureReason = entry.FailureReason;
        if (entry.RetryAt > now && !string.IsNullOrWhiteSpace(entry.FailureReason))
            Failure(entry.FailureReason, entry.RetryAt);
    }

    private static GitHubRelease ParseRelease(string body)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (!root.TryGetProperty("tag_name", out var tag) || !GitHubRelease.IsValidTag(tag.GetString())
            || root.TryGetProperty("draft", out var draft) && draft.GetBoolean()
            || root.TryGetProperty("prerelease", out var preview) && preview.GetBoolean())
            throw new JsonException("Expected a tagged stable release.");

        var releaseTag = tag.GetString()!;
        var page = root.TryGetProperty("html_url", out var html) ? html.GetString() : null;

        string? assetUrl = null;
        string? assetSha256 = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            var selected = assets.EnumerateArray()
                .Select(asset => new
                {
                    Url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null,
                    Name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty,
                    Digest = asset.TryGetProperty("digest", out var d) ? d.GetString() : null
                })
                .Where(asset => GitHubRelease.IsAssetForTag(asset.Url, releaseTag) && asset.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(asset => asset.Name.Contains("win-x64", StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();
            assetUrl = selected?.Url;
            if (selected?.Digest?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) == true)
            {
                var hex = selected.Digest["sha256:".Length..];
                if (GitHubRelease.IsSha256(hex)) assetSha256 = hex;
            }
        }
        var expectedPage = GitHubRelease.Pages + "tag/" + releaseTag;
        var releasePage = string.Equals(page, expectedPage, StringComparison.Ordinal) ? expectedPage : OfficialReleasePage;
        return new GitHubRelease(releaseTag, releasePage, assetUrl, assetSha256);
    }

    private AppUpdateCheck Describe(GitHubRelease release)
    {
        var latest = release.Tag.TrimStart('v', 'V');
        if (!VersionText.IsNewer(latest, CurrentVersion))
            return new AppUpdateCheck(false, CurrentVersion, latest, release.Page, null, null,
                $"没有更新的稳定版（当前 v{CurrentVersion}，最新 Release 为 v{latest}）。");
        if (!_receivedReleaseThisSession)
            return new AppUpdateCheck(true, CurrentVersion, latest, release.Page, null, null,
                $"缓存中有新版本 v{latest}。安装前将向 GitHub 核对资产和 SHA-256。", RequiresInstallVerification: true);
        return new AppUpdateCheck(true, CurrentVersion, latest, release.Page, release.AssetUrl, release.Sha256,
            $"发现新版本 v{latest}（当前 v{CurrentVersion}）。" +
            (release.AssetUrl is null ? " 这个 Release 没有可自动安装的 exe，请打开 Release 页。"
                : release.Sha256 is null ? " Release 未提供有效的 SHA-256，请打开 Release 页手动下载。" : string.Empty));
    }

    public async Task<bool> DownloadAsync(
        string url,
        string destination,
        string? expectedSha256 = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!GitHubRelease.IsSha256(expectedSha256)) return false;
        bool created = false, verified = false;
        try
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return false;

            var total = response.Content.Headers.ContentLength;
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            created = true;
            var buffer = new byte[81920];
            long copied = 0;
            int read;
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(
                System.Security.Cryptography.HashAlgorithmName.SHA256);
            while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                hash.AppendData(buffer, 0, read);
                copied += read;
                if (total is > 0) progress?.Report(copied / (double)total.Value);
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            var actual = Convert.ToHexString(hash.GetHashAndReset());
            verified = string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
            return verified;
        }
        catch
        {
            verified = false;
            return false;
        }
        finally
        {
            if (created && !verified)
            {
                try { File.Delete(destination); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
