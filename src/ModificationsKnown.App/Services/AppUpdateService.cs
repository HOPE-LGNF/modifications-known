using System.Net.Http;
using System.Reflection;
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
    bool RequiresInstallVerification = false,
    long? AssetSize = null,
    string? VerifiedKeyId = null)
{
    public bool CanInstall => HasUpdate && (RequiresInstallVerification || HasVerifiedAsset);
    public bool HasVerifiedAsset => HasUpdate && VerifiedKeyId is not null && AssetUrl is not null &&
        AssetSize is > 0 && GitHubRelease.IsSha256(AssetSha256);
}

/// <summary>Checks the stable public GitHub release feed.</summary>
public sealed class AppUpdateService
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    public const string OfficialReleasePage = GitHubRelease.LatestPage;
    private static readonly HttpClient ManifestHttp = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    private readonly HttpClient _http;
    private readonly ReleaseFeed _manifest;
    private readonly ReleaseFeed _api;
    private readonly object _gate = new();
    private Task<AppUpdateCheck>? _inFlight;

    public AppUpdateService() : this(Http, TimeProvider.System,
        Path.Combine(AppPaths.CacheDirectory, "github-stable-release.json"), ManifestHttp) { }

    /// <summary>The manifest transport must expose 3xx responses so each redirect can be checked.</summary>
    public AppUpdateService(HttpClient http, TimeProvider clock, string? cachePath = null, HttpClient? manifestHttp = null,
        IEnumerable<string>? trustedPublicPems = null)
    {
        _http = http;
        // Reuse the existing API cache, but never let its quota block a newly published attachment.
        _api = new ReleaseFeed(http, clock, cachePath, GitHubRelease.LatestFeed, CurrentVersion, []);
        _manifest = new ReleaseFeed(manifestHttp ?? http, clock, Path.ChangeExtension(cachePath, "manifest.json"),
            ReleaseManifest.Feed, CurrentVersion, (trustedPublicPems ?? UpdateTrust.EmbeddedKeys()).ToArray());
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
        if (!latest.HasVerifiedAsset) return latest;
        if (confirmed.HasVerifiedAsset && confirmed.VerifiedKeyId == latest.VerifiedKeyId &&
            confirmed.LatestVersion == latest.LatestVersion && confirmed.ReleaseUrl == latest.ReleaseUrl
            && confirmed.AssetUrl == latest.AssetUrl && confirmed.AssetSize == latest.AssetSize &&
            string.Equals(confirmed.AssetSha256, latest.AssetSha256, StringComparison.OrdinalIgnoreCase))
            return latest;
        return latest with { AssetUrl = null, AssetSha256 = null, AssetSize = null, VerifiedKeyId = null, Message = $"版本、签名密钥或安装文件已变更。请重新确认 v{latest.LatestVersion} 的更新。" };
    }

    private async Task<AppUpdateCheck> CheckReleaseAsync(bool forInstallation)
    {
        var primary = await _manifest.CheckAsync(forInstallation).ConfigureAwait(false);
        if (!_manifest.AllowFallback) return primary;
        var legacy = await _api.CheckAsync(forInstallation).ConfigureAwait(false);
        return legacy with { Message = legacy.Message + "（清单不可用，使用 GitHub API 兼容模式）" };
    }

    public async Task<bool> DownloadAsync(
        string url,
        string destination,
        string? expectedSha256 = null,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default,
        long? expectedSize = null)
    {
        if (!GitHubRelease.IsSha256(expectedSha256) || expectedSize is <= 0) return false;
        bool created = false, verified = false;
        try
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return false;

            var total = response.Content.Headers.ContentLength;
            if (expectedSize.HasValue && total.HasValue && expectedSize != total) return false;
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
                if (expectedSize.HasValue && copied + read > expectedSize) return false;
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                hash.AppendData(buffer, 0, read);
                copied += read;
                if (total is > 0) progress?.Report(copied / (double)total.Value);
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            var actual = Convert.ToHexString(hash.GetHashAndReset());
            verified = (!expectedSize.HasValue || copied == expectedSize) &&
                       string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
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
