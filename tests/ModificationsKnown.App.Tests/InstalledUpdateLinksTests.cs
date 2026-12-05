using System.Net;
using System.Text;
using ModificationsKnown.App.Services;
using ModificationsKnown.Core.Diagnostics;
using ModificationsKnown.Core.Nexus;
using ModificationsKnown.Infrastructure.Nexus;

namespace ModificationsKnown.App.Tests;

public sealed class InstalledUpdateLinksTests
{
    private const string DownloadPath = "/v3/games/testgame/mod-file-versions/303/download-link";
    private const string LegacyPath = "/v1/games/testgame/mods/42/files.json";
    private const string FilesPage = "https://www.nexusmods.com/testgame/mods/42?tab=files";
    private const string LegacyFiles = """{"files":[{"file_id":707,"name":"Release","version":"2.0"}]}""";
    private readonly List<string> _pages = [];
    private readonly List<string> _requests = [];
    private readonly List<(string Message, StatusKind Kind)> _statuses = [];
    private readonly RecordingLogger _logger = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Forbidden_opens_the_selected_file_and_reports_one_warning_for_the_download_mode(bool useNxm)
    {
        var result = await ResolveAsync(HttpStatusCode.Forbidden, useNxm: useNxm);

        Assert.Null(result);
        Assert.Equal(new[] { DownloadPath, LegacyPath }, _requests);
        Assert.Equal(FilesPage + "&file_id=707" + (useNxm ? "&nmm=1" : ""), Assert.Single(_pages));
        var (message, kind) = Assert.Single(_statuses);
        Assert.Equal(StatusKind.Warning, kind);
        if (useNxm)
        {
            Assert.Contains("NXM", message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("拖", message);
        }
        else
        {
            Assert.Contains("Slow Download", message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("拖", message);
            Assert.Contains("MK", message, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Contains(_logger.Warnings, entry => entry.Contains("403"));
        Assert.Empty(_logger.Errors);
    }

    [Theory]
    [InlineData("""{"data":{"links":[]}}""")]
    [InlineData("""{"data":{"links":[{"name":"Unsupported","url":"ftp://example.test/file.zip"}]}}""")]
    public async Task No_downloadable_links_opens_the_file_page(string body)
    {
        var result = await ResolveAsync(HttpStatusCode.OK, body);

        Assert.Null(result);
        Assert.Equal(FilesPage + "&file_id=707", Assert.Single(_pages));
        Assert.Equal(StatusKind.Warning, Assert.Single(_statuses).Kind);
    }

    [Fact]
    public async Task Unauthorized_reaches_the_caller_without_opening_a_page()
    {
        var error = await Assert.ThrowsAsync<NexusApiException>(() => ResolveAsync(HttpStatusCode.Unauthorized));

        Assert.Equal(401, error.StatusCode);
        Assert.Equal(DownloadPath, Assert.Single(_requests));
        Assert.Empty(_pages);
        Assert.Empty(_statuses);
    }

    [Fact]
    public async Task Launcher_failure_reports_only_one_error()
    {
        var failure = new InvalidOperationException("No browser available");
        var result = await ResolveAsync(HttpStatusCode.Forbidden, openPage: _ => throw failure);

        Assert.Null(result);
        Assert.Equal(FilesPage + "&file_id=707", Assert.Single(_pages));
        Assert.Equal(StatusKind.Error, Assert.Single(_statuses).Kind);
        Assert.Contains(failure, _logger.Errors);
    }

    [Fact]
    public async Task Missing_legacy_file_id_opens_the_files_tab_with_nxm()
    {
        var result = await ResolveAsync(HttpStatusCode.Forbidden, useNxm: true, legacyFiles: """{"files":[]}""");

        Assert.Null(result);
        Assert.Contains(LegacyPath, _requests);
        Assert.Equal(FilesPage + "&nmm=1", Assert.Single(_pages));
        Assert.Equal(StatusKind.Warning, Assert.Single(_statuses).Kind);
    }

    [Fact]
    public async Task Valid_direct_link_is_returned_without_opening_a_page()
    {
        var result = await ResolveAsync(HttpStatusCode.OK, """
            {"data":{"links":[{"name":"Broken","url":"relative"},{"name":"Unsupported","url":"ftp://example.test/file.zip"},{"name":"CDN","url":"https://cdn.example/mod.zip"}]}}
            """);

        Assert.Equal(new NexusDownloadLink("CDN", "https://cdn.example/mod.zip"), result);
        Assert.Equal(DownloadPath, Assert.Single(_requests));
        Assert.Empty(_pages);
        Assert.Empty(_statuses);
    }

    private async Task<NexusDownloadLink?> ResolveAsync(HttpStatusCode status, string body = "{}",
        bool useNxm = false, string legacyFiles = LegacyFiles, Action<string>? openPage = null)
    {
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            _requests.Add(path);
            var (code, json) = path switch
            {
                DownloadPath => (status, body),
                LegacyPath => (HttpStatusCode.OK, legacyFiles),
                _ => throw new InvalidOperationException($"Unexpected Nexus request: {request.RequestUri}")
            };
            return new HttpResponseMessage(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        });
        using var client = new NexusModsClient(() => "test-key", _logger, new HttpClient(handler));
        var links = new InstalledUpdateLinks(client, _logger, (message, kind) => _statuses.Add((message, kind)), url =>
        {
            _pages.Add(url);
            openPage?.Invoke(url);
        });
        var match = new NexusMatch("Test mod", "42", "mod-uid");
        var latest = new LatestFile(new NexusModFile("file-uid", "Main", true, null, 1),
            new NexusFileVersion("version-uid", "303", "Release", "2.0", "main", null, true));
        return await links.GetOrOpenFilePageAsync("testgame", match, latest, match.Name, useNxm);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class RecordingLogger : IAppLogger
    {
        public List<string> Warnings { get; } = [];
        public List<Exception?> Errors { get; } = [];
        public string LogDirectory => string.Empty;
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) => Warnings.Add(message);
        public void Error(string message, Exception? exception = null) => Errors.Add(exception);
        public Task<string> ReadRecentAsync(int maxCharacters = 60_000, CancellationToken cancellationToken = default) =>
            Task.FromResult(string.Empty);
    }
}
