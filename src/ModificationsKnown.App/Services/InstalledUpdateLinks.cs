using ModificationsKnown.Core.Diagnostics;
using ModificationsKnown.Core.Nexus;

namespace ModificationsKnown.App.Services;

public sealed class InstalledUpdateLinks(
    INexusModsClient nexus,
    IAppLogger logger,
    Action<string, StatusKind> setStatus,
    Action<string> openPage)
{
    public async Task<NexusDownloadLink?> GetOrOpenFilePageAsync(
        string domain, NexusMatch match, LatestFile latest, string name, bool useNxm)
    {
        var fileVersionId = latest.Version.GameScopedId;
        string reason;
        try
        {
            var links = await nexus.GetDownloadLinksAsync(domain, fileVersionId);
            logger.Info($"[Update] download links for fileVersion={fileVersionId}: {links.Count}");
            var link = links.FirstOrDefault(candidate =>
                Uri.TryCreate(candidate.Url, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps));
            if (link is not null) return link;
            reason = $"Nexus 没有为「{name}」返回可用直链。";
        }
        catch (NexusApiException exception) when (exception.StatusCode == 403)
        {
            logger.Warn($"[Update] download-link failed status=403 fileVersion={fileVersionId} nxm={useNxm}");
            reason = $"Nexus 拒绝了「{name}」的直链请求（403）。";
        }

        if (await TryOpenFilePageAsync(domain, match, latest, useNxm))
        {
            var nextStep = useNxm
                ? "请在 Nexus 文件页选择 Slow Download，并允许浏览器打开 MK，继续通过 NXM 更新。"
                : "请在普通 Nexus 文件页选择 Slow Download，下载压缩包后拖入 MK 更新。";
            setStatus(reason + nextStep, StatusKind.Warning);
        }
        return null;
    }

    internal async Task<bool> TryOpenFilePageAsync(string domain, NexusMatch match, LatestFile? latest, bool useNxm)
    {
        var url = $"https://www.nexusmods.com/{domain}/mods/{match.GameScopedId}?tab=files";
        long? legacyFileId = null;
        try
        {
            if (latest is not null)
            {
                legacyFileId = await nexus.GetLegacyFileIdAsync(domain, match.GameScopedId,
                    latest.Version.Name, latest.EffectiveVersion, latest.Version.UploadedAt);
                legacyFileId ??= await nexus.GetLegacyFileIdAsync(domain, match.GameScopedId,
                    latest.File.Name, latest.EffectiveVersion, latest.File.LastUploadedAt);
            }
        }
        catch (Exception exception)
        {
            logger.Warn($"[Update] legacy file id lookup failed: {exception.Message}");
        }

        if (legacyFileId is not null)
            url += $"&file_id={legacyFileId.Value}";
        else
            logger.Warn("[Update] no legacy file id; opening file page without file_id");
        if (useNxm) url += "&nmm=1";

        logger.Info($"[Update] nxm={useNxm} opening {url}");
        try
        {
            openPage(url);
            return true;
        }
        catch (Exception exception)
        {
            logger.Error("[Update] failed to open Nexus file page", exception);
            setStatus($"打开浏览器失败：{exception.Message}", StatusKind.Error);
            return false;
        }
    }
}
