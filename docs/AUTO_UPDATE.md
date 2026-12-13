# 模组与启动器更新

> 最近核对：2026-12-13，Windows 桌面预览分支。

## 1. 模组更新检查

入口：已安装模组 → **检查更新**。手动触发，不做后台轮询。

流程：

1. 收集有关联且可安全替换的包，按游戏域和 Nexus 模组 ID 合并相同的查询。
2. 本次运行中，5 分钟内的成功结果可复用。已知游戏、有 Key 且有检查基线时，可先读 Nexus 的近期活动清单，缩小需要精查的范围。首次、无可用清单或距上次精查已达 28 天时执行精查。
3. 同一批最多同时精查两个远端模组。每个模组读取文件列表，再逐个取文件版本，复用已获取的数据。在所有候选中按原有版本规则比较。
4. 将候选与每个仍属于当前实例的本地包分别比较，保留各行更新资格。若收到 429，停止派发，保留已取得的结果，提示可重试时间；重新扫描后，迟到的旧请求不能覆盖新行。

注意：

- 版本字符串用 `VersionText.IsNewer` 做数值比较；无法解析时退化为字符串比较；
- NXM 安装按实际回传的域、模组和 legacy 文件 ID 确认上传版本；无法获取时使用可确认的文件名或归档插件证据。模组详情页上的版本属于页面，不能作为历史归档的已安装版本。
- 兼容旧清单时，MK 核对文件 ID、v3 文件组和已安装插件版本。证据冲突或文件元数据不可用时提示检查未完成，避免将该包计为最新；原本就没有版本记录的普通包仍走既有更新确认流程。
- 使用 `--console` 时，`[UpdateCheck]` 记录 `installedFile`、`source`、`dll`、实际比较值 `installed`、证据类型 `evidence`、`candidate` 和 `decision`，可直接对照重启前后的判断。
- 一次检查可能产生 `文件数 × 版本请求`，受 Nexus 免费账号配额限制；
- Nexus 的“最新版本”不保证适合当前游戏版本，徽标只是提示。

## 2. 单项更新 / 一键更新

入口：

- 已安装页条目 `⋯ → 更新到 vX…`；
- 顶部“一键更新”（存在可更新项时显示）。

步骤：

1. 解析最新文件/版本；
2. 请求 v3 直链。单项更新遇到 403 或请求成功但没有可用链接时，按下方说明在浏览器中继续；一键更新会跳过该项；
3. 可选“备份旧版本”（默认勾选）；
4. 将旧包移动到**同盘**的暂存目录 `包目录.mk-old-<id>`；
5. 若勾选备份，把暂存目录复制到：
   `%APPDATA%\ModificationsKnown\backups\<yyyyMMdd-HHmmss>\<包名>`
6. 调用安装器安装新包；如果归档是已知目标包，允许同时携带 `plugins` 根 DLL 与 `BepInEx/patchers` 附属文件；
7. 安装后比较旧/新包文件哈希；内容相同仍记录新版本并显示警告，但清除“可更新”徽标；
8. 只有**全部包成功**才删除暂存目录并保留备份（如勾选）；
9. 失败：删除半成品，把暂存目录移回原位置；暂存不存在时绝不删除仍存活的安装。

单项更新打开 Nexus 文件页后，使用 NXM 的用户点击 **Slow Download** 并允许浏览器打开 MK。选择“暂不”的用户在普通文件页手动下载压缩包，再拖回 MK 更新。若文件页打开失败，MK 只报告开页错误。直链请求返回 401 时单独按认证错误处理。

Together 这类归档的严格路径：

- 目标包目录：`BepInEx/plugins/Together/`；
- 附属文件：`BepInEx/plugins/CUCoreLib.dll`、`BepInEx/patchers/CT_AutoUpdateApplier.dll`；
- 附属文件写入包 manifest 的 `auxiliaryFiles`（相对游戏根目录、哈希）；卸载时只删除未被其他托管包声明且哈希未变的文件；
- 更新时若 `.disabled` 附属文件存在，新内容继续写为 `.disabled`，并清理同名的启用残留；已被 manifest 声明的根 DLL 不再在扫描器里显示为“本地模组”；
- `ArchiveInstallOptions(TargetPackageName, AllowAuxiliaryFiles)` 只在已知更新目标时启用附属文件；
- 普通安装仍拒绝无法归属的散放文件；散放根 DLL 不再出现在“可更新”列表。

为什么先移动到同盘：

- `Directory.Move` 不能跨卷；
- 同盘移动是原子/快速的回滚副本；
- 备份到 C 盘时用复制，允许游戏在 E 盘。

风险：

- 更新匹配依赖 Nexus game-scoped id、目录名或显示名，复杂多包归档可能只更新主包；
- 旧包有用户修改/新增文件时，当前实现仍会整体替换；更新前应确认；
- 备份不会自动清理；
- 没有依赖变更检查。

## 3. 启动器自更新

在「设置 → 启动器更新」点击「检查更新」。成功结果可复用 5 分钟，过期后按来源携带 ETag 请求。并发检查共享一次请求。清单与 API 的缓存、失败退避及重试时间相互独立，API 的旧限流记录不会阻止读取清单。

1. 优先请求 [GitHub Latest 的清单附件](https://github.com/HOPE-LGNF/modifications-known/releases/latest/download/latest.json)。检查与下载此附件均不需要 REST API 配额。清单上限 64 KiB，标签、三段稳定版本、`win-x64` 文件位置、字节数和 SHA-256 必须一致。见[生成工具及发布步骤](release-manifest.md)。
2. 若旧版缺少附件（404 或 410），5 分钟内复用缺失结果。网络或服务暂时不可用也会触发兼容检查，按响应头或退避时间恢复。兼容路径查询 GitHub REST API 的 `releases/latest`，仅显示稳定版本和官方发布页。即使接口返回文件哈希也不允许自动安装。API 冷却期间仍可打开官方发布页。
3. 如果下载到的清单无效、重定向指向未知来源或标签不匹配，MK 会停止自动安装，不使用旧的 API 结果替代。磁盘缓存只提供提示。重启后若要安装，必须取得完整的在线响应，单凭 304 无法开始安装。
4. 版本由 `VersionText.IsNewer` 与本地程序集版本比较。用户确认后，再核对版本、签名密钥编号、发布页、地址、字节数和摘要。如内容变化，需重新确认。
5. 程序下载至 `%TEMP%\ModificationsKnown-update`，边下载边计算 SHA-256。清单来源另外核对实际字节数。校验失败不会替换当前版本。校验通过后，PowerShell 辅助脚本等待 MK 退出、备份旧文件、替换并重启。

MK 对同一版本标签下的 `latest.json.sig` 和原始清单字节执行 ECDSA P-256/SHA-256 验证。只信任编译时内置的公钥。缺失签名、未知密钥、内容不符或签名请求失败，均停止自动安装。SHA-256 将下载的程序绑定到已验证的清单。此流程不包括 Windows Authenticode、差分更新或独立预览通道。

## 4. 主流启动器的做法（调研）

| 类型 | 代表 | 更新方式 | 校验/回退 |
|---|---|---|---|
| Electron | Vortex、CurseForge、VS Code | `electron-updater`/Squirrel 检查元数据，后台下载，退出/重启时应用 | 通常校验 sha512/签名；失败保留旧版本 |
| 独立启动器 | Playnite | 检查 Release，下载安装包/便携包，退出后安装 | 明确做文件完整性校验，失败提示重新下载 |
| Java 启动器 | Prism Launcher | 独立 updater 进程（`PrismExternalUpdater`）在退出后替换文件 | 下载后校验；失败保留旧文件 |
| 大型平台 | Steam、GOG Galaxy | 专用 bootstrap/updater + manifest/块哈希 + 差分补丁 | 以文件清单/块哈希校验，失败可重下 |

共同点：

1. 更新器与主程序分离（或退出后应用）；
2. 下载后必须校验（哈希/签名/manifest）；
3. 失败保留旧版本，不能把用户留在半更新状态；
4. 发布元数据（版本、资产、校验值）与安装包一起发布。

参考：

- [Vortex updater docs](https://github.com/nexus-mods/vortex/blob/cbe8654355d315943da54b6d3cd728ae39e13e3b/docs/updater.md)
- [electron-updater reference](https://github.com/pedronauck/skills/blob/8a05756d6bdb8e1057769f9765ad1f13b5abd4ec/skills/curated/electron-builder/references/auto-update.md)
- [Playnite integrity check error](https://errors.standardbeagle.com/JosefNemec/Playnite/update-file-integrity-check-failed/)
- [PrismExternalUpdater](https://cdn.jsdelivr.net/gh/PrismLauncher/PrismLauncher@develop/launcher/updater/PrismExternalUpdater.h)

## 5. 下一步

1. 给启动器 Release 增加代码签名 / Authenticode 校验；
2. 保留上一版 exe，替换失败自动回滚；
3. 增加稳定/预览更新通道；
4. 更新前检测用户修改文件，提供“保留/取消”而不是整体替换；
5. 备份保留策略（最近 N 份/按时间清理）。
