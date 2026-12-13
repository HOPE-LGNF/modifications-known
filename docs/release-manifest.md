# Windows x64 稳定版更新清单

维护者交付两个附件，即最终的单文件 exe 和固定名 `latest.json`。例如标签为 `v0.7.1` 时，版本化文件名为 `ModificationsKnown-v0.7.1-win-x64.exe`。此示例不表示该版本已经发布。`v0.7.0-beta` 等预发布沿用旧版 GitHub Releases API 流程，不补传稳定清单，也不要把预览包改名后用于稳定发布。

## CI 检查与分发范围

[构建工作流](../.github/workflows/build.yml) 仍由主分支推送和拉取请求触发。它在原有测试和 `dotnet publish` 之后读取应用项目的 `Version`，跳过预发布版本，在运行器的 `artifacts/win-x64` 生成并验证本地清单。项目中的数字版本仅用于检查，不能据此认定已正式发布。工作流不创建标签或 Release，也不上传 Actions 工件。运行结束后没有可下载的二进制包。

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
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -o artifacts/win-x64
if ($LASTEXITCODE -ne 0) { throw '构建失败' }
New-Item -ItemType Directory -Path $package -ErrorAction Stop | Out-Null
Copy-Item -LiteralPath artifacts/win-x64/ModificationsKnown.exe -Destination $exe -ErrorAction Stop
```

如需签名，先完成签名。已备妥 exe 时可直接执行下面的生成命令，把三个参数依次替换为实际文件路径、稳定版标签、目标目录。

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

## 授权后人工上传

1. 确认官方仓库 `HOPE-LGNF/modifications-known` 的目标标签对应已审核提交。在 GitHub Releases 中准备该标签的草稿。
2. 只把交付目录中核对过的 exe 和 `latest.json` 作为附件上传到同一草稿，保持名称和大小写不变。复核 JSON 的 `schemaVersion` 为 `1`、`channel` 为 `stable`、`version` 等于去掉 `v` 的标签，`assets.win-x64.url` 指向 `https://github.com/HOPE-LGNF/modifications-known/releases/download/<tag>/<exe 文件名>`。核对附件的 SHA-256 与清单的 64 位十六进制 `sha256` 和字节数 `size`。
3. 经发布授权后，将该草稿作为稳定版正式发布并设为 Latest，勿标为预发布。检查 `https://github.com/HOPE-LGNF/modifications-known/releases/latest/download/latest.json` 实际返回相同清单，并对下载的 exe 再核对一次哈希及字节数。SHA-256 可以检查文件一致性，不能证明发布者身份。
