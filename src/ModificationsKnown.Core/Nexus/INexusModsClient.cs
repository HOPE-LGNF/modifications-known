namespace ModificationsKnown.Core.Nexus;

public sealed class NexusApiException : Exception
{
    public NexusApiException(string message, int? statusCode = null, string? responseBody = null, Exception? inner = null,
        TimeSpan? retryAfter = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        ResponseBody = responseBody;
        RetryAfter = retryAfter;
    }

    public TimeSpan? RetryAfter { get; }

    public DateTimeOffset GetRetryAt(DateTimeOffset now)
    {
        var delay = RetryAfter is { } retry && retry > TimeSpan.Zero ? retry : TimeSpan.FromMinutes(1);
        return delay < DateTimeOffset.MaxValue - now ? now + delay : DateTimeOffset.MaxValue;
    }

    public int? StatusCode { get; }

    public string? ResponseBody { get; }

    public bool IsUnauthorized => StatusCode is 401 or 403;

    public bool IsNotFound => StatusCode == 404;
}

public interface INexusModsClient
{
    /// <summary>
    /// Catalog search. The implementation uses Nexus GraphQL for name search
    /// and falls back to the documented v3 search endpoint.
    /// </summary>
    Task<NexusSearchResult> SearchModsAsync(
        string gameDomain,
        NexusSearchQuery query,
        CancellationToken cancellationToken = default);

    // Settings probes use draft values scoped to this request, never the shared settings object.
    Task<NexusSearchResult> TestConnectionAsync(string gameDomain, NexusSearchQuery query, string draftKey,
        CancellationToken cancellationToken = default) => SearchModsAsync(gameDomain, query, cancellationToken);

    Task<NexusAccountStatus> TestAccountAsync(string draftKey, CancellationToken cancellationToken = default) =>
        GetAccountStatusAsync(cancellationToken);

    /// <summary>v1 activity for 1d, 1w or 1m. Null means the feed is unavailable.</summary>
    Task<IReadOnlySet<string>?> GetRecentlyUpdatedIdsAsync(
        string gameDomain, string period, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlySet<string>?>(null);

    /// <summary>Details for a game-scoped mod id.</summary>
    Task<NexusModDetails> GetModAsync(
        string gameDomain,
        string gameScopedId,
        CancellationToken cancellationToken = default);

    /// <summary>Files belonging to a mod. The id is the composite mod UID.</summary>
    Task<IReadOnlyList<NexusModFile>> GetFilesAsync(
        string modId,
        CancellationToken cancellationToken = default);

    /// <summary>Versions belonging to a mod file id.</summary>
    Task<IReadOnlyList<NexusFileVersion>> GetFileVersionsAsync(
        string modFileId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Signed CDN links for a game-scoped file version id. Free accounts may get
    /// 403 unless the file has direct downloads enabled; callers should offer a
    /// browser fallback.
    /// </summary>
    /// <summary>
    /// Resolves the legacy v1 file id (the value used by the website's
    /// ?file_id= parameter) for a v3 file version.
    /// </summary>
    Task<long?> GetLegacyFileIdAsync(
        string gameDomain,
        string modId,
        string name,
        string version,
        DateTimeOffset? uploadedAt,
        CancellationToken cancellationToken = default);

    /// <summary>The specific v1 upload named by an nxm link, including archived files.</summary>
    Task<string?> GetLegacyFileVersionAsync(string gameDomain, string modId, long fileId,
        CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

    Task<IReadOnlyList<NexusDownloadLink>> GetDownloadLinksAsync(
        string gameDomain,
        string fileVersionGameScopedId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Legacy v1 download-link lookup used by NXM links. The NXM link supplies
    /// mod/file ids and, for free accounts, a short-lived key/expires pair.
    /// </summary>
    /// <summary>
    /// v1 /users/validate.json. Used to show the account tier explicitly instead
    /// of inferring it from a 403.
    /// </summary>
    Task<NexusAccountStatus> GetAccountStatusAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<NexusDownloadLink>> GetNxmDownloadLinksAsync(
        string gameDomain,
        long modId,
        long fileId,
        string? key,
        long? expires,
        CancellationToken cancellationToken = default);
}
