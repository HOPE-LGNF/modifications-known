# Windows x64 稳定版更新清单

正式版必须把 **最终的 exe、`latest.json` 和 `latest.json.sig`** 一起发布。以下 `v0.7.1` 仅为示例。测试版和日常开发构建无需接触正式私钥，旧版 GitHub API 只提供版本提示和手动发布页。

## 首次启用

1. 在可信的 Windows 电脑上，用 Bitwarden 生成并保存独立的随机口令，建议至少 24 个字符。签名工具只接受本机交互输入，不从命令行、环境变量或文件读取口令。不要在录屏、远程协助或不可信终端中输入。使用剪贴板时注意关闭历史和云同步并及时清除。
2. 双击维护者签名工具，核对路径，输入 `CREATE`，再盲输两次口令。已有密钥时向导不会覆盖。默认只在 `%LOCALAPPDATA%\MK-Release-Keys\private` 保存加密 PKCS#8 私钥，公钥单独保存在同级 `public`。口令需要 16 至 256 个字符，包含至少 10 种不同的非空白字符。私钥使用 PBKDF2-HMAC-SHA256（600000 次）与 AES-256-CBC 加密。另做一份离线加密私钥备份，和解密口令分开保存。
3. 在仓库根目录使用下列 PowerShell 命令。对照工具屏幕显示的密钥编号，首次只选择这一把公钥。将公钥纳入源码审核，禁止提交整个密钥目录。MK 不会从网络或本地可写配置自动接受新公钥。

```powershell
$root = Join-Path $env:LOCALAPPDATA 'MK-Release-Keys'
$id = Read-Host '输入刚核对的公钥编号（64 位十六进制，可公开）'
if ($id -cnotmatch '^[0-9a-f]{64}$') { throw '公钥编号格式错误' }
$public = Join-Path $root "public\$id.public.pem"
$private = Join-Path $root "private\$id.private.encrypted.pem"
$keys = 'src/ModificationsKnown.App/UpdateKeys'
[IO.File]::Copy($public, (Join-Path (Resolve-Path $keys).Path "$id.public.pem"), $false)
```

也可以自行编译工具并运行 `dotnet run --project scripts/ReleaseManifest -c Release -- init <私钥目录> <公钥目录>`。该命令用于初次设置或计划轮换，请使用受保护的独立目录。签名前只运行自己已经核对过的工具，不能向未经审核的构建脚本提供口令。

第一次包含公钥的 MK 需要通过可信渠道分发并核对文件。后续版本只有在该公钥和签名验证通过后才能自动安装。此前未实现签名验证的旧版无法追溯获得此保护。

## CI 检查与分发范围

[构建工作流](../.github/workflows/build.yml) 仍由主分支推送和拉取请求触发。它在原有测试和 `dotnet publish` 之后读取应用项目的 `Version`，跳过预发布版本，在运行器的 `artifacts/win-x64` 生成并验证本地清单。项目中的数字版本仅用于检查，不能据此认定已正式发布。CI 只用临时测试密钥验证签名功能，不接触正式密钥，也不为正式发行版签名。工作流不创建标签或 Release，也不上传 Actions 工件。运行结束后没有可下载的二进制包。

第三方配图有单独的[素材说明](../src/ModificationsKnown.App/Assets/SaveLayers/ATTRIBUTION.txt)。公开分发前，维护者应核实游戏美术与截图授权、图标署名和字体许可，或从正式构建中移除未获授权的内容。维护者从审核通过的同一提交在本机生成交付目录，CI 日志中的哈希不能代替对最终附件的核对。

## 本机生成

在仓库根目录使用 .NET 8 SDK。以下 PowerShell 示例从已确认的发布提交构建，版本必须与计划使用的标签及应用版本一致。每次使用新的交付目录，避免混入旧附件。

```powershell
$version = dotnet msbuild src/ModificationsKnown.App/ModificationsKnown.App.csproj -nologo -getProperty:Version -p:Configuration=Release
if ($LASTEXITCODE -ne 0) { throw '读取版本失败' }
$tag = "v$version"
$package = "artifacts/release-$tag"
$exe = "$package/ModificationsKnown-$tag-win-x64.exe"

dotnet publish src/ModificationsKnown.App/ModificationsKnown.App.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:RequireUpdateKey=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -o artifacts/win-x64
if ($LASTEXITCODE -ne 0) { throw '构建失败' }
New-Item -ItemType Directory -Path $package -ErrorAction Stop | Out-Null
Copy-Item -LiteralPath artifacts/win-x64/ModificationsKnown.exe -Destination $exe -ErrorAction Stop
```

如需 Windows Authenticode，先对 exe 完成代码签名与时间戳，再计算清单。ECDSA 签的是清单本身，必须在生成清单后进行。已备妥 exe 时可直接执行下面的生成命令，把三个参数依次替换为实际文件路径、稳定版标签、目标目录。

```powershell
dotnet run --project scripts/ReleaseManifest -c Release -- $exe $tag $package
if ($LASTEXITCODE -ne 0) { throw '生成失败，请勿上传' }
dotnet run --project scripts/ReleaseManifest -c Release -- --verify $exe $tag $package
if ($LASTEXITCODE -ne 0) { throw '核验失败，请勿上传' }
```

- 生成工具在 Windows 和 Linux 上使用相同的 .NET 命令。输入和输出路径可以是绝对路径或相对路径，不接受 `..` 路径段。只写目标目录中的 `latest.json`，不复制或执行 exe，不覆盖已有清单。文件变化后，在新目录中重新生成并复核。
- 标签必须是小写 `v` 加三段十进制数，每段为 0 至 65535，除单个 `0` 外不带前导零。接受 `ModificationsKnown.exe` 或 `ModificationsKnown-<tag>-win-x64.exe`。生成器核对 Windows x64、.NET 8 单文件包中未压缩的 `ModificationsKnown.dll`、程序集版本和产品版本。请沿用上面的打包参数。版本元数据相同的内部预览包仍需维护者根据构建来源区分。
- `--verify` 根据最终 exe 在内存中重新计算清单，逐字节比对磁盘文件，不写入任何内容。请保留生成的 UTF-8 无 BOM、LF 换行，避免编辑器改变内容。
- CI 还会通过 PowerShell 7.2 以上版本运行 `./scripts/Test-ReleaseManifest.ps1 -ExePath $exe -Tag $tag`，检查两种命名、哈希、字节数与错误输入。

## 正式签名与复核

确认引用的是可信的最终 exe，签名电脑可离线。首次设置中定义的 `$private` 和 `$public` 只保存路径，`$id` 是公开指纹。以后发版在新终端中重新设置这三个变量即可，无需重复复制公钥。推荐事先构建并审核工具。下面的两个命令都调用同一份已编译的 .NET 8 工具。

```powershell
$tool = 'scripts/ReleaseManifest/bin/Release/net8.0/ReleaseManifest.dll'
dotnet $tool sign $exe $tag $package $private $public
if ($LASTEXITCODE -ne 0) { throw '签名失败，请勿发布' }
dotnet $tool verify-signed $exe $tag $package $public
if ($LASTEXITCODE -ne 0) { throw '验签失败，请勿发布' }
```

核对屏幕上的版本、文件哈希和密钥编号，再输入 `SIGN` 与私钥口令。请勿将口令放在参数中。签名工具在操作前后重新计算清单并校验签名，拒绝覆盖既有签名。`verify-signed` 不需要私钥，可在第二台可信设备上用预先保存的公钥复核。`--verify` 只校验 EXE 和清单的对应关系，不能替代验签。

MK 验证 `latest.json` 原始字节的 ECDSA P-256/SHA-256 分离签名。签名附件为 UTF-8 JSON，恰含 `schemaVersion`（1）、`algorithm`（ES256）、`keyId`（SPKI DER 的 SHA-256 小写十六进制）与 `signature`（64 字节 IEEE P1363 格式的 r 和 s 拼接后做 Base64）。签名请求固定在清单的版本标签下。请勿格式化或修改签名后的清单，包括空格、换行和 BOM。

## 授权后人工上传

1. 确认官方仓库 `HOPE-LGNF/modifications-known` 的目标标签对应已审核提交。在 GitHub Releases 中准备该标签的草稿。
2. 只把交付目录中核对过的 exe、`latest.json` 和 `latest.json.sig` 作为附件上传到同一草稿，保持名称和大小写不变。复核 JSON 的 `schemaVersion` 为 `1`、`channel` 为 `stable`、`version` 等于去掉 `v` 的标签，`assets.win-x64.url` 指向 `https://github.com/HOPE-LGNF/modifications-known/releases/download/<tag>/<exe 文件名>`。核对附件的 SHA-256 与清单的 64 位十六进制 `sha256` 和字节数 `size`。
3. 经发布授权后，将该草稿作为稳定版正式发布并设为 Latest，勿标为预发布。检查 `https://github.com/HOPE-LGNF/modifications-known/releases/latest/download/latest.json` 实际返回相同清单，并对下载的 exe 再核对一次哈希及字节数。确认同一标签下的 `latest.json.sig` 可下载。用之前信任的公钥再次运行 `verify-signed`。禁止上传私钥或口令。

## 恢复和轮换

- **公钥丢失**。使用 `dotnet run --project scripts/ReleaseManifest -c Release -- public <加密私钥路径> <新的公钥目录>`，解密后导出公钥。检查公钥指纹和原来一致。仅有公钥无法恢复私钥。
- **计划轮换**。单独创建密钥 B，先发布内置 A、B 两把公钥且仍由 A 签名的过渡版本。确认用户有机会升级到过渡版后再切换为 B 签名。后续可移除 A。跳过过渡版本的用户需手动取得可信新版。
- **私钥或口令丢失**。先尝试恢复离线备份。若完全丢失且没有已受信任的备用密钥，只能通过独立可信渠道重新分发内置新公钥的版本。
- **怀疑私钥泄露**。停止该密钥的发版，通过可信渠道告知用户，并分发只信任安全新密钥的构建。已发布客户端仍信任旧公钥，不能远程撤销。不能依赖已泄露的密钥证明替换包安全。
