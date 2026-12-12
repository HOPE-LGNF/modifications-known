using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModificationsKnown.Core.Diagnostics;
using ModificationsKnown.Core.Nexus;

namespace ModificationsKnown.Infrastructure.Nexus;

/// <summary>
/// Nexus Mods API v3 client. The v3 API is currently marked experimental by
/// Nexus; all endpoint shapes are isolated in this class so they can be updated
/// without touching the UI or domain model.
/// </summary>
public sealed class NexusModsClient : INexusModsClient, IDisposable
{
    private const string BaseAddress = "https://api.nexusmods.com/v3/";
    private const string GraphQlAddress = "https://api.nexusmods.com/v2/graphql";
    private const string LegacyBaseAddress = "https://api.nexusmods.com/v1/";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    private readonly HttpClient _httpClient;
    private readonly Func<string?> _apiKeyProvider;
    private readonly IAppLogger? _logger;

    private readonly TimeProvider _clock;
    private readonly object _cooldownLock = new();
    private DateTimeOffset _retryAt;

    public NexusModsClient(Func<string?> apiKeyProvider, IAppLogger? logger = null, HttpClient? httpClient = null,
        TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _apiKeyProvider = apiKeyProvider;
        _logger = logger;
        _httpClient = httpClient ?? new HttpClient();
        _httpClient.BaseAddress ??= new Uri(BaseAddress);
        _httpClient.Timeout = TimeSpan.FromSeconds(60);
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("ModificationsKnown/0.1.0");
        _httpClient.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    public Task<NexusSearchResult> SearchModsAsync(string gameDomain, NexusSearchQuery query,
        CancellationToken cancellationToken = default) =>
        TestConnectionAsync(gameDomain, query, _apiKeyProvider() ?? string.Empty, cancellationToken);

    public async Task<NexusSearchResult> TestConnectionAsync(string gameDomain, NexusSearchQuery query, string draftKey,
        CancellationToken cancellationToken = default)
    {
        query = query.Normalize();
        _logger?.Debug($"Nexus search: domain={gameDomain}, page={query.Page}, size={query.PageSize}, sort={query.Sort}, text={(string.IsNullOrWhiteSpace(query.Text) ? "(none)" : query.Text)}");

        try
        {
            return await SearchModsGraphQlAsync(gameDomain, query, draftKey, cancellationToken);
        }
        catch (NexusApiException ex) when (ex.StatusCode != 429)
        {
            // v3 is the documented API; keep it as a fallback if the GraphQL
            // search shape changes. Text filtering is then page-local.
            return await SearchModsV3Async(gameDomain, query, draftKey, cancellationToken);
        }
    }

    private async Task<NexusSearchResult> SearchModsGraphQlAsync(
        string gameDomain,
        NexusSearchQuery query,
        string apiKey,
        CancellationToken cancellationToken)
    {
        var filter = new Dictionary<string, object?>
        {
            ["gameDomainName"] = new[] { new { value = gameDomain, op = "EQUALS" } }
        };

        if (!string.IsNullOrWhiteSpace(query.Text))
            filter["name"] = new[] { new { value = query.Text, op = "WILDCARD" } };

        if (!query.IncludeAdult)
            filter["adultContent"] = new[] { new { value = false, op = "EQUALS" } };

        var sortField = query.Sort switch
        {
            NexusModSort.Downloads => "downloads",
            NexusModSort.New => "createdAt",
            NexusModSort.Updated => "updatedAt",
            _ => "endorsements"
        };

        var payload = new
        {
            query = """
                query SearchMods($filter: ModsFilter, $sort: [ModsSort!], $count: Int, $offset: Int) {
                  mods(filter: $filter, sort: $sort, count: $count, offset: $offset) {
                    totalCount
                    nodes {
                      uid
                      modId
                      name
                      summary
                      version
                      author
                      thumbnailUrl
                      downloads
                      endorsements
                      fileSize
                      adultContent
                      supportsVortex
                      updatedAt
                      modCategory { name }
                    }
                  }
                }
                """,
            variables = new
            {
                filter,
                sort = new[] { new Dictionary<string, object> { [sortField] = new { direction = "DESC" } } },
                count = query.PageSize,
                offset = (query.Page - 1) * query.PageSize
            }
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, GraphQlAddress)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json")
        };

        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.TryAddWithoutValidation("apikey", apiKey.Trim());

        using var response = await SendRequestAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        _logger?.Debug($"Nexus GraphQL search: HTTP {(int)response.StatusCode}");
        if (!response.IsSuccessStatusCode)
            throw CreateException(response, body, !string.IsNullOrWhiteSpace(apiKey));

        var envelope = JsonSerializer.Deserialize<GraphQlEnvelope<GraphQlModsData>>(body, JsonOptions);
        if (envelope?.Errors is { Count: > 0 })
            throw new NexusApiException("Nexus 搜索暂时不可用：" + envelope.Errors[0].Message, (int)response.StatusCode, body);
        if (envelope?.Data?.Mods is null)
            throw new NexusApiException("Nexus 搜索返回了空结果。", (int)response.StatusCode, body);

        var nodes = envelope.Data.Mods.Nodes;
        var mods = nodes.Select(node => new NexusModSummary(
                node.Uid,
                node.ModId.ToString(),
                node.Name,
                node.Summary,
                node.Version,
                node.Author,
                node.ModCategory?.Name,
                node.ThumbnailUrl,
                node.Endorsements,
                node.Downloads,
                node.FileSize,
                node.UpdatedAt,
                node.AdultContent,
                node.SupportsVortex))
            .ToList();

        return new NexusSearchResult(mods, query.Page, query.PageSize, envelope.Data.Mods.TotalCount);
    }

    private async Task<NexusSearchResult> SearchModsV3Async(
        string gameDomain,
        NexusSearchQuery query,
        string apiKey,
        CancellationToken cancellationToken)
    {
        var payload = new
        {
            filters = new
            {
                games = new[] { gameDomain },
                adult = query.IncludeAdult ? "include" : "exclude"
            },
            sort = new
            {
                field = query.Sort switch
                {
                    NexusModSort.Downloads => "downloads",
                    NexusModSort.New => "new",
                    NexusModSort.Updated => "updated",
                    _ => "endorsements"
                },
                direction = "desc"
            },
            pagination = new
            {
                type = "page",
                page = query.Page,
                page_size = query.PageSize
            }
        };

        var envelope = await SendAsync<SearchData>(
            HttpMethod.Post,
            "mods/search",
            payload,
            cancellationToken, apiKey);

        var mods = envelope.Data?.Mods.Select(MapSummary).ToList() ?? [];
        if (!string.IsNullOrWhiteSpace(query.Text))
        {
            mods = mods
                .Where(mod =>
                    mod.Name.Contains(query.Text, StringComparison.OrdinalIgnoreCase)
                    || (mod.Summary?.Contains(query.Text, StringComparison.OrdinalIgnoreCase) ?? false)
                    || (mod.Author?.Contains(query.Text, StringComparison.OrdinalIgnoreCase) ?? false))
                .ToList();
        }

        var meta = envelope.Meta;
        return new NexusSearchResult(
            mods,
            meta?.Page ?? query.Page,
            meta?.PageSize ?? query.PageSize,
            string.IsNullOrWhiteSpace(query.Text) ? meta?.TotalCount ?? mods.Count : mods.Count);
    }

    public async Task<IReadOnlySet<string>?> GetRecentlyUpdatedIdsAsync(
        string gameDomain, string period, CancellationToken cancellationToken = default)
    {
        var key = _apiKeyProvider();
        if (string.IsNullOrWhiteSpace(key)) return null;
        var url = $"{LegacyBaseAddress}games/{Uri.EscapeDataString(gameDomain)}/mods/updated.json?period={Uri.EscapeDataString(period)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("apikey", key.Trim());
        using var response = await SendRequestAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;

        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var mods = JsonSerializer.Deserialize<List<RecentMod?>>(body, JsonOptions);
            if (mods is null || mods.Any(mod => mod is null || mod.ModId <= 0)) return null;
            return mods.Select(mod => mod!.ModId.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToHashSet();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record RecentMod([property: JsonPropertyName("mod_id")] long ModId);

    public async Task<NexusModDetails> GetModAsync(
        string gameDomain,
        string gameScopedId,
        CancellationToken cancellationToken = default)
    {
        _logger?.Debug($"Nexus mod details: domain={gameDomain}, mod={gameScopedId}");
        var envelope = await SendAsync<ModDetailsDto>(
            HttpMethod.Get,
            $"games/{Uri.EscapeDataString(gameDomain)}/mods/{Uri.EscapeDataString(gameScopedId)}",
            null,
            cancellationToken);

        var mod = envelope.Data ?? throw new NexusApiException("Nexus 返回了空的模组详情。");
        var stats = mod.Stats ?? new StatsDto();
        var summary = new NexusModSummary(
            mod.Id,
            mod.GameScopedId,
            mod.Name,
            null,
            mod.Version,
            mod.Author,
            mod.Category?.Name,
            mod.PrimaryImage?.ThumbnailUrl ?? mod.PrimaryImage?.Url,
            stats.Endorsements,
            stats.Downloads,
            0,
            null,
            mod.AdultContent,
            false);
        var gallery = mod.GalleryImages?
            .Select(image => image.Url)
            .OfType<string>()
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .ToList() ?? [];

        return new NexusModDetails(summary, mod.Description, gallery, mod.AdultContent);
    }

    public async Task<IReadOnlyList<NexusModFile>> GetFilesAsync(
        string modId,
        CancellationToken cancellationToken = default)
    {
        _logger?.Debug($"Nexus files: modUid={modId}");
        var envelope = await SendAsync<ModFilesData>(
            HttpMethod.Get,
            $"mods/{Uri.EscapeDataString(modId)}/files",
            null,
            cancellationToken);

        var files = envelope.Data?.ModFiles ?? throw new NexusApiException("Nexus 返回的模组文件列表缺失。");
        return files.Select(file => new NexusModFile(
                file.Id,
                file.Name,
                file.IsActive,
                file.LastFileUploadedAt,
                file.VersionsCount,
                file.AllowModManagerDownload,
                file.PrimaryModManagerDownload))
            .ToList();
    }

    public async Task<IReadOnlyList<NexusFileVersion>> GetFileVersionsAsync(
        string modFileId,
        CancellationToken cancellationToken = default)
    {
        _logger?.Debug($"Nexus file versions: fileId={modFileId}");
        var envelope = await SendAsync<FileVersionsData>(
            HttpMethod.Get,
            $"mod-files/{Uri.EscapeDataString(modFileId)}/versions",
            null,
            cancellationToken);

        var versions = envelope.Data?.Versions ?? throw new NexusApiException("Nexus 返回的文件版本列表缺失。");
        return versions.Select(version => new NexusFileVersion(
                version.Id,
                version.GameScopedId,
                version.Name,
                version.Version,
                version.Category,
                version.UploadedAt,
                version.IsPrimary))
            .ToList();
    }

    public async Task<long?> GetLegacyFileIdAsync(
        string gameDomain,
        string modId,
        string name,
        string version,
        DateTimeOffset? uploadedAt,
        CancellationToken cancellationToken = default)
    {
        var apiKey = _apiKeyProvider();
        if (string.IsNullOrWhiteSpace(apiKey)) return null;

        var url = $"{LegacyBaseAddress}games/{Uri.EscapeDataString(gameDomain)}/mods/{Uri.EscapeDataString(modId)}/files.json";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("apikey", apiKey.Trim());

        using var response = await SendRequestAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _logger?.Debug($"Legacy file list failed: HTTP {(int)response.StatusCode}");
            return null;
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        List<LegacyFileDto> files;
        try
        {
            // /v1/.../files.json returns an object with a "files" array, not a
            // bare array. Accept both shapes so older fixtures/clients keep
            // working.
            files = body.TrimStart().StartsWith('[')
                ? JsonSerializer.Deserialize<List<LegacyFileDto>>(body, JsonOptions) ?? []
                : JsonSerializer.Deserialize<LegacyFilesResponse>(body, JsonOptions)?.Files ?? [];
        }
        catch (JsonException)
        {
            return null;
        }

        static string Normalize(string? value) =>
            string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim().ToLowerInvariant();

        static string NormalizeVersion(string? value)
        {
            var normalized = Normalize(value);
            return normalized.StartsWith('v') ? normalized[1..] : normalized;
        }

        var wantedName = Normalize(name);
        var wantedVersion = NormalizeVersion(version);
        var candidates = files.Where(file => file.FileId > 0 && (wantedVersion.Length == 0 ||
            NormalizeVersion(NexusVersionText.ResolveLegacyFile(modId, file.Version, file.FileName, file.Name)) == wantedVersion)).ToList();
        var named = candidates.Where(file => wantedName.Length > 0 &&
            (Normalize(file.Name) == wantedName || Normalize(file.FileName) == wantedName)).ToList();
        if (named.Count > 0) candidates = named;
        if (uploadedAt is { } uploaded)
        {
            var timed = candidates.Where(file => file.UploadedTimestamp == uploaded.ToUnixTimeSeconds()).ToList();
            if (timed.Count > 0) candidates = timed;
        }
        return candidates.Count == 1 ? candidates[0].FileId : null;
    }

    public async Task<string?> GetLegacyFileVersionAsync(string gameDomain, string modId, long fileId,
        CancellationToken cancellationToken = default)
    {
        var url = $"{LegacyBaseAddress}games/{Uri.EscapeDataString(gameDomain)}/mods/{Uri.EscapeDataString(modId)}/files/{fileId}.json";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var key = _apiKeyProvider();
        if (string.IsNullOrWhiteSpace(key)) return null;
        request.Headers.TryAddWithoutValidation("apikey", key.Trim());
        using var response = await SendRequestAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode) throw CreateException(response, body, true);
        var file = JsonSerializer.Deserialize<LegacyFileDto>(body, JsonOptions);
        return file?.FileId == fileId
            ? NexusVersionText.ResolveLegacyFile(modId, file.Version, file.FileName, file.Name)
            : null;
    }

    private sealed class LegacyFilesResponse
    {
        [JsonPropertyName("files")]
        public List<LegacyFileDto> Files { get; init; } = [];
    }

    private sealed class LegacyFileDto
    {
        [JsonPropertyName("file_id")]
        public long FileId { get; init; }

        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("version")]
        public string? Version { get; init; }

        [JsonPropertyName("file_name")]
        public string? FileName { get; init; }

        [JsonPropertyName("mod_version")]
        public string? ModVersion { get; init; }

        [JsonPropertyName("uploaded_timestamp")]
        public long UploadedTimestamp { get; init; }

        [JsonPropertyName("is_primary")]
        public bool IsPrimary { get; init; }
    }

    public async Task<IReadOnlyList<NexusDownloadLink>> GetDownloadLinksAsync(
        string gameDomain,
        string fileVersionGameScopedId,
        CancellationToken cancellationToken = default)
    {
        _logger?.Debug($"Nexus download link: domain={gameDomain}, gameScopedVersion={fileVersionGameScopedId}");
        var envelope = await SendAsync<DownloadLinksData>(
            HttpMethod.Get,
            $"games/{Uri.EscapeDataString(gameDomain)}/mod-file-versions/{Uri.EscapeDataString(fileVersionGameScopedId)}/download-link",
            null,
            cancellationToken);

        return envelope.Data?.Links?
            .Select(link => new NexusDownloadLink(link.Name, link.Url))
            .ToList() ?? [];
    }

    public Task<NexusAccountStatus> GetAccountStatusAsync(CancellationToken cancellationToken = default) =>
        TestAccountAsync(_apiKeyProvider() ?? string.Empty, cancellationToken);

    public async Task<NexusAccountStatus> TestAccountAsync(string draftKey, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            LegacyBaseAddress + "users/validate.json");

        var apiKey = draftKey;
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new NexusApiException("未配置 Nexus API Key。", 401);

        request.Headers.TryAddWithoutValidation("apikey", apiKey.Trim());

        using var response = await SendRequestAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        _logger?.Debug($"Nexus account validate: HTTP {(int)response.StatusCode}");

        if (!response.IsSuccessStatusCode)
            throw CreateException(response, body, !string.IsNullOrWhiteSpace(apiKey));

        try
        {
            var dto = JsonSerializer.Deserialize<ValidationDto>(body, JsonOptions)
                      ?? throw new NexusApiException("Nexus 返回了空的账号信息。");
            return new NexusAccountStatus(
                dto.Name,
                dto.UserId,
                dto.IsPremium,
                dto.IsSupporter,
                ReadHeader(response, "x-rl-daily-remaining"),
                ReadHeader(response, "x-rl-hourly-remaining"));
        }
        catch (JsonException exception)
        {
            throw new NexusApiException("Nexus 账号信息无法解析。", (int)response.StatusCode, body, exception);
        }
    }

    private static long? ReadHeader(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values)
        && long.TryParse(values.FirstOrDefault(), out var value)
            ? value
            : null;

    public async Task<IReadOnlyList<NexusDownloadLink>> GetNxmDownloadLinksAsync(
        string gameDomain,
        long modId,
        long fileId,
        string? key,
        long? expires,
        CancellationToken cancellationToken = default)
    {
        _logger?.Debug($"NXM download link request: domain={gameDomain}, mod={modId}, file={fileId}, hasKey={!string.IsNullOrWhiteSpace(key)}");

        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(key) && expires is not null)
        {
            query.Add("key=" + Uri.EscapeDataString(key));
            query.Add("expires=" + expires.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        var url = $"{LegacyBaseAddress}games/{Uri.EscapeDataString(gameDomain)}/mods/{modId}/files/{fileId}/download_link.json";
        if (query.Count > 0) url += "?" + string.Join("&", query);

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var apiKey = _apiKeyProvider();
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.TryAddWithoutValidation("apikey", apiKey.Trim());
        request.Headers.TryAddWithoutValidation("Application-Name", "ModificationsKnown");
        request.Headers.TryAddWithoutValidation("Application-Version", "0.1.2");

        using var response = await SendRequestAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        _logger?.Debug($"NXM download link: HTTP {(int)response.StatusCode}");

        if (!response.IsSuccessStatusCode)
        {
            _logger?.Warn($"NXM download link failed: HTTP {(int)response.StatusCode}");
            throw CreateException(response, body, !string.IsNullOrWhiteSpace(apiKey));
        }

        try
        {
            var links = JsonSerializer.Deserialize<List<LegacyDownloadLinkDto>>(body, JsonOptions) ?? [];
            return links
                .Where(link => !string.IsNullOrWhiteSpace(link.Uri))
                .Select(link => new NexusDownloadLink(link.Name ?? "Nexus CDN", link.Uri!))
                .ToList();
        }
        catch (JsonException exception)
        {
            throw new NexusApiException("Nexus 返回的 NXM 下载链接结构无法解析。", (int)response.StatusCode, body, exception);
        }
    }

    public void Dispose() => _httpClient.Dispose();

    private async Task<ApiEnvelope<T>> SendAsync<T>(
        HttpMethod method,
        string relativePath,
        object? payload,
        CancellationToken cancellationToken,
        string? requestKey = null)
    {
        using var request = new HttpRequestMessage(method, relativePath);

        var apiKey = requestKey ?? _apiKeyProvider();
        if (!string.IsNullOrWhiteSpace(apiKey))
            request.Headers.TryAddWithoutValidation("apikey", apiKey.Trim());

        if (payload is not null)
        {
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await SendRequestAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        _logger?.Debug($"Nexus API {(int)response.StatusCode} {method} {relativePath}");

        if (!response.IsSuccessStatusCode)
        {
            _logger?.Warn($"Nexus API failed: {(int)response.StatusCode} {method} {relativePath}");
            throw CreateException(response, body, !string.IsNullOrWhiteSpace(apiKey));
        }

        try
        {
            var envelope = JsonSerializer.Deserialize<ApiEnvelope<T>>(body, JsonOptions);
            return envelope ?? throw new NexusApiException("Nexus 返回了无法解析的响应。");
        }
        catch (JsonException exception)
        {
            throw new NexusApiException("Nexus 返回的 JSON 结构已变化，暂时无法解析。", (int)response.StatusCode, body, exception);
        }
    }

    private async Task<HttpResponseMessage> SendRequestAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Task<HttpResponseMessage> sending;
        lock (_cooldownLock)
        {
            var remaining = _retryAt - _clock.GetUtcNow();
            if (remaining > TimeSpan.Zero)
                throw new NexusApiException("Nexus API 请求过于频繁，请稍后再试。", 429, retryAfter: remaining);
            sending = _httpClient.SendAsync(request, token);
        }
        var response = await sending.ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.TooManyRequests) return response;
        using (response)
        {
            var error = CreateException(response, string.Empty);
            var until = error.GetRetryAt(_clock.GetUtcNow());
            lock (_cooldownLock)
                if (until > _retryAt) _retryAt = until;
            throw error;
        }
    }

    private NexusApiException CreateException(HttpResponseMessage response, string body, bool sentApiKey = true)
    {
        var status = response.StatusCode;
        var message = status switch
        {
            HttpStatusCode.BadRequest => "NXM 下载授权无效。请回到 Nexus 文件页重新点击“Mod manager download”。",
            HttpStatusCode.Unauthorized when !sentApiKey => "此操作需要 Nexus API Key。请在设置中填写。",
            HttpStatusCode.Unauthorized => "Nexus API Key 无效或已过期。请在设置中重新填写。",
            HttpStatusCode.Forbidden => "Nexus 拒绝了该请求。免费账号通常无法直接生成下载链接；请使用“在 Nexus 打开”，或配置 Premium API Key。",
            HttpStatusCode.NotFound => "Nexus 上找不到该模组或文件。",
            HttpStatusCode.Gone => "NXM 下载授权已过期。请回到 Nexus 文件页重新点击“Mod manager download”。",
            HttpStatusCode.TooManyRequests => "Nexus API 请求过于频繁，请稍后再试。",
            _ => $"Nexus 请求失败（HTTP {(int)status}）。"
        };

        var retry = response.Headers.RetryAfter;
        return new NexusApiException(message, (int)status, body,
            retryAfter: retry?.Delta ?? retry?.Date - _clock.GetUtcNow());
    }

    private static NexusModSummary MapSummary(ModSummaryDto mod) => new(
        mod.Id,
        mod.GameScopedId,
        mod.Name,
        mod.Summary,
        mod.Version,
        mod.Author?.Name,
        mod.Category?.Name,
        mod.ThumbnailUrl,
        mod.Endorsements,
        mod.Downloads,
        mod.FileSizeKilobytes,
        mod.UpdatedAt,
        mod.Adult,
        mod.SupportsVortex);

    private sealed class ApiEnvelope<T>
    {
        [JsonPropertyName("data")]
        public T? Data { get; init; }

        [JsonPropertyName("meta")]
        public MetaDto? Meta { get; init; }
    }

    private sealed class MetaDto
    {
        [JsonPropertyName("page")]
        public int Page { get; init; }

        [JsonPropertyName("page_size")]
        public int PageSize { get; init; }

        [JsonPropertyName("total_count")]
        public int TotalCount { get; init; }
    }

    private sealed class SearchData
    {
        [JsonPropertyName("mods")]
        public List<ModSummaryDto> Mods { get; init; } = [];
    }

    private sealed class ModFilesData
    {
        [JsonPropertyName("mod_files")]
        public List<ModFileDto>? ModFiles { get; init; }
    }

    private sealed class FileVersionsData
    {
        [JsonPropertyName("versions")]
        public List<FileVersionDto>? Versions { get; init; }
    }

    private sealed class DownloadLinksData
    {
        [JsonPropertyName("links")]
        public List<DownloadLinkDto> Links { get; init; } = [];
    }

    private class ModSummaryDto
    {
        [JsonPropertyName("id")]
        public string Id { get; init; } = string.Empty;

        [JsonPropertyName("game_scoped_id")]
        public string GameScopedId { get; init; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; init; } = string.Empty;

        [JsonPropertyName("summary")]
        public string? Summary { get; init; }

        [JsonPropertyName("version")]
        public string? Version { get; init; }

        [JsonPropertyName("author")]
        public AuthorDto? Author { get; init; }

        [JsonPropertyName("category")]
        public CategoryDto? Category { get; init; }

        [JsonPropertyName("thumbnail_url")]
        public string? ThumbnailUrl { get; init; }

        [JsonPropertyName("endorsements")]
        public long Endorsements { get; init; }

        [JsonPropertyName("downloads")]
        public long Downloads { get; init; }

        [JsonPropertyName("file_size_kilobytes")]
        public long FileSizeKilobytes { get; init; }

        [JsonPropertyName("updated_at")]
        public DateTimeOffset? UpdatedAt { get; init; }

        [JsonPropertyName("adult")]
        public bool Adult { get; init; }

        [JsonPropertyName("supports_vortex")]
        public bool SupportsVortex { get; init; }
    }

    private sealed class ModDetailsDto
    {
        [JsonPropertyName("id")]
        public string Id { get; init; } = string.Empty;

        [JsonPropertyName("game_scoped_id")]
        public string GameScopedId { get; init; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; init; } = string.Empty;

        [JsonPropertyName("description")]
        public string? Description { get; init; }

        [JsonPropertyName("version")]
        public string? Version { get; init; }

        [JsonPropertyName("author")]
        public string? Author { get; init; }

        [JsonPropertyName("category")]
        public CategoryDto? Category { get; init; }

        [JsonPropertyName("adult_content")]
        public bool AdultContent { get; init; }

        [JsonPropertyName("stats")]
        public StatsDto? Stats { get; init; }

        [JsonPropertyName("primary_image")]
        public ImageDto? PrimaryImage { get; init; }

        [JsonPropertyName("gallery_images")]
        public List<ImageDto>? GalleryImages { get; init; }
    }

    private sealed class StatsDto
    {
        [JsonPropertyName("downloads")]
        public long Downloads { get; init; }

        [JsonPropertyName("endorsements")]
        public long Endorsements { get; init; }
    }

    private sealed class ImageDto
    {
        [JsonPropertyName("url")]
        public string? Url { get; init; }

        [JsonPropertyName("thumbnail_url")]
        public string? ThumbnailUrl { get; init; }
    }

    private sealed class ModFileDto
    {
        [JsonPropertyName("id")]
        public string Id { get; init; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; init; } = string.Empty;

        [JsonPropertyName("is_active")]
        public bool IsActive { get; init; }

        [JsonPropertyName("last_file_uploaded_at")]
        public DateTimeOffset? LastFileUploadedAt { get; init; }

        [JsonPropertyName("versions_count")]
        public int VersionsCount { get; init; }

        [JsonPropertyName("allow_mod_manager_download")]
        public bool AllowModManagerDownload { get; init; } = true;

        [JsonPropertyName("primary_mod_manager_download")]
        public bool PrimaryModManagerDownload { get; init; }
    }

    private sealed class FileVersionDto
    {
        [JsonPropertyName("id")]
        public string Id { get; init; } = string.Empty;

        [JsonPropertyName("game_scoped_id")]
        public string GameScopedId { get; init; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; init; } = string.Empty;

        [JsonPropertyName("version")]
        public string Version { get; init; } = string.Empty;

        [JsonPropertyName("category")]
        public string Category { get; init; } = string.Empty;

        [JsonPropertyName("uploaded_at")]
        public DateTimeOffset? UploadedAt { get; init; }

        [JsonPropertyName("is_primary")]
        public bool IsPrimary { get; init; }
    }

    private sealed class DownloadLinkDto
    {
        [JsonPropertyName("name")]
        public string Name { get; init; } = string.Empty;

        [JsonPropertyName("url")]
        public string Url { get; init; } = string.Empty;
    }

    private sealed class ValidationDto
    {
        [JsonPropertyName("user_id")]
        public long UserId { get; init; }

        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("is_premium")]
        public bool IsPremium { get; init; }

        [JsonPropertyName("is_supporter")]
        public bool IsSupporter { get; init; }
    }

    private sealed class LegacyDownloadLinkDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("URI")]
        public string? Uri { get; init; }
    }

    private sealed class GraphQlEnvelope<T>
    {
        [JsonPropertyName("data")]
        public T? Data { get; init; }

        [JsonPropertyName("errors")]
        public List<GraphQlError>? Errors { get; init; }
    }

    private sealed class GraphQlError
    {
        [JsonPropertyName("message")]
        public string Message { get; init; } = string.Empty;
    }

    private sealed class GraphQlModsData
    {
        [JsonPropertyName("mods")]
        public GraphQlModPage? Mods { get; init; }
    }

    private sealed class GraphQlModPage
    {
        [JsonPropertyName("totalCount")]
        public int TotalCount { get; init; }

        [JsonPropertyName("nodes")]
        public List<GraphQlModNode> Nodes { get; init; } = [];
    }

    private sealed class GraphQlModNode
    {
        [JsonPropertyName("uid")]
        public string Uid { get; init; } = string.Empty;

        [JsonPropertyName("modId")]
        public long ModId { get; init; }

        [JsonPropertyName("name")]
        public string Name { get; init; } = string.Empty;

        [JsonPropertyName("summary")]
        public string? Summary { get; init; }

        [JsonPropertyName("version")]
        public string? Version { get; init; }

        [JsonPropertyName("author")]
        public string? Author { get; init; }

        [JsonPropertyName("thumbnailUrl")]
        public string? ThumbnailUrl { get; init; }

        [JsonPropertyName("downloads")]
        public long Downloads { get; init; }

        [JsonPropertyName("endorsements")]
        public long Endorsements { get; init; }

        [JsonPropertyName("fileSize")]
        public long FileSize { get; init; }

        [JsonPropertyName("adultContent")]
        public bool AdultContent { get; init; }

        [JsonPropertyName("supportsVortex")]
        public bool SupportsVortex { get; init; }

        [JsonPropertyName("updatedAt")]
        public DateTimeOffset? UpdatedAt { get; init; }

        [JsonPropertyName("modCategory")]
        public CategoryDto? ModCategory { get; init; }
    }

    private sealed class AuthorDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; init; }
    }

    private sealed class CategoryDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; init; }
    }
}
