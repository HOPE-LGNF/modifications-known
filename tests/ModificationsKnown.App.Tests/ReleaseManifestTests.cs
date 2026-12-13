using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using ModificationsKnown.App.Services;
using ModificationsKnown.Core.Updates;

namespace ModificationsKnown.App.Tests;

public sealed class ReleaseManifestTests : IDisposable
{
    private const string Releases = "https://github.com/HOPE-LGNF/modifications-known/releases/";
    private const string Manifest = Releases + "latest/download/latest.json";
    private const string Signature = Releases + "download/v900.0.0/latest.json.sig";
    private const string Api = "https://api.github.com/repos/HOPE-LGNF/modifications-known/releases/latest";
    private const string Page = Releases + "tag/v900.0.0";
    private const string Asset = Releases + "download/v900.0.0/MK-win-x64.exe";
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string Json = $$$"""
        {"schemaVersion":1,"version":"900.0.0","tag":"v900.0.0","channel":"stable",
         "assets":{"win-x64":{"url":"{{{Asset}}}","sha256":"{{{Hash}}}","size":1234}} }
        """;
    private const string ApiJson = $$"""
        {"tag_name":"v900.0.0","html_url":"{{Page}}","assets":[
         {"name":"MK-win-x64.exe","browser_download_url":"{{Asset}}","digest":"sha256:{{Hash}}"}]}
        """;
    private readonly Clock _clock = new();
    private readonly Handler _handler = new();
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mk-manifest-" + Guid.NewGuid().ToString("N"));
    private readonly HttpClient _client;

    public ReleaseManifestTests() => _client = new HttpClient(_handler);

    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    private AppUpdateService Restart() => new(_client, _clock, Path.Combine(_directory, "stable.json"),
        trustedPublicPems: [_key.ExportSubjectPublicKeyInfoPem()]);

    private void ExpectSigned(string json = Json, string? etag = null, string signatureUrl = Signature)
    {
        _handler.Expect(Manifest, Ok(json, etag));
        _handler.Expect(signatureUrl, Sign(json));
    }

    private HttpResponseMessage Sign(string json, ECDsa? signer = null) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(ManifestSignatures.Sign(signer ?? _key, Encoding.UTF8.GetBytes(json)))
    };

    public void Dispose()
    {
        _key.Dispose();
        _client.Dispose();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Theory]
    [InlineData("v900.0.0", true)]
    [InlineData("v901.0.0", false)]
    public async Task GitHub_attachment_redirect_must_match_the_manifest_tag_and_keep_cdn_urls_private(string tag, bool accepted)
    {
        var attachment = Releases + "download/" + tag + "/latest.json";
        const string cdn = "https://release-assets.githubusercontent.com/release-asset/123?temporary=fixture";
        _handler.Expect(Manifest, Redirect(attachment));
        _handler.Expect(attachment, Redirect(cdn));
        _handler.Expect(cdn, Ok(Json));
        if (accepted)
        {
            var signatureCdn = cdn.Replace("123", "456");
            _handler.Expect(Signature, Redirect(signatureCdn));
            _handler.Expect(signatureCdn, Sign(Json));
        }
        var result = await Restart().CheckAsync();
        if (accepted) AssertInstall(result);
        else AssertUnavailable(result);
        Assert.DoesNotContain("temporary=", result.Message);
        foreach (var path in Directory.GetFiles(_directory)) Assert.DoesNotContain("temporary=", await File.ReadAllTextAsync(path));
        _handler.AssertComplete();
    }

    [Theory]
    [InlineData("http://release-assets.githubusercontent.com/123")]
    [InlineData("https://release-assets.githubusercontent.com.invalid/123")]
    [InlineData("https://github.com/other/fork/releases/download/v900.0.0/latest.json")]
    public async Task Rejects_untrusted_manifest_redirects_before_following_them(string url)
    {
        _handler.Expect(Manifest, Redirect(url));
        AssertUnavailable(await Restart().CheckAsync());
        _handler.AssertComplete();
    }

    [Fact]
    public async Task Cannot_use_a_response_when_the_transport_skipped_redirect_validation()
    {
        var result = Ok(Json);
        result.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://example.invalid/latest.json");
        _handler.Expect(Manifest, result);
        AssertUnavailable(await Restart().CheckAsync());
        _handler.AssertComplete();
    }

    [Fact]
    public async Task Redirect_to_old_stable_without_manifest_uses_api()
    {
        var old = Releases + "download/v0.6.1/latest.json";
        _handler.Expect(Manifest, Redirect(old));
        _handler.Expect(old, new HttpResponseMessage(HttpStatusCode.NotFound));
        _handler.Expect(Api, Ok(ApiJson));
        AssertManual(await Restart().CheckAsync());
        _handler.AssertComplete();
    }

    [Fact]
    public async Task Oversized_manifest_is_rejected_even_without_a_declared_length()
    {
        var reply = Ok(Json.PadRight(65537));
        reply.Content.Headers.ContentLength = null;
        _handler.Expect(Manifest, reply);
        AssertUnavailable(await Restart().CheckAsync());
        _handler.AssertComplete();
    }

    private static HttpResponseMessage Redirect(string url) => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(url) } };

    [Fact]
    public async Task Signed_manifest_supplies_the_install_and_revalidates_at_exactly_five_minutes()
    {
        var service = Restart();
        ExpectSigned(etag: "W/\"manifest\"");
        AssertInstall(await service.CheckAsync());
        _clock.Advance(299);
        AssertInstall(await service.CheckAsync(forInstallation: true));
        _clock.Advance(1);
        _handler.Expect(Manifest, new HttpResponseMessage(HttpStatusCode.NotModified), "W/\"manifest\"");
        AssertInstall(await service.CheckAsync());
        _handler.AssertComplete();
    }

    [Fact]
    public async Task Older_stable_manifest_neither_offers_an_install_nor_falls_back()
    {
        ExpectSigned(Json.Replace("900.0.0", "0.0.0"), signatureUrl: Signature.Replace("900.0.0", "0.0.0"));
        var check = await Restart().CheckAsync(forInstallation: true);
        Assert.Equal("0.0.0", check.LatestVersion);
        Assert.False(check.HasUpdate);
        Assert.Null(check.AssetUrl);
        Assert.Null(check.AssetSha256);
        _handler.AssertComplete();
    }

    [Theory]
    [InlineData(404)]
    [InlineData(410)]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Unavailable_manifest_falls_back_to_the_stable_api(int status)
    {
        _handler.Expect(Manifest, () => status switch
        {
            0 => throw new HttpRequestException("offline"),
            -1 => throw new TaskCanceledException("timeout"),
            _ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status))
        });
        _handler.Expect(Api, Ok(ApiJson));
        AssertManual(await Restart().CheckAsync(forInstallation: true));
        _handler.AssertComplete();
    }

    [Theory]
    [InlineData(Json, "{")]
    [InlineData(Json, ApiJson)]
    [InlineData("\"schemaVersion\":1", "\"schemaVersion\":2")]
    [InlineData("900.0.0", "900.0")]
    [InlineData("900.0.0", "900.0.0-beta")]
    [InlineData("\"version\":\"900.0.0\"", "\"version\":\"901.0.0\"")]
    [InlineData("stable", "preview")]
    [InlineData("\"win-x64\"", "\"win-arm64\"")]
    [InlineData("https://", "http://")]
    [InlineData("github.com", "github.com.invalid")]
    [InlineData("HOPE-LGNF", "other")]
    [InlineData("download/v900.0.0/", "download/v899.0.0/")]
    [InlineData("MK-win-x64.exe", "dir%2FMK-win-x64.exe")]
    [InlineData(".exe", ".zip")]
    [InlineData(".exe", ".exe?x=1")]
    [InlineData(Hash, "abc")]
    [InlineData("0123456789abcdef", "0123456789abcdeg")]
    [InlineData("\"size\":1234", "\"size\":0")]
    [InlineData("\"size\":1234", "\"size\":-1")]
    [InlineData("\"size\":1234", "\"size\":1.5")]
    [InlineData("\"size\":1234", "\"size\":\"1234\"")]
    [InlineData(",\"size\":1234", "")]
    public async Task Invalid_200_disables_install_without_trying_the_api(string from, string to)
    {
        var invalid = Json.Replace(from, to);
        Assert.NotEqual(Json, invalid);
        _handler.Expect(Manifest, Ok(invalid));
        AssertUnavailable(await Restart().CheckAsync(forInstallation: true));
        _handler.AssertComplete();
    }

    [Theory]
    [InlineData(404)]
    [InlineData(410)]
    [InlineData(503)]
    [InlineData(304)]
    [InlineData(206)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Missing_or_unavailable_signature_never_downgrades_to_api(int status)
    {
        _handler.Expect(Manifest, Ok(Json));
        _handler.Expect(Signature, () => status switch
        {
            0 => throw new HttpRequestException("offline"),
            -1 => throw new TaskCanceledException("timeout"),
            _ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status))
        });
        AssertUnavailable(await Restart().CheckAsync(forInstallation: true));
        _handler.AssertComplete();
    }

    [Theory]
    [InlineData("changed-size")]
    [InlineData("whitespace")]
    [InlineData("unknown-key")]
    [InlineData("invalid-envelope")]
    [InlineData("no-roots")]
    [InlineData("oversize")]
    [InlineData("unsafe-redirect")]
    [InlineData("other-tag")]
    public async Task Unverified_manifest_never_offers_install_or_falls_back(string failure)
    {
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var service = failure == "no-roots" ? new AppUpdateService(_client, _clock, trustedPublicPems: []) : Restart();
        _handler.Expect(Manifest, Ok(Json));
        var signature = failure switch
        {
            "changed-size" => Sign(Json.Replace("1234", "1235")),
            "whitespace" => Sign(Json + "\n"),
            "unknown-key" => Sign(Json, other),
            "invalid-envelope" => Ok("{}"),
            "oversize" => Ok(Encoding.UTF8.GetString(ManifestSignatures.Sign(_key, Encoding.UTF8.GetBytes(Json))).PadRight(2049)),
            "unsafe-redirect" => Redirect("https://github.com.invalid/latest.json.sig"),
            "other-tag" => Redirect(Signature.Replace("900.0.0", "901.0.0")),
            _ => Sign(Json)
        };
        if (failure == "oversize") signature.Content.Headers.ContentLength = null;
        _handler.Expect(Signature, signature);
        AssertUnavailable(await service.CheckAsync(forInstallation: true));
        _handler.AssertComplete();
    }

    [Fact]
    public async Task Failed_signature_revokes_a_previously_verified_install_and_its_etag()
    {
        var service = Restart();
        ExpectSigned(etag: "\"original\"");
        var confirmed = await service.CheckAsync(forInstallation: true);
        AssertInstall(confirmed);
        _clock.Advance(300);
        _handler.Expect(Manifest, Ok(Json, "\"new\""), "\"original\"");
        _handler.Expect(Signature, Sign(Json.Replace("1234", "1235")));
        AssertUnavailable(await service.RecheckConfirmedInstallAsync(confirmed));
        _clock.Advance(300);
        _handler.Expect(Manifest, new HttpResponseMessage(HttpStatusCode.NotModified));
        AssertUnavailable(await service.CheckAsync(forInstallation: true));
        _handler.AssertComplete();
    }

    [Fact]
    public async Task Invalid_manifest_cannot_fall_back_to_a_still_fresh_api_release()
    {
        var service = Restart();
        _handler.Expect(Manifest, new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        _handler.Expect(Api, Ok(ApiJson));
        AssertManual(await service.CheckAsync(forInstallation: true));
        _clock.Advance(60);
        _handler.Expect(Manifest, Ok(Json.Replace(Hash, "bad")));
        AssertUnavailable(await service.CheckAsync(forInstallation: true));
        _clock.Advance(300);
        _handler.Expect(Manifest, new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        _handler.Expect(Api, new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        AssertUnavailable(await service.CheckAsync(forInstallation: true));
        _handler.AssertComplete();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Legacy_api_cache_cannot_authorize_install_even_when_304_revalidates_the_same_asset(bool hasKeys)
    {
        var path = Path.Combine(_directory, "stable.json");
        _handler.Expect(Manifest, new HttpResponseMessage(HttpStatusCode.NotFound));
        _handler.Expect(Api, Ok(ApiJson, "\"legacy\""));
        AssertManual(await Restart().CheckAsync());

        // Earlier builds stored the API's asset and digest together with the display metadata.
        var cache = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        var release = cache["Release"]!;
        release["AssetUrl"] = Asset;
        release["Sha256"] = Hash;
        release["Size"] = 1234;
        await File.WriteAllTextAsync(path, cache.ToJsonString());

        var restarted = hasKeys ? Restart() : new AppUpdateService(_client, _clock, path, trustedPublicPems: []);
        AssertManual(await restarted.CheckAsync());
        _clock.Advance(300);
        _handler.Expect(Manifest, new HttpResponseMessage(HttpStatusCode.NotFound));
        _handler.Expect(Api, new HttpResponseMessage(HttpStatusCode.NotModified), "\"legacy\"");
        AssertManual(await restarted.CheckAsync(forInstallation: true));
        _handler.AssertComplete();
    }

    [Fact]
    public async Task Each_source_revalidates_only_its_own_etag_and_release()
    {
        var service = Restart();
        _handler.Expect(Manifest, new HttpResponseMessage(HttpStatusCode.NotFound));
        _handler.Expect(Api, Ok(ApiJson.Replace("900.0.0", "899.0.0"), "\"api\""));
        AssertManual(await service.CheckAsync(), "899.0.0");
        _clock.Advance(300);
        ExpectSigned(etag: "\"manifest\"");
        AssertInstall(await service.CheckAsync());
        _clock.Advance(300);
        _handler.Expect(Manifest, new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), "\"manifest\"");
        _handler.Expect(Api, new HttpResponseMessage(HttpStatusCode.NotModified), "\"api\"");
        AssertManual(await service.CheckAsync(), "899.0.0");
        _clock.Advance(300);
        _handler.Expect(Manifest, new HttpResponseMessage(HttpStatusCode.NotModified), "\"manifest\"");
        AssertDisplayOnly(await service.CheckAsync());
        ExpectSigned();
        AssertInstall(await service.CheckAsync(forInstallation: true));
        _handler.AssertComplete();
    }

    [Fact]
    public async Task Restart_without_trust_roots_cannot_offer_a_cached_install()
    {
        ExpectSigned();
        AssertInstall(await Restart().CheckAsync());
        var restarted = new AppUpdateService(_client, _clock, Path.Combine(_directory, "stable.json"), trustedPublicPems: []);
        AssertManual(await restarted.CheckAsync());
        ExpectSigned();
        AssertUnavailable(await restarted.CheckAsync(forInstallation: true));
        _handler.AssertComplete();
    }

    [Fact]
    public async Task Matching_unverified_asset_fields_cannot_substitute_for_a_signed_confirmation()
    {
        var service = Restart();
        ExpectSigned();
        var verified = await service.CheckAsync(forInstallation: true);
        AssertInstall(verified);
        var unsigned = verified with { VerifiedKeyId = null };
        Assert.False(unsigned.CanInstall);
        var rejected = await service.RecheckConfirmedInstallAsync(unsigned);
        AssertNoInstall(rejected);
        Assert.Contains("重新确认", rejected.Message);
        _handler.AssertComplete();
    }

    [Fact]
    public async Task A_new_trusted_signer_requires_confirmation_even_when_the_asset_is_unchanged()
    {
        using var next = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var service = new AppUpdateService(_client, _clock,
            trustedPublicPems: [_key.ExportSubjectPublicKeyInfoPem(), next.ExportSubjectPublicKeyInfoPem()]);
        ExpectSigned();
        var confirmed = await service.CheckAsync(forInstallation: true);
        AssertInstall(confirmed);
        _clock.Advance(300);
        _handler.Expect(Manifest, Ok(Json));
        _handler.Expect(Signature, Sign(Json, next));
        var changed = await service.RecheckConfirmedInstallAsync(confirmed);
        Assert.False(changed.CanInstall);
        Assert.Null(changed.AssetUrl);
        Assert.Null(changed.AssetSha256);
        Assert.Null(changed.AssetSize);
        Assert.Contains("重新确认", changed.Message);
        var fresh = await service.CheckAsync(forInstallation: true);
        Assert.True(fresh.CanInstall);
        Assert.Equal(ManifestSignatures.KeyId(next), fresh.VerifiedKeyId);
        _handler.AssertComplete();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restarted_cache_and_304_are_display_only_until_an_unconditional_200(bool fullBody)
    {
        ExpectSigned(etag: "\"saved\"");
        AssertInstall(await Restart().CheckAsync());
        var restarted = Restart();
        AssertDisplayOnly(await restarted.CheckAsync());
        _clock.Advance(300);
        _handler.Expect(Manifest, new HttpResponseMessage(HttpStatusCode.NotModified), "\"saved\"");
        AssertDisplayOnly(await restarted.CheckAsync());
        if (fullBody) ExpectSigned();
        else _handler.Expect(Manifest, new HttpResponseMessage(HttpStatusCode.NotModified));
        var install = await restarted.CheckAsync(forInstallation: true);
        if (fullBody) AssertInstall(install);
        else AssertUnavailable(install);
        _handler.AssertComplete();
    }

    [Fact]
    public async Task Api_quota_survives_restart_but_does_not_block_a_new_manifest()
    {
        var limited = new HttpResponseMessage(HttpStatusCode.Forbidden);
        limited.Headers.Add("X-RateLimit-Remaining", "0");
        limited.Headers.Add("X-RateLimit-Reset", _clock.GetUtcNow().AddHours(1).ToUnixTimeSeconds().ToString());
        _handler.Expect(Manifest, new HttpResponseMessage(HttpStatusCode.NotFound));
        _handler.Expect(Api, limited);
        var failure = await Restart().CheckAsync();
        AssertUnavailable(failure);
        Assert.Contains("主配额", failure.Message);
        _clock.Advance(300);
        var restarted = Restart();
        _handler.Expect(Manifest, new HttpResponseMessage(HttpStatusCode.NotFound));
        AssertUnavailable(await restarted.CheckAsync());
        _clock.Advance(300);
        ExpectSigned();
        AssertInstall(await restarted.CheckAsync());
        _handler.AssertComplete();
    }

    [Theory]
    [InlineData("digest")]
    [InlineData("size")]
    [InlineData("url")]
    [InlineData("api")]
    [InlineData("same-api-asset")]
    [InlineData("invalid")]
    [InlineData("offline")]
    public async Task Confirmation_cannot_authorize_a_changed_or_unavailable_asset(string change)
    {
        var service = Restart();
        ExpectSigned();
        var confirmed = await service.CheckAsync(forInstallation: true);
        AssertInstall(confirmed);
        _clock.Advance(300);
        var newHash = new string('a', 64);
        if (change is "api" or "same-api-asset" or "offline")
        {
            _handler.Expect(Manifest, new HttpResponseMessage(HttpStatusCode.BadGateway));
            _handler.Expect(Api, change switch
            {
                "api" => Ok(ApiJson.Replace(Hash, newHash)),
                "same-api-asset" => Ok(ApiJson),
                _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            });
        }
        else if (change == "invalid") _handler.Expect(Manifest, Ok(Json.Replace(Hash, "invalid")));
        else ExpectSigned(change switch
        {
            "digest" => Json.Replace(Hash, newHash),
            "size" => Json.Replace("\"size\":1234", "\"size\":1235"),
            "url" => Json.Replace("MK-win-x64.exe", "Other-win-x64.exe"),
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        });
        var result = await service.RecheckConfirmedInstallAsync(confirmed);
        Assert.False(result.CanInstall);
        Assert.Null(result.AssetSize);
        if (change is "invalid" or "offline") AssertUnavailable(result);
        else if (change is "api" or "same-api-asset") AssertManual(result);
        else
        {
            Assert.Null(result.AssetUrl);
            Assert.Null(result.AssetSha256);
            Assert.Contains("重新确认", result.Message);
        }
        _handler.AssertComplete();
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public async Task Matching_hash_still_requires_the_actual_manifest_byte_count(long size, bool accepted)
    {
        const string abcHash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        var service = Restart();
        ExpectSigned(Json.Replace("\"size\":1234", $"\"size\":{size}").Replace(Hash, abcHash));
        var check = await service.CheckAsync(forInstallation: true);
        Assert.Equal(size, check.AssetSize);
        Assert.Equal(abcHash, check.AssetSha256);
        Assert.Equal(Asset, check.AssetUrl);

        var response = Ok("abc");
        response.Content.Headers.ContentLength = size; // The header agrees even if the body does not.
        _handler.Expect(Asset, response);
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "payload.bin");
        Assert.Equal(accepted, await service.DownloadAsync(check.AssetUrl!, path, check.AssetSha256, expectedSize: check.AssetSize));
        Assert.Equal(accepted, File.Exists(path));
        _handler.AssertComplete();
    }

    [Fact]
    public async Task Canceling_one_waiter_leaves_the_shared_manifest_request_running()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _handler.Expect(Manifest, () =>
        {
            entered.TrySetResult();
            return reply.Task;
        });
        var service = Restart();
        using var cancel = new CancellationTokenSource();
        var manual = service.CheckAsync(cancel.Token);
        await Task.WhenAny(entered.Task, manual).Unwrap().WaitAsync(TimeSpan.FromSeconds(5));
        var install = service.CheckAsync(forInstallation: true);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manual.WaitAsync(TimeSpan.FromSeconds(5)));
        _handler.Expect(Signature, Sign(Json));
        reply.SetResult(Ok(Json));
        AssertInstall(await install);
        _handler.AssertComplete();
    }

    private static void AssertManual(AppUpdateCheck check, string version = "900.0.0")
    {
        Assert.True(check.HasUpdate);
        Assert.Equal(version, check.LatestVersion);
        Assert.Equal(Releases + "tag/v" + version, check.ReleaseUrl);
        Assert.Null(check.RetryAt);
        AssertNoInstall(check);
    }

    private static void AssertNoInstall(AppUpdateCheck check)
    {
        Assert.False(check.CanInstall);
        Assert.False(check.RequiresInstallVerification);
        Assert.Null(check.VerifiedKeyId);
        Assert.Null(check.AssetUrl);
        Assert.Null(check.AssetSha256);
        Assert.Null(check.AssetSize);
    }

    private void AssertInstall(AppUpdateCheck check)
    {
        Assert.True(check.HasUpdate);
        Assert.Equal("900.0.0", check.LatestVersion);
        Assert.Equal(Page, check.ReleaseUrl);
        Assert.True(check.CanInstall);
        Assert.Equal(ManifestSignatures.KeyId(_key), check.VerifiedKeyId);
        Assert.Equal(Asset, check.AssetUrl);
        Assert.Equal(Hash, check.AssetSha256);
        Assert.Equal(1234, check.AssetSize);
        Assert.False(check.RequiresInstallVerification);
        Assert.Null(check.RetryAt);
    }

    private static void AssertDisplayOnly(AppUpdateCheck check)
    {
        Assert.True(check.HasUpdate);
        Assert.True(check.RequiresInstallVerification);
        Assert.True(check.CanInstall);
        Assert.Null(check.VerifiedKeyId);
        Assert.Null(check.AssetSize);
        Assert.Equal("900.0.0", check.LatestVersion);
        Assert.Null(check.AssetUrl);
        Assert.Null(check.AssetSha256);
    }

    private static void AssertUnavailable(AppUpdateCheck check)
    {
        Assert.False(check.HasUpdate);
        AssertNoInstall(check);
        Assert.Equal(Releases + "latest", check.ReleaseUrl);
    }

    private static HttpResponseMessage Ok(string json, string? etag = null) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json),
        Headers = { ETag = etag is null ? null : EntityTagHeaderValue.Parse(etag) }
    };

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(int seconds) => _now = _now.AddSeconds(seconds);
    }

    private sealed class Handler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<(string Url, string? ETag, Func<Task<HttpResponseMessage>> Reply)> _expected = new();

        public void Expect(string url, HttpResponseMessage response, string? etag = null) =>
            Expect(url, () => Task.FromResult(response), etag);

        public void Expect(string url, Func<Task<HttpResponseMessage>> reply, string? etag = null) =>
            _expected.Enqueue((url, etag, reply));

        public void AssertComplete() => Assert.Empty(_expected);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.True(_expected.TryDequeue(out var next), $"Unexpected request to {request.RequestUri}");
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(next.Url, request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("apikey"));
            Assert.Equal(next.ETag, request.Headers.IfNoneMatch.SingleOrDefault()?.ToString());
            return next.Reply().WaitAsync(token);
        }
    }
}
