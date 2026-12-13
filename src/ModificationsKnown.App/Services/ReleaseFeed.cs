using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using ModificationsKnown.Core.Common;

namespace ModificationsKnown.App.Services;

/// <summary>One source owns its ETag, successful release and retry deadline, including across restarts.</summary>
internal sealed class ReleaseFeed(HttpClient http, TimeProvider clock, string? cachePath, string feed, string currentVersion)
{
    private const string OfficialReleasePage = GitHubRelease.LatestPage;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);
    private readonly HttpClient _http = http;
    private readonly TimeProvider _clock = clock;
    private readonly string _feed = feed;
    private readonly bool _manifest = feed == ReleaseManifest.Feed;
    private readonly string CurrentVersion = currentVersion;
    internal bool AllowFallback { get; private set; }
    // Only the single in-flight check reads or writes the cached state.
    private GitHubRelease? _release;
    private bool _receivedReleaseThisSession;
    private readonly string? _cachePath = cachePath;
    private bool _loaded;
    private string? _failureReason;
    private EntityTagHeaderValue? _etag;
    private DateTimeOffset _verifiedAt;
    private DateTimeOffset? _retryAt;
    private int _backoffStep;

    // A failed manifest validation revokes prior installation details, but keeps retry deadlines.
    internal void RequireInstallVerification() => _receivedReleaseThisSession = false;

    internal async Task<AppUpdateCheck> CheckAsync(bool forInstallation)
    {
        if (!_loaded)
        {
            LoadCache();
            _loaded = true;
        }
        var now = _clock.GetUtcNow();
        if (_release is not null && (_verifiedAt > now || now - _verifiedAt >= TimeSpan.FromDays(7)))
        {
            _release = null;
            _etag = null;
            _receivedReleaseThisSession = false;
        }
        if (_retryAt is { } retryAt && retryAt > now)
            return DescribeFailure($"冷却中，沿用上次检查结果，未重新请求{(_manifest ? "更新清单" : "GitHub API")}。{_failureReason}", retryAt);
        var requireBody = forInstallation && !_receivedReleaseThisSession;
        if (!requireBody && _failureReason is null && _release is not null && now - _verifiedAt < CacheLifetime)
        {
            var cached = Describe(_release);
            return cached with { Message = $"上次检查（本地时间 {LocalTime(_verifiedAt)}）：{cached.Message}" };
        }
        AllowFallback = false;
        var result = await RefreshAsync(requireBody).ConfigureAwait(false);
        new GitHubReleaseCache(_feed, _release, _etag?.ToString(), _verifiedAt,
            _failureReason, _retryAt, _backoffStep, AllowFallback).Save(_cachePath);
        return result;
    }

    private async Task<AppUpdateCheck> RefreshAsync(bool requireBody)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_manifest ? 10 : 20));
            var condition = requireBody ? null : _etag;
            var (reply, redirectedTag) = await SendAsync(condition, timeout.Token).ConfigureAwait(false);
            using var response = reply;
            if (_manifest && response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NotModified))
            {
                if ((int)response.StatusCode < 400) throw new JsonException("Incomplete manifest response.");
                AllowFallback = true;
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
                    return Failure("当前发布未提供更新清单。", _clock.GetUtcNow() + CacheLifetime);
                return HttpFailure(response, string.Empty);
            }
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                if (_release is null || condition is null)
                    return Failure("GitHub 返回 304，但此次请求需要完整的 Release 信息。");
                // If-None-Match uses weak comparison, so only compare the opaque tags.
                if ((response.Headers.ETag is { } returned && returned.Tag != condition.Tag) ||
                    (redirectedTag is not null && redirectedTag != _release.Tag))
                {
                    _etag = null;
                    return Failure("GitHub 返回 304，但 ETag 与上次确认的 Release 不符。");
                }
            }
            else
            {
                if (_manifest)
                {
                    var bytes = await ReadManifestAsync(response.Content, timeout.Token).ConfigureAwait(false);
                    _release = ReleaseManifest.Parse(bytes, redirectedTag);
                }
                else
                {
                    var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                    if (response.StatusCode != HttpStatusCode.OK) return HttpFailure(response, body);
                    _release = ParseRelease(body);
                }
                _receivedReleaseThisSession = true;
                _etag = response.Headers.ETag is { Tag: not "*" } newTag ? newTag : null;
            }
            _verifiedAt = _clock.GetUtcNow();
            _retryAt = null;
            _failureReason = null;
            _backoffStep = 0;
            return Describe(_release);
        }
        catch (OperationCanceledException)
        {
            AllowFallback = _manifest;
            return Failure("GitHub 更新检查超时。");
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            AllowFallback = _manifest;
            return Failure("GitHub 网络请求失败。");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            _etag = null;
            _receivedReleaseThisSession = false;
            return Failure(_manifest ? "更新清单无效，已停止自动安装。" : "GitHub 返回的 Release 信息无效。");
        }
    }

    private async Task<(HttpResponseMessage Reply, string? Tag)> SendAsync(EntityTagHeaderValue? condition, CancellationToken token)
    {
        var uri = new Uri(_feed);
        string? tag = null;
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("ModificationsKnown/" + CurrentVersion);
            if (!_manifest) request.Headers.Accept.ParseAdd("application/vnd.github+json");
            if (condition is not null) request.Headers.IfNoneMatch.Add(condition);
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (_manifest && response.RequestMessage?.RequestUri is { } actual && actual != uri)
            {
                response.Dispose();
                throw new JsonException("Unverified manifest redirect.");
            }
            if (!_manifest || response.StatusCode is not (HttpStatusCode.Moved or HttpStatusCode.Redirect or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                return (response, tag);

            using (response)
            {
                if (hop >= 4 || response.Headers.Location is not { } location || !Uri.TryCreate(uri, location, out var next))
                    throw new JsonException("Invalid manifest redirect.");
                tag = ReleaseManifest.CheckRedirect(next, tag);
                uri = next;
            }
        }
    }

    private static async Task<ReadOnlyMemory<byte>> ReadManifestAsync(HttpContent content, CancellationToken token)
    {
        if (content.Headers.ContentLength > ReleaseManifest.MaxBytes) throw new JsonException();
        await using var input = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[ReleaseManifest.MaxBytes + 1];
        var count = await input.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken: token)
            .ConfigureAwait(false);
        if (count > ReleaseManifest.MaxBytes) throw new JsonException();
        return buffer.AsMemory(0, count);
    }

    private AppUpdateCheck HttpFailure(HttpResponseMessage response, string body)
    {
        var status = (int)response.StatusCode;
        var now = _clock.GetUtcNow();
        var headers = response.Headers;
        // Absolute deadlines use GitHub's clock. Persist only the equivalent local deadline.
        DateTimeOffset? Deadline(TimeSpan? delay) => delay is { } value && value > TimeSpan.Zero
            && value <= DateTimeOffset.MaxValue - now ? now + value : null;
        DateTimeOffset? ServerDeadline(DateTimeOffset? at) => headers.Date is { } date
            ? Deadline(at - date - headers.Age.GetValueOrDefault()) : Deadline(at - now);

        var retry = headers.RetryAfter;
        var retryAt = retry?.Delta is { } delta ? Deadline(delta) : ServerDeadline(retry?.Date);
        if (status is not (403 or 429)) return Failure($"GitHub 返回 HTTP {status}，检查失败。", retryAt);

        var remaining = ReadCount(headers, "X-RateLimit-Remaining");
        var message = ErrorMessage(body);
        var secondary = message.Contains("secondary rate limit", StringComparison.OrdinalIgnoreCase)
            || message.Contains("abuse detection", StringComparison.OrdinalIgnoreCase);
        var exceeded = message.Contains("API rate limit exceeded", StringComparison.OrdinalIgnoreCase);
        var primary = remaining == 0 || remaining is null && exceeded && !secondary;
        if (!primary && !exceeded && !secondary && retry is null && status == 403)
            return Failure("GitHub 拒绝访问（HTTP 403）。");

        if ((primary || status == 429 && !secondary && remaining is null && retryAt is null)
            && ReadCount(headers, "X-RateLimit-Reset") is long seconds and <= 253402300799
            && ServerDeadline(DateTimeOffset.FromUnixTimeSeconds(seconds)) is { } resetAt
            && (retryAt is null || resetAt > retryAt))
            retryAt = resetAt;

        var reason = secondary || status == 403 && !primary && !exceeded ? "触发次级限流"
            : primary ? "主配额已用尽" : "请求过于频繁";
        var explanation = primary && !secondary ? "同一公网 IP 的匿名请求会共享额度。" : string.Empty;
        return Failure($"GitHub {reason}（HTTP {status}）。{explanation}", retryAt, limited: true);
    }

    private static long? ReadCount(HttpResponseHeaders headers, string name) =>
        headers.TryGetValues(name, out var values)
        && long.TryParse(values.FirstOrDefault()?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            ? count : null;

    private static string ErrorMessage(string body)
    {
        if (!body.AsSpan().TrimStart().StartsWith("{")) return body;
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
                ? message.GetString()! : string.Empty;
        }
        catch (JsonException) { return string.Empty; }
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
        _retryAt = retryAt;
        return DescribeFailure(reason, retryAt.Value);
    }

    private AppUpdateCheck DescribeFailure(string reason, DateTimeOffset retryAt)
    {
        var message = $"{reason}可于本地时间 {LocalTime(retryAt)} 重试，也可打开官方发布页。";
        if (_release is not null) message += $" 上次确认的 Release 为 {_release.Tag}（{LocalTime(_verifiedAt)}）。";
        return new AppUpdateCheck(false, CurrentVersion, _release?.Tag.TrimStart('v', 'V') ?? string.Empty,
            OfficialReleasePage, null, null, message, retryAt);
    }

    private string LocalTime(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, _clock.LocalTimeZone).ToString("yyyy-MM-dd HH:mm:ss zzz");

    private void LoadCache()
    {
        var entry = GitHubReleaseCache.Read(_cachePath, _feed);
        if (entry is null) return;
        AllowFallback = entry.AllowFallback;
        _release = entry.Release;
        _verifiedAt = entry.VerifiedAt;
        if (EntityTagHeaderValue.TryParse(entry.ETag, out var etag) && etag.Tag != "*") _etag = etag;
        _backoffStep = Math.Clamp(entry.BackoffStep, 0, 4);
        _failureReason = entry.FailureReason;
        if (!string.IsNullOrWhiteSpace(entry.FailureReason)) _retryAt = entry.RetryAt;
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
                : release.Sha256 is null ? " Release 未提供有效的 SHA-256，请打开 Release 页手动下载。" : string.Empty), AssetSize: release.Size);
    }

}
