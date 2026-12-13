using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Avalonia.Headless.XUnit;
using ModificationsKnown.App.Services;
using ModificationsKnown.App.ViewModels;
using ModificationsKnown.Core.Updates;
using ModificationsKnown.Infrastructure.Windows;

namespace ModificationsKnown.App.Tests;

public sealed class AppUpdateServiceTests : IDisposable
{
    private const string ReleasePage = "https://github.com/HOPE-LGNF/modifications-known/releases/tag/v900.0.0";
    private const string AssetUrl = "https://github.com/HOPE-LGNF/modifications-known/releases/download/v900.0.0/MK-win-x64.exe";
    private const string Digest = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private readonly Clock _clock = new();

    [Fact]
    public async Task Fresh_api_cache_and_304_keep_only_the_stable_version_and_manual_page()
    {
        var requests = 0;
        using var client = new HttpClient(new Handler(request =>
        {
            Assert.Equal("/repos/HOPE-LGNF/modifications-known/releases/latest", request.RequestUri!.AbsolutePath);
            if (++requests == 1)
            {
                Assert.Empty(request.Headers.IfNoneMatch);
                var release = Release();
                release.Headers.ETag = new EntityTagHeaderValue("\"v900\"", isWeak: true);
                return Task.FromResult(release);
            }
            Assert.Equal("W/\"v900\"", Assert.Single(request.Headers.IfNoneMatch).ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
        }));
        var service = new AppUpdateService(client, _clock);
        var first = await service.CheckAsync();
        AssertManualRelease(first);
        AssertManualRelease(await service.CheckAsync());
        Assert.Equal(1, requests);

        _clock.Advance(TimeSpan.FromMinutes(10));
        var revalidated = await service.CheckAsync();
        AssertManualRelease(revalidated);
        AssertManualRelease(await service.CheckAsync(forInstallation: true));
        Assert.Equal(2, requests);
    }

    private static void AssertManualRelease(AppUpdateCheck check)
    {
        Assert.True(check.HasUpdate);
        Assert.Equal(ReleasePage, check.ReleaseUrl);
        Assert.Equal("900.0.0", check.LatestVersion);
        Assert.False(check.CanInstall);
        Assert.False(check.RequiresInstallVerification);
        Assert.Null(check.VerifiedKeyId);
        Assert.Null(check.AssetUrl);
        Assert.Null(check.AssetSha256);
        Assert.Null(check.AssetSize);
    }

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mk-update-test-" + Guid.NewGuid().ToString("N"));
    private string CachePath => Path.Combine(_directory, "stable.json");

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [AvaloniaFact]
    public async Task Manual_checks_hide_stale_install_and_explain_cooldown_until_retry()
    {
        var calls = 0;
        var reply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new Handler(request =>
        {
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("apikey"));
            return ++calls == 2 ? reply.Task : Task.FromResult(Release());
        }));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var manifest = new HttpClient(new SignedHandler(key, _ =>
        {
            if (calls > 0) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            calls++;
            return Task.FromResult(Manifest());
        }));
        var shell = new FakeAppShell(new FakeAppSettingsService());
        using var monitor = new GameProcessMonitor(shell.Game);
        var page = new SettingsViewModel(shell, shell.Settings, null!, null!, new FakeFilePickerService(),
            new FakeAppLogger(), new NxmProtocolRegistrar(), null!, null!, null!, monitor,
            new AppUpdateService(client, _clock, CachePath, manifestHttp: manifest,
                trustedPublicPems: [key.ExportSubjectPublicKeyInfoPem()]));
        await page.CheckAppUpdateCommand.ExecuteAsync(null);
        Assert.True(page.AppUpdateAvailable);
        _clock.Advance(TimeSpan.FromMinutes(5));
        var checking = page.CheckAppUpdateCommand.ExecuteAsync(null);
        Assert.True(page.IsCheckingAppUpdate);
        var staleInstallVisible = page.AppUpdateAvailable;
        var limited = new HttpResponseMessage(HttpStatusCode.Forbidden);
        limited.Headers.Add("X-RateLimit-Remaining", "0");
        reply.SetResult(limited);
        await checking;
        Assert.False(staleInstallVisible);
        Assert.False(page.IsCheckingAppUpdate);
        Assert.False(page.AppUpdateAvailable);
        Assert.Contains("主配额", page.AppUpdateStatus);
        Assert.Contains("同一公网 IP", page.AppUpdateStatus);
        Assert.DoesNotContain("未重新请求", page.AppUpdateStatus);
        await page.CheckAppUpdateCommand.ExecuteAsync(null);
        Assert.Contains("未重新请求", page.AppUpdateStatus);
        Assert.Contains("本地时间", page.AppUpdateStatus);
        Assert.True(page.OpenReleasePageCommand.CanExecute(null));
        Assert.Equal(2, calls);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await page.CheckAppUpdateCommand.ExecuteAsync(null);
        Assert.Equal(3, calls);
        Assert.False(page.AppUpdateAvailable);
        Assert.Contains("900.0.0", page.AppUpdateStatus);
        Assert.True(page.OpenReleasePageCommand.CanExecute(null));
        Assert.DoesNotContain("主配额", page.AppUpdateStatus);
    }

    [Fact]
    public async Task Simultaneous_callers_share_one_request_and_can_cancel_independently()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var client = new HttpClient(new Handler(_ =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            return reply.Task;
        }));
        var service = new AppUpdateService(client, _clock);
        using var cancellation = new CancellationTokenSource();
        var first = service.CheckAsync(cancellation.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = service.CheckAsync();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        reply.SetResult(Release());
        Assert.True((await second).HasUpdate);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(403, "Forbidden", "7", null, "拒绝访问", 15)]
    [InlineData(403, "", "0", null, "主配额", 240)]
    [InlineData(403, "API rate limit exceeded", null, null, "主配额", 60)]
    [InlineData(403, "You have exceeded a secondary rate limit.", "7", null, "次级限流", 60)]
    [InlineData(403, "", "7", "120", "次级限流", 120)]
    [InlineData(429, "", null, "date", "请求过于频繁", 95)]
    [InlineData(429, "", null, "invalid", "请求过于频繁", 60)]
    [InlineData(429, "", "0", "120", "主配额", 240)]
    [InlineData(503, "", null, "35", "503", 35)]
    public async Task Failed_response_keeps_its_http_status_and_cools_down_until_local_retry(
        int status, string body, string? remaining, string? retry, string reason, int seconds)
    {
        var now = _clock.GetUtcNow();
        int calls = 0;
        using var client = new HttpClient(new Handler(_ =>
        {
            if (++calls > 1) return Task.FromResult(Release());
            var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) };
            if (remaining is not null)
            {
                response.Headers.Add("X-RateLimit-Remaining", remaining);
                response.Headers.Add("X-RateLimit-Reset", now.AddMinutes(4).ToUnixTimeSeconds().ToString());
            }
            if (retry is not null) response.Headers.TryAddWithoutValidation("Retry-After", retry == "date" ? now.AddSeconds(95).ToString("R") : retry);
            return Task.FromResult(response);
        }));
        var service = new AppUpdateService(client, _clock, CachePath);
        var result = await service.CheckAsync();
        Assert.Contains(reason, result.Message);
        Assert.Contains(status.ToString(), result.Message);
        var local = TimeZoneInfo.ConvertTime(now.AddSeconds(seconds), _clock.LocalTimeZone);
        Assert.Contains(local.ToString("yyyy-MM-dd HH:mm:ss zzz"), result.Message);
        Assert.Equal(now.AddSeconds(seconds), result.RetryAt);
        Assert.Equal(AppUpdateService.OfficialReleasePage, result.ReleaseUrl);
        Assert.False(result.HasUpdate);
        var restarted = new AppUpdateService(client, _clock, CachePath);
        _clock.Advance(TimeSpan.FromSeconds(seconds - 1));
        var cached = await restarted.CheckAsync();
        Assert.Contains("未重新请求", cached.Message);
        Assert.EndsWith(result.Message, cached.Message);
        Assert.Equal(result with { Message = cached.Message }, cached);
        Assert.Equal(1, calls);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True((await restarted.CheckAsync()).HasUpdate);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(-7200, 240, 120, 0, 240)]
    [InlineData(7200, 240, 360, 0, 360)]
    [InlineData(7200, -10, -20, 0, 60)]
    [InlineData(7200, 240, 120, 90, 150)]
    public async Task Server_dates_preserve_the_actual_cooldown_even_when_the_local_clock_is_wrong(
        int skew, int resetSeconds, int retrySeconds, int age, int expectedSeconds)
    {
        var now = _clock.GetUtcNow();
        var server = now.AddSeconds(skew);
        var calls = 0;
        using var client = new HttpClient(new Handler(_ =>
        {
            if (++calls > 1) return Task.FromResult(Release());
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
            response.Headers.Date = server;
            response.Headers.Age = TimeSpan.FromSeconds(age);
            response.Headers.Add("X-RateLimit-Remaining", "0");
            response.Headers.Add("X-RateLimit-Reset", server.AddSeconds(resetSeconds).ToUnixTimeSeconds().ToString());
            response.Headers.RetryAfter = new(server.AddSeconds(retrySeconds));
            return Task.FromResult(response);
        }));
        var result = await new AppUpdateService(client, _clock, CachePath).CheckAsync();
        Assert.Equal(now.AddSeconds(expectedSeconds), result.RetryAt);
        _clock.Advance(TimeSpan.FromSeconds(expectedSeconds - 1));
        var restarted = new AppUpdateService(client, _clock, CachePath);
        var cached = await restarted.CheckAsync(forInstallation: true);
        Assert.Contains("未重新请求", cached.Message);
        Assert.Equal(result.RetryAt, cached.RetryAt);
        Assert.False(cached.HasUpdate);
        Assert.Equal(1, calls);
        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True((await restarted.CheckAsync()).HasUpdate);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(403, "API rate limit exceeded", "请求过于频繁")]
    [InlineData(429, "API rate limit exceeded", "请求过于频繁")]
    [InlineData(403, "{\"message\":\"Forbidden\",\"detail\":\"API rate limit exceeded\"}", "拒绝访问")]
    public async Task Positive_remaining_does_not_report_exhaustion_or_assume_the_primary_reset(
        int status, string body, string reason)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) };
        response.Headers.Add("X-RateLimit-Remaining", "7");
        response.Headers.Add("X-RateLimit-Reset", _clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds().ToString());
        using var client = new HttpClient(new Handler(_ => Task.FromResult(response)));
        var result = await new AppUpdateService(client, _clock).CheckAsync();
        Assert.DoesNotContain("主配额", result.Message);
        Assert.Contains(reason, result.Message);
        Assert.Equal(_clock.GetUtcNow().AddSeconds(reason == "拒绝访问" ? 15 : 60), result.RetryAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Network_failure_disables_stale_install_then_304_restores_the_display_metadata(bool timeout)
    {
        var calls = 0;
        using var client = new HttpClient(new Handler(request =>
        {
            switch (++calls)
            {
                case 1:
                    var release = Release();
                    release.Headers.ETag = new EntityTagHeaderValue("\"cached\"");
                    return Task.FromResult(release);
                case 2:
                    Assert.Equal("\"cached\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
                    return Task.FromException<HttpResponseMessage>(timeout ? new TaskCanceledException() : new HttpRequestException("offline"));
                default:
                    Assert.Equal("\"cached\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            }
        }));
        var service = new AppUpdateService(client, _clock, CachePath);
        var original = await service.CheckAsync();
        var restarted = new AppUpdateService(client, _clock, CachePath);
        var fresh = await restarted.CheckAsync();
        Assert.Equal(original.LatestVersion, fresh.LatestVersion);
        Assert.Null(fresh.AssetSha256);
        AssertManualRelease(fresh);
        Assert.Equal(1, calls);
        _clock.Advance(TimeSpan.FromMinutes(10));
        var stale = await restarted.CheckAsync();
        Assert.Contains(timeout ? "超时" : "网络", stale.Message);
        Assert.Contains(original.LatestVersion, stale.Message);
        Assert.False(stale.HasUpdate);
        Assert.Null(stale.AssetUrl);
        Assert.Null(stale.AssetSha256);
        _clock.Advance(stale.RetryAt!.Value - _clock.GetUtcNow());
        var rechecked = await new AppUpdateService(client, _clock, CachePath).CheckAsync();
        Assert.True(rechecked.HasUpdate);
        AssertManualRelease(rechecked);
        Assert.Equal(original.LatestVersion, rechecked.LatestVersion);
        Assert.Null(rechecked.AssetSha256);
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NotModified)]
    public async Task Install_joining_a_304_needs_a_new_200_before_using_persisted_asset_credentials(HttpStatusCode installResponse)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revalidated = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = new HttpClient(new SignedHandler(key, request =>
        {
            if (++calls == 2)
            {
                Assert.Equal("\"release\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
                entered.SetResult();
                return revalidated.Task;
            }
            Assert.Empty(request.Headers.IfNoneMatch);
            var response = calls == 1 || installResponse == HttpStatusCode.OK ? Manifest() : new HttpResponseMessage(installResponse);
            response.Headers.ETag = new EntityTagHeaderValue("\"release\"");
            return Task.FromResult(response);
        }));
        await SignedService(client, key).CheckAsync();
        var json = await File.ReadAllTextAsync(ManifestCachePath);
        await File.WriteAllTextAsync(ManifestCachePath, json.Replace(Digest, new string('a', 64)).Replace("MK-win-x64.exe", "Other.exe"));
        var service = SignedService(client, key);
        var fresh = await service.CheckAsync();
        Assert.True(fresh.HasUpdate);
        Assert.True(fresh.RequiresInstallVerification);
        Assert.Null(fresh.VerifiedKeyId);
        Assert.Null(fresh.AssetSha256);
        Assert.Null(fresh.AssetUrl);
        Assert.Equal(1, calls);
        _clock.Advance(TimeSpan.FromMinutes(10));
        var display = service.CheckAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var install = service.CheckAsync(forInstallation: true);
        revalidated.SetResult(new HttpResponseMessage(HttpStatusCode.NotModified));
        var cached = await display;
        Assert.True(cached.HasUpdate);
        Assert.Null(cached.AssetSha256);
        Assert.True(cached.RequiresInstallVerification);
        Assert.Null(cached.VerifiedKeyId);
        var checkedForInstall = await install;
        Assert.False(checkedForInstall.RequiresInstallVerification);
        Assert.Equal(installResponse == HttpStatusCode.OK, checkedForInstall.HasUpdate);
        Assert.Equal(installResponse == HttpStatusCode.OK, checkedForInstall.CanInstall);
        Assert.Equal(installResponse == HttpStatusCode.OK ? ManifestSignatures.KeyId(key) : null, checkedForInstall.VerifiedKeyId);
        Assert.Equal(installResponse == HttpStatusCode.OK ? Digest : null, checkedForInstall.AssetSha256);
        Assert.Equal(installResponse == HttpStatusCode.OK ? AssetUrl : null, checkedForInstall.AssetUrl);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Expiring_release_metadata_does_not_cancel_a_persisted_cooldown()
    {
        var calls = 0;
        using var client = new HttpClient(new Handler(request =>
        {
            if (++calls == 2)
            {
                var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                limited.Headers.RetryAfter = new(TimeSpan.FromMinutes(2));
                return Task.FromResult(limited);
            }
            Assert.Empty(request.Headers.IfNoneMatch);
            var release = Release();
            release.Headers.ETag = new("\"original\"");
            return Task.FromResult(release);
        }));
        var service = new AppUpdateService(client, _clock, CachePath);
        await service.CheckAsync();
        _clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1));
        var failure = await service.CheckAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));
        var restarted = new AppUpdateService(client, _clock, CachePath);
        var blocked = await restarted.CheckAsync(forInstallation: true);
        Assert.Equal(failure.RetryAt, blocked.RetryAt);
        Assert.Empty(blocked.LatestVersion);
        Assert.False(blocked.HasUpdate);
        Assert.Equal(2, calls);
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True((await restarted.CheckAsync()).HasUpdate);
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(-1)]
    public async Task Expired_or_future_release_in_memory_is_not_reused_on_a_304(int ageDays)
    {
        var calls = 0;
        using var client = new HttpClient(new Handler(request =>
        {
            Assert.Empty(request.Headers.IfNoneMatch);
            if (++calls > 1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            var release = Release();
            release.Headers.ETag = new("\"original\"");
            return Task.FromResult(release);
        }));
        var service = new AppUpdateService(client, _clock, CachePath);
        Assert.True((await service.CheckAsync()).HasUpdate);
        _clock.Advance(TimeSpan.FromDays(ageDays));
        var check = await service.CheckAsync(forInstallation: true);
        Assert.Contains("304", check.Message);
        Assert.False(check.HasUpdate);
        Assert.Null(check.AssetSha256);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Mismatched_304_does_not_authorize_install_or_keep_revalidating_the_wrong_etag()
    {
        var calls = 0;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = new HttpClient(new SignedHandler(key, request =>
        {
            if (++calls == 2) Assert.Equal("\"old\"", Assert.Single(request.Headers.IfNoneMatch).Tag);
            else Assert.Empty(request.Headers.IfNoneMatch);
            var response = calls == 2 ? new HttpResponseMessage(HttpStatusCode.NotModified) : Manifest();
            response.Headers.ETag = new(calls == 1 ? "\"old\"" : "\"new\"");
            return Task.FromResult(response);
        }));
        var service = SignedService(client, key);
        var old = await service.CheckAsync();
        _clock.Advance(TimeSpan.FromMinutes(5));
        var check = await service.RecheckConfirmedInstallAsync(old);
        Assert.False(check.HasUpdate);
        Assert.Null(check.AssetSha256);
        Assert.Contains("304", check.Message);
        Assert.Equal(2, calls);
        _clock.Advance(check.RetryAt!.Value - _clock.GetUtcNow());
        Assert.True((await service.CheckAsync()).HasUpdate);
        Assert.Equal(3, calls);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task Stable_feed_uses_GitHub_release_flags_even_for_a_beta_tag(bool draft, bool preview, bool accepted)
    {
        var release = Release();
        var json = (await release.Content.ReadAsStringAsync()).Replace("v900.0.0", "v900.0.0-beta");
        var body = System.Text.Json.Nodes.JsonNode.Parse(json)!;
        body["draft"] = draft;
        body["prerelease"] = preview;
        release.Content = new StringContent(body.ToJsonString());
        using var client = new HttpClient(new Handler(_ => Task.FromResult(release)));
        var check = await new AppUpdateService(client, _clock).CheckAsync(forInstallation: true);
        Assert.Equal(accepted, check.HasUpdate);
        if (accepted) Assert.Equal(ReleasePage + "-beta", check.ReleaseUrl);
        Assert.False(check.CanInstall);
        Assert.False(check.RequiresInstallVerification);
        Assert.Null(check.AssetUrl);
        Assert.Null(check.AssetSha256);
        Assert.Null(check.AssetSize);
    }

    [Fact]
    public async Task Repeated_headerless_limits_back_off_and_success_resets_the_delay()
    {
        var calls = 0;
        using var client = new HttpClient(new Handler(_ => Task.FromResult(++calls == 3
            ? Release() : new HttpResponseMessage(HttpStatusCode.TooManyRequests))));
        var service = new AppUpdateService(client, _clock, CachePath);
        var first = await service.CheckAsync();
        Assert.Equal(_clock.GetUtcNow().AddMinutes(1), first.RetryAt);
        _clock.Advance(TimeSpan.FromMinutes(1));
        service = new AppUpdateService(client, _clock, CachePath);
        Assert.Equal(_clock.GetUtcNow().AddMinutes(2), (await service.CheckAsync()).RetryAt);
        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True((await service.CheckAsync()).HasUpdate);
        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(_clock.GetUtcNow().AddMinutes(1), (await service.CheckAsync()).RetryAt);
    }

    [Theory]
    [InlineData("/releases/latest", "/releases?preview=1")]
    [InlineData("/releases/download/", "/somewhere-else/")]
    [InlineData("/download/v900.0.0/", "/download/v899.0.0/")]
    [InlineData("0123456789abcdef", "invalid-digest!!")]
    public async Task Cache_with_wrong_feed_asset_or_digest_requires_an_unconditional_fetch(string before, string after)
    {
        var calls = 0;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = new HttpClient(new SignedHandler(key, request =>
        {
            Assert.Empty(request.Headers.IfNoneMatch);
            if (++calls > 1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotModified));
            var release = Manifest();
            release.Headers.ETag = new EntityTagHeaderValue("\"cached\"");
            return Task.FromResult(release);
        }));
        await SignedService(client, key).CheckAsync();
        var json = await File.ReadAllTextAsync(ManifestCachePath);
        Assert.Contains(before, json);
        await File.WriteAllTextAsync(ManifestCachePath, json.Replace(before, after));
        var result = await SignedService(client, key).CheckAsync();
        Assert.False(result.HasUpdate);
        Assert.Null(result.AssetSha256);
        Assert.Contains("304", result.Message);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("digest")]
    [InlineData("asset")]
    [InlineData("release")]
    [InlineData("network")]
    [InlineData("same")]
    public async Task Install_confirmation_expiring_while_dialog_is_open_only_accepts_the_same_verified_asset(string change)
    {
        var calls = 0;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var client = new HttpClient(new SignedHandler(key, async _ =>
        {
            if (++calls == 1) return Manifest();
            if (change == "network") throw new HttpRequestException("offline");
            var response = Manifest();
            var body = await response.Content.ReadAsStringAsync();
            response.Content = new StringContent(change switch
            {
                "digest" => body.Replace(Digest, new string('a', 64)),
                "asset" => body.Replace("MK-win-x64.exe", "MK2-win-x64.exe"),
                "release" => body.Replace("900.0.0", "901.0.0"),
                _ => body
            });
            return response;
        }));
        var service = SignedService(client, key);
        var confirmed = await service.CheckAsync(forInstallation: true);
        Assert.Equal(Digest, (await service.RecheckConfirmedInstallAsync(confirmed)).AssetSha256);
        Assert.Equal(1, calls);
        _clock.Advance(TimeSpan.FromMinutes(10));
        var checkedAgain = await service.RecheckConfirmedInstallAsync(confirmed);
        Assert.Equal(change == "same", checkedAgain.CanInstall);
        Assert.Equal(change == "same" ? AssetUrl : null, checkedAgain.AssetUrl);
        Assert.Equal(change == "same" ? Digest : null, checkedAgain.AssetSha256);
        if (change == "network") Assert.Contains("网络", checkedAgain.Message);
        else if (change != "same") Assert.Contains("重新确认", checkedAgain.Message);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Existing_download_destination_is_preserved()
    {
        Directory.CreateDirectory(_directory);
        var destination = Path.Combine(_directory, "update.exe");
        await File.WriteAllTextAsync(destination, "existing");
        using var client = new HttpClient(new Handler(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("abc") })));
        Assert.False(await new AppUpdateService(client, _clock).DownloadAsync(AssetUrl, destination, Digest));
        Assert.Equal("existing", await File.ReadAllTextAsync(destination));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("sha256:invalid", false)]
    [InlineData(Digest, false)]
    [InlineData("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD", true)]
    public async Task Download_only_succeeds_with_the_matching_sha256(string? expected, bool success)
    {
        Directory.CreateDirectory(_directory);
        var destination = Path.Combine(_directory, "update.exe");
        int calls = 0;
        using var client = new HttpClient(new Handler(_ =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("abc") });
        }));
        var result = await new AppUpdateService(client, _clock).DownloadAsync(AssetUrl, destination, expected);
        Assert.Equal(success, result);
        Assert.Equal(success, File.Exists(destination));
        Assert.Equal(expected?.Length == 64 ? 1 : 0, calls);
    }

    private string ManifestCachePath => Path.ChangeExtension(CachePath, "manifest.json");

    private AppUpdateService SignedService(HttpClient client, ECDsa key) =>
        new(client, _clock, CachePath, trustedPublicPems: [key.ExportSubjectPublicKeyInfoPem()]);

    private static HttpResponseMessage Manifest() => new(HttpStatusCode.OK)
    {
        Content = new StringContent($$$"""
            {"schemaVersion":1,"version":"900.0.0","tag":"v900.0.0","channel":"stable",
             "assets":{"win-x64":{"url":"{{{AssetUrl}}}","sha256":"{{{Digest}}}","size":1234}} }
            """)
    };

    private sealed class SignedHandler(ECDsa key, Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private byte[]? _signature;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/latest.json.sig", StringComparison.Ordinal))
            {
                Assert.Empty(request.Headers.IfNoneMatch);
                Assert.NotNull(_signature);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_signature) };
            }
            if (request.RequestUri.Host == "api.github.com") throw new HttpRequestException("offline");
            Assert.Equal("https://github.com/HOPE-LGNF/modifications-known/releases/latest/download/latest.json", request.RequestUri.AbsoluteUri);
            var response = await respond(request);
            _signature = response.StatusCode == HttpStatusCode.OK
                ? ManifestSignatures.Sign(key, await response.Content.ReadAsByteArrayAsync(cancellationToken)) : null;
            return response;
        }
    }

    private static HttpResponseMessage Release() => new(HttpStatusCode.OK)
    {
        Content = new StringContent($$"""
            {"tag_name":"v900.0.0","html_url":"{{ReleasePage}}","assets":[
              {"name":"MK-win-x64.exe","browser_download_url":"{{AssetUrl}}","digest":"sha256:{{Digest}}"}]}
            """)
    };

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        public override TimeZoneInfo LocalTimeZone { get; } = TimeZoneInfo.CreateCustomTimeZone(
            "Test local time", TimeSpan.FromHours(5.5), "Test local time", "Test local time");
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            // Exercise the legacy API contract with an older release that has no manifest.
            => request.RequestUri!.AbsoluteUri == "https://github.com/HOPE-LGNF/modifications-known/releases/latest/download/latest.json"
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))
                : respond(request);
    }
}
