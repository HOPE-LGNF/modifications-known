<p align="center">
  <img src="docs/images/home.jpg" alt="已知改装 / Modifications Known 概览页" width="100%">
</p>

<h1 align="center">已知改装 · Modifications Known</h1>

<p align="center">
  为《未知伤亡 / Casualties Unknown》打造的本地优先 BepInEx 模组管理器。
</p>

<p align="center">
  <img alt="Status: beta" src="https://img.shields.io/badge/status-beta-orange">
  <img alt="Platform: Windows" src="https://img.shields.io/badge/platform-Windows-0078D4">
  <img alt=".NET 8" src="https://img.shields.io/badge/.NET-8.0-512BD4">
  <img alt="Avalonia 11" src="https://img.shields.io/badge/Avalonia-11.3-8B44D8">
  <img alt="License: Apache-2.0" src="https://img.shields.io/badge/license-Apache--2.0-blue">
</p>

> 一个安静、可靠、可解释的模组管理器：不隐藏文件系统，不静默覆盖，不让免费账号在 403 面前一脸问号。

**当前版本：`0.7.0-beta`** · [下载 Release](https://github.com/HOPE-LGNF/modifications-known/releases/tag/v0.7.0-beta)  
**平台：** Windows 10/11 · **运行时：** .NET 8 · **UI：** Avalonia 11

---

## 目录

- [为什么是 MK](#为什么是-mk)
- [功能](#功能)
- [界面](#界面)
- [快速开始](#快速开始)
- [模组安装与更新](#模组安装与更新)
- [Nexus 与 NXM](#nexus-与-nxm)
- [存档隔离](#存档隔离)
- [主题](#主题)
- [启动器更新](#启动器更新)
- [构建](#构建)
- [目录结构](#目录结构)
- [安全边界](#安全边界)
- [已知限制](#已知限制)
- [文档](#文档)
- [许可证](#许可证)

## 为什么是 MK

大多数模组管理器假设用户只玩一个游戏版本、只从一个来源安装、并且愿意接受“安装失败但不知道失败在哪”。

《未知伤亡》的正式版与试玩版会并行存在，BepInEx 模组又经常以“一个文件夹 = 一个包”的形式分发。MK 围绕这两个现实设计：

- **实例是一等公民**：每个游戏目录有自己的 BepInEx、存档 profile、Mod 组和 Nexus 来源记录。
- **包是操作单位**：多 DLL 模组整体启停、整体卸载，而不是逐个 DLL 猜测。
- **写入可解释**：安装前预检、包内 manifest、哈希校验、失败报告具体到包。
- **本地优先**：配置、日志、缓存、备份都在本机；没有账号后端，也不上传模组文件。

## 功能

### 游戏与实例

- 读取 Steam `appmanifest`，同时识别正式版与试玩版；也支持手动选择 exe/目录。
- 多实例切换：首页、已安装、存档、Mod 组都跟随当前实例。
- 实例别名、重新探测 Steam 库、删除实例（带存档复制/移动/保留流程）。
- 启动检测：Steam 实例走 `steam://`，非 Steam 实例直接启动自己的 exe。
- 运行状态监控；可选“防止重复启动同一版本”，运行中把“启动游戏”切换为红色“关闭游戏”。

### BepInEx 与模组

- 扫描 `BepInEx/plugins`，递归识别嵌套 DLL，按目录归包。
- 启用/禁用整个包，支持混合状态提示。
- 包内 `.modifications-known/manifest.json` 记录来源、版本、文件哈希。
- 按清单卸载只删除未修改的托管文件，保留用户新增/修改的文件。
- 未托管的旧包可“接管”，生成基线清单。
- **卸载 BepInEx**：两步危险确认 + 5 秒最终倒计时，同时删除该实例全部模组、插件与配置。
- 安装/卸载写入按实例串行化，避免并发冲突。

### Nexus 与更新

- Nexus v3 搜索、详情、文件/版本、下载与安装。
- 免费账号 403 时给出可读提示，并提供浏览器/NXM 回退。
- **检查更新**：对已关联 Nexus 的包取“最新文件 + 最高版本”，显示“可更新 vX”徽标。
- **单项更新 / 一键更新**：下载新版本、可选备份旧包、失败恢复旧目录。
- 更新来源与安装结果共享缓存，避免“检查说有更新、更新却说已是最新”。
- 更新完成后自动清除徽标，无需再手动检查。

### 外观与体验

- 苔原（默认）/ 日光 / 夜航三套主题，全部通过 `DynamicResource` 切换。
- 导入 JSON 自定义主题。
- 自绘标题栏、可滚动标题标签、拖动排序与拖放安装。
- 状态栏 Toast、最近活动、首页清单引导。
- 发现页按最近更新日期和作者描述显示“Demo 提示”“可能 Demo”或“作者提及 Demo”。列表和详情使用相同的悬停说明。

## 界面

### 概览

<p align="center">
  <img src="docs/images/home.jpg" alt="概览：实例状态、清单、最近活动" width="100%">
</p>

当前实例、BepInEx 状态、模组数量、存档隔离、启动按钮和最近活动集中在一页。

### 模组发现

<p align="center">
  <img src="docs/images/discover.jpg" alt="模组发现：搜索、详情、版本和发布日期" width="100%">
</p>

左侧结果列表，右侧详情；显示最近更新日期、文件版本与 Demo 提示。

### 已安装模组

<p align="center">
  <img src="docs/images/installed.jpg" alt="已安装模组：托管状态、依赖、启用开关与更新" width="100%">
</p>

按包展示托管状态、DLL 数量、依赖摘要、启用开关和更多操作；顶部支持检查更新与一键更新。

### 启动器外观

<p align="center">
  <img src="docs/images/themes.jpg" alt="启动器外观：苔原、日光、夜航" width="100%">
</p>

主题只改启动器颜色变量，不会修改游戏、BepInEx 或第三方模组文件。

### 设置

<p align="center">
  <img src="docs/images/settings.jpg" alt="设置：实例、Nexus API Key、游戏域" width="100%">
</p>

设置页提供实例管理、Nexus API Key、游戏域、日志和数据目录、NXM 注册及启动器更新。**在界面中隐藏用户名**和**在控制台中隐藏用户名**可分别启用，保存后下次启动沿用。界面会将已识别的本机用户目录名与账号字段显示为 `***`，发现页作者署名照常显示。打开目录、选择文件和安装均使用真实路径；磁盘诊断日志可能含真实用户名。

在宽窗口中，可通过左侧目录跳转到对应分区。**Nexus Mods → 游戏域 → 恢复默认** 将当前输入改为 `scavprototype`，点击“保存设置”后生效，也可以撤销。

### 存档管理

切换顶栏实例时，存档页将对应卡片置顶并标记“当前存档”。“游戏存档链接”表示游戏当前实际指向的实例，启动时才会切换。卡片只列识别的存档及其层级、角色、用时等详情；设置、日志、槽位索引和联机规则不单独占行。手动刷新有进度、轻提示和控制台记录。

每个实例都有默认组。在下拉框里选组可以预览它的存档，点击 **切换到此组** 后，该组才显示“使用中”。新建组也先进入预览。“打开目录”和“备份当前组与配置…”始终指向正在使用的组及该实例的公共文件。正式版与试玩版各自隔离；切组前请退出游戏。文件归属与恢复见[版本与存档模型](docs/VERSION_MODEL.md)。

有证据的地层用横幅显示，点击 **紧凑列表** 可换成侧图。一个 Together 会话只展示一张地层卡，玩家文件可以展开。**设置 → 存档卡片** 中可选择角色加载图、实机截图或地层图标，以及层名字体。本地预览随包提供三类配图；默认按存档角色选加载图，无法确定角色时使用该层的 Experiment 加载图。配图选择不会更改存档中的角色信息。第三方素材的来源见[素材说明](src/ModificationsKnown.App/Assets/SaveLayers/ATTRIBUTION.txt)。

## 快速开始

### 使用发布版

1. 从 [GitHub Releases](https://github.com/HOPE-LGNF/modifications-known/releases/tag/v0.7.0-beta) 下载 `win-x64` 单文件 exe；GitHub 无法访问时可用 [蓝奏云镜像](https://unauthhope.lanzout.com/iYnH04g2143g)（密码 `f1ka`）。
2. 启动 MK，在“设置 → 游戏与版本”添加游戏实例。
3. 在实例的 `⋯` 菜单安装 BepInEx。
4. 在“设置 → Nexus Mods”填入 API Key，按需注册 NXM。
5. 到“模组发现”浏览、下载、安装；到“已安装模组”启停或更新。

直接下载：

```text
https://github.com/HOPE-LGNF/modifications-known/releases/download/v0.7.0-beta/ModificationsKnown-v0.7.0-beta-win-x64.exe
```

SHA-256：

```text
aeba515098bd8f1318362efd9a664d85ba9093227351819b7c6adb90cb3d54f0
```

需要控制台日志时：

```powershell
.\ModificationsKnown-v0.7.0-beta-win-x64.exe --console
```

### 从源码运行

要求：Windows 10/11、.NET 8 SDK、已安装游戏与 BepInEx 5。

```bash
dotnet restore
dotnet build
dotnet run --project src/ModificationsKnown.App -- --console
```

测试：

```bash
dotnet test
```

发布单文件：

```bash
dotnet publish src/ModificationsKnown.App -c Release \
  -r win-x64 --self-contained true \
  -p:PublishSingleFile=true
```

## 模组安装与更新

### 安装

- 压缩包先在临时目录解压，校验路径后按包提交。
- 已存在的包不会静默覆盖；目标是“更新”时走单独的版本检查与备份流程。
- 支持从 Nexus 直接下载，也支持“浏览器下载 + 安装已下载文件”和 NXM。

### 更新

- 已安装页“检查更新”只检查已关联 Nexus 的包，手动触发。
- 版本比较以 **Nexus 最新文件版本** 为准，而不是模组页展示版本。
- 单项更新与一键更新都会：
  1. 先确认版本确实更高；
  2. 将旧包移到同盘暂存目录（支持跨卷备份）；
  3. 可选复制一份备份到 `%APPDATA%\ModificationsKnown\backups`；
  4. 安装失败时恢复旧目录。
- 单项更新时，如果直链请求返回 403，或请求成功但没有可用链接，MK 会打开 Nexus 文件页，并尽量用 `file_id` 定位文件。使用 NXM 时点击 **Slow Download**，允许浏览器打开 MK；选择“暂不”时，在普通文件页手动下载压缩包，再拖回 MK 更新。

备份目录不会自动清理；确认新版本稳定后可手动删除旧备份。

## Nexus 与 NXM

- API Key 只保存在本机 `%APPDATA%\ModificationsKnown\settings.json`，不会写入日志。
- 浏览公开数据可匿名；文件列表和下载链接通常需要 API Key。
- 免费账号可能无法通过 API 获得直链，这不是 MK 能绕过的限制。
- 注册 NXM 后，浏览器文件页的“Mod manager download”会通过 `nxm://` 回到 MK。
- 未注册 NXM 且非 Premium 时，下载/更新前会提示注册，并附带“NXM 是什么？”说明。
- 单实例运行：MK 已启动时，新的 NXM 会转发到当前窗口，并保持当前页面不跳转。

API 文档：<https://api-docs.nexusmods.com/>

## 存档隔离

每个实例有独立的存档 profile。启动前 MK 会把游戏的本地存档目录指向当前实例 profile，避免正式版与试玩版共用 `save.sv`。

- 存档 profile 固定在默认数据目录，不跟随自定义数据目录移动。
- 删除实例时可选择复制、移动或保留存档。
- 如果从 MK 之外启动游戏，游戏会写入“最后一次由 MK 选中的版本”的存档。
- 更新/卸载 BepInEx 不会删除游戏存档，除非你显式删除实例并选择删除存档。

## 主题

内置：

| 主题 | 风格 |
| --- | --- |
| **苔原**（默认） | 深绿与暖灰，安静、耐看 |
| **日光** | 浅色白卡与柔和绿，适合白天 |
| **夜航** | 冷蓝与灰白，高信息密度 |

导入自定义主题：设置 → 启动器外观 → 导入主题 JSON。模板见 [docs/themes/aurora.json](docs/themes/aurora.json)。

主题只改变启动器自身的颜色资源，不修改游戏、BepInEx 或模组文件。

## 启动器更新

在「设置 → 启动器更新」中点击「检查更新」。MK 优先读取官方最新稳定版附带的 `latest.json`，成功时无需 GitHub REST API 配额。旧版缺少清单或网络暂时不可用时，MK 尝试 GitHub Releases API。两种来源的缓存和重试时间相互独立。

安装前请先保存工作。MK 使用构建时内置的公钥验证同一标签下的 `latest.json.sig`，下载后再核对文件的 SHA-256 和字节数。未配置公钥、签名缺失或无效、文件校验失败时均停止自动安装。GitHub API 兼容模式只显示版本和官方发布页，即使接口返回文件哈希也不提供自动安装。

维护者请参考[清单签名与密钥保管说明](docs/release-manifest.md)。首次启用需要在可信构建中内置公钥，之后每次发版上传最终 exe、`latest.json` 和 `latest.json.sig`。

当前未实现：Authenticode 签名校验、差分更新、失败自动回滚。详见 [docs/AUTO_UPDATE.md](docs/AUTO_UPDATE.md)。

## 构建

```text
src/
  ModificationsKnown.Core/           领域模型、接口、路径安全
  ModificationsKnown.Infrastructure/ Nexus、Steam、BepInEx、安装器、存储
  ModificationsKnown.App/            Avalonia UI、ViewModel、主题
tests/
  ModificationsKnown.Tests/          路径安全、安装器、扫描器、API 模型测试
docs/
  ARCHITECTURE.md                    分层与关键决策
  NEXUS_API.md                       API 契约与限制
  AUTO_UPDATE.md                     自动更新设计与实现
  ROADMAP.md                         下一阶段计划
  images/                            README 截图
```

## 安全边界

- 安装、删除、更新目标都做规范化路径校验；压缩包拒绝 `..` 与绝对路径。
- 不静默覆盖已有包；更新需要版本确认，旧包可回滚。
- 已安装模组的菜单中，“打开目录”定位到该包。“解除托管”会按清单移除未被修改的托管文件，保留用户新增或修改的文件。“删除模组”会在确认后删除整个包目录，包括其中的用户文件。散放在 `plugins` 根目录的 DLL 会打开 `plugins`，该行的“删除模组”不可用。
- API Key 是本地明文配置，不加密；不要分享 `settings.json`。
- 启动器更新只接受带 SHA-256 digest 的 GitHub 资产；仍建议从官方 Release 下载。

## 已知限制

- Windows 优先；跨平台结构保留，但未做完整验证。
- 依赖解析、冲突图、崩溃归因和游戏内皮肤仍未实现。
- 模组更新是“重新下载并替换”，没有一键更新全部的历史回滚队列。
- 免费账号的 NXM 仍依赖浏览器与 NXM 注册；不是无交互下载。
- 发现页的 Demo 提示基于更新日期和作者文本关键词，属于**提示**，不是兼容性保证。
- 启动器自更新没有代码签名校验、差分更新和自动回滚。
- Nexus API v3 仍被标记为实验性，DTO/端点集中在 `Infrastructure/Nexus/NexusModsClient.cs`。

## 文档

- [架构与关键决策](docs/ARCHITECTURE.md)
- [Nexus API 契约](docs/NEXUS_API.md)
- [自动更新设计](docs/AUTO_UPDATE.md)
- [路线图](docs/ROADMAP.md)
- [搁置事项](docs/DEFERRED.md)

## 许可证

Apache License 2.0。见 [LICENSE](LICENSE) 与 [NOTICE](NOTICE)。

第三方依赖保留各自许可证：Avalonia、CommunityToolkit.Mvvm、SharpCompress。
