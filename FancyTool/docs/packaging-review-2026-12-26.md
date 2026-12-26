# 发布脚本与安装包复核

2026-12-26，基线 `01ea385`。环境为 Windows x64 10.0.26300、PowerShell 7.7.0、.NET SDK 11.0.101 和 Visual Studio Community MSBuild 18.13.2.60702。本轮使用当前工作树，测试目录与开发包、发行目录隔离。

| 交付路径 | 验证结果 | 范围 |
| --- | --- | --- |
| MSIX | 实际生成未签名 MSIX、MSIXBundle、MSIXUpload。每份各有 545 个应用文件，其中 CLI 252 个，逐文件 SHA-256 均与同次发布目录一致 | 另核对 IDE 构建配方，并从解包目录运行 CLI。未安装、注册、签名、提交商店或激活许可 |
| Windows 发布与 Inno | 28 项脚本检查、24 项 Inno PATH 纯函数检查、ISCC 6.7.4 实编和 ZIP 解包验证通过 | 未在真实系统中安装、升级、卸载或修改 PATH |
| Linux `.deb` | Windows 跨系统托管打包成功，实包清单含 305 个条目。启动链接、语言资源、Skia、ONNX 和六个 FFmpeg shared 库齐全 | 不包含独立 CLI，未运行 Linux NativeAOT、安装、升级或卸载 |
| 独立 CLI | Windows 和 Linux 自包含发布成功，Windows 调试版与发布版各通过 107 项 | [CLI 交付、命令复现及内存采样](cli-review-2026-12-26.md) |

## 版本与兼容性

- 基线已有的 `fancy-tool.1.1.0.0.linux-x64.deb` 内部 `Version` 为 `1.0.0`，升级工具读到的版本与文件名不一致。[旧包元数据](../../.qa/cli-review-2026-12-26/deb-existing-metadata.txt)与[原工程属性](../../.qa/cli-review-2026-12-26/release-properties.json)可交叉核对。GUI 包版本现跟随 `VersionPrefix`，GUI、CLI 及新 Debian 控制文件均为 `1.1.0.0`。见[当前工程属性](../../.qa/cli-review-2026-12-26/release-properties-after.json)。
- MSIX 清单另有发布版本 `1.2.0.0`，本轮保留此版本与现有商店标识 `SennpaiStudio.---modbus`。实际包内 GUI 和 CLI 的产品版本均为 `1.1.0.0+01ea385…`。发布前需按商店版本计划核对包版本，不能从二进制版本推断包版本。
- [旧的开发布局](../../.qa/cli-review-2026-12-26/msix-existing-layout.json)与[旧包](../../.qa/cli-review-2026-12-26/msix-existing-bundle.json)来自本机已有产物。其中布局最低系统为 17763，低于应用声明的 18362。当前 `.wapproj` 和 `Package.appxmanifest` 采用 `10.0.18362.0`，`MaxVersionTested` 为 `10.0.26100.0`。三个新包均已检查最低版本。未在这两个系统版本上实机运行。

## 高风险问题与修复

### 已有文件和 PATH

`pack-win-installer.ps1` 原先递归删除 `<OutputDir>/stage/win-x64`。若用户已存放其他文件，脚本会直接删除。旧脚本还可能拿上次生成的同名安装包作为本次产物。现在每次独占创建随机子目录，分别放发布负载和编译结果。两项入口齐全、编译成功且生成非空安装包后才替换最终文件。清理前检查本轮目录、父目录与重解析点。Linux 包采用同样的目录约束。

`fancy-tool-win.iss` 原先对预先存在的 PATH 项也做卸载删除，并在处理第一项时使用错误的起点。现在按安装路径记录本次实际追加的条目，卸载只移除仍然精确匹配的那一项。预先存在的条目、手工改写的条目、原有结尾分号及无标记的历史安装一律保留。读写失败会记录日志并给出双语提示。写入前再次读取，降低并发编辑风险。读写不是注册表事务，仍有并发窗口，旧安装的无标记项可能需要用户自行核对。函数签名参照 [Inno Setup 脚本函数参考](https://jrsoftware.org/inno-setup/documentation/topic_scriptfunctions.htm)。

### 构建和打包目录泄漏

`publish-win.ps1` 原先省略 `-Output` 时，GUI 和 CLI 分别落入各自工程的 `bin`，复制 GUI 发布目录会漏掉 CLI。现在默认 Windows Release 发行根为 `FancyTool/bin/Release/net11.0-windows10.0.19041.0/win-x64/publish`，CLI 在其 `cli/fancy-tool.exe`。`-Output` 控制最终目录，`-ArtifactsPath` 隔离各工程的中间产物。未指定 `-Output` 且使用隔离根时，发行根为 `<ArtifactsPath>/publish/FancyToolAva/release_win-x64`。普通 Windows GUI 保持默认 NativeAOT，CLI 始终托管自包含。Windows 的 PATH 超过子命令可接受的长度时，脚本只在发布进程中临时使用工具目录，完成后恢复原始 PATH。脚本回归用超过 9000 字符的值验证了恢复结果。

MSIX 有三处独立的目录来源，均已按实际构建修正。

1. `Directory.Build.props` 原先无条件覆盖 SDK 的基础目录。显式指定 `ArtifactsPath` 时，GUI、CLI 和 Core 的 `bin` 与 `obj` 仍在源码树里。现在由 SDK 按工程隔离，未指定隔离参数时继续使用原有 `bin/msix` 和 `obj/msix`。见[修改前](../../.qa/cli-review-2026-12-26/msix-properties-before.json)和[修改后](../../.qa/cli-review-2026-12-26/msix-properties-after.json)的属性。
2. `PublishCliForMsix` 启动新的 `dotnet` 进程，原先不传隔离参数。实测还出现 [MSB3073 / 9009](../../.qa/cli-review-2026-12-26/msix%20managed.log)，当前 shell 可用的 `dotnet` 在子进程中找不到。现在优先使用 SDK 提供的 `DOTNET_HOST_PATH`，显式传递隔离目录，仍在 SDK 收集发布输出组前准备 CLI。
3. DesktopBridge 会重新评估入口工程，将普通 `bin` 路径写入 `ProjectReferenceWithPublishProps.AdditionalProperties`。单独改变打包工程的 `obj` 不能阻止这次发布写回源码树。[原始路径](../../.qa/cli-review-2026-12-26/wap-before.log)、[原引用属性](../../.qa/cli-review-2026-12-26/wap-references-before.json)与[首轮构建摘录](../../.qa/cli-review-2026-12-26/wap-initial-errors.log)记录了该现象。现通过 `GetFancyToolMsixMetadata` 查询同次入口工程的实际路径，显式隔离时修正 DesktopBridge 的引用、发布目录和输出路径。见[隔离路径](../../.qa/cli-review-2026-12-26/wap-after.log)与[隔离引用属性](../../.qa/cli-review-2026-12-26/wap-references-after.json)。

### Linux 发行内容

`publish-linux-deb.ps1` 原按时间戳取最后一个 `*.deb`，可能在构建没有生成包时报告旧包成功。现在使用同一组属性还原和构建，只接受本轮临时目录内唯一的非空包。Linux 本机默认使用 NativeAOT，Windows 等其他系统需要显式传入 `-Managed`。从 Windows 实测的中间版本仍混入 `onnxruntime.dll`、`onnxruntime_providers_shared.dll`，见[中间包清单](../../.qa/cli-review-2026-12-26/deb-run-payload.json)。Linux 的 ONNX 引用排除了复制 Windows 文件的 `build` 资产，[最终清单](../../.qa/cli-review-2026-12-26/debian-final-payload.json)已无这两项。

[ADR 0021](adr/0021-cli-project-core-extraction-and-skill-install.md)要求 MSIX 提供 CLI 执行别名，将 Linux 的 CLI 安装路径和链接保留为待定项。当前 `.deb` 仅安装桌面应用，`.desktop` 的 `Exec=/usr/local/bin/FancyToolAva` 经链接指向 `/usr/share/fancy-tool/FancyToolAva`。Linux CLI 保持独立自包含发布。若以后合包，还需确定 CLI 的安装路径、执行权限、包体积和升级卸载行为。

## 复现步骤

从仓库根目录执行，可先复制到独立工作树。本次 MSIX 使用干净源码副本并带入本机已有的六个 Windows FFmpeg 库，未复用现有 `bin`、`obj` 或 `AppPackages`。所有命令使用本地 NuGet 缓存，本次未执行联网依赖审计。

```powershell
$qa = Join-Path $PWD ('.qa/packaging-replay-' + [Guid]::NewGuid().ToString('N'))
$env:FANCYTOOL_DATA_DIRECTORY = Join-Path $qa 'data'
$env:FANCYTOOL_SKILL_HOME = Join-Path $qa 'home'
$env:NUGET_SCRATCH = Join-Path $qa 'nuget-scratch'
$env:NuGetAudit = 'false'
$env:TEMP = $env:TMP = Join-Path $qa 'build-temp'
[IO.Directory]::CreateDirectory($env:TEMP) | Out-Null

pwsh -NoProfile -File FancyTool/_tools/CliSmokeTest/Test-PublishScripts.ps1 -WorkDirectory "$qa/scripts"
dotnet publish FancyTool/FancyToolAva.csproj -c Release -r win-x64 --self-contained true `
    -p:FancyToolMsixBuild=true --artifacts-path "$qa/msix final" --disable-build-servers -p:NuGetAudit=false
```

[脚本测试](../../.qa/cli-review-2026-12-26/scripts-path.log)覆盖带空格路径、默认目录、`-SkipCli`、旧文件保留、编译器报错和未产包、Debian 旧包误报、失败清理等。模拟编译器只写标记文件。真实 MSIX [托管发布](../../.qa/cli-review-2026-12-26/msix%20final.log)与以下完整打包均保留 Satori GC 实验性警告 `SATORI002`。首轮 MakePri 从沙箱临时目录移动文件失败，报 `PRI210`。后续将 `TEMP` 与 `TMP` 指向同卷测试目录，并在获准的隔离副本内完成构建。

### Visual Studio 打包

使用带 DesktopBridge 的 VS MSBuild。下列命令关闭签名、临时商店证书和自动增加版本号。`dotnet msbuild` 用于 SDK 项目的属性检查，不能替代完整的 VS 打包工具链。

```powershell
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$msbuild = & $vswhere -latest -products * -find 'MSBuild\Current\Bin\amd64\MSBuild.exe' | Select-Object -First 1
$wap = 'FancyToolAva.Msix/FancyToolAva.Msix.wapproj'
$options = @('-restore', '-m:1', '-nologo', '-verbosity:minimal',
    '-p:Configuration=Release', '-p:Platform=x64', '-p:NuGetAudit=false',
    '-p:AppxPackageSigningEnabled=false', '-p:GenerateTemporaryStoreCertificate=false',
    '-p:AppxAutoIncrementPackageRevision=false', '-p:UseArtifactsOutput=true')
& $msbuild $wap @options "-p:ArtifactsPath=$qa/wap2" `
    -p:GenerateAppxPackageOnBuild=true -p:UapAppxPackageBuildMode=StoreAndSideload
if ($LASTEXITCODE) { throw 'MSIX 打包失败' }
& $msbuild $wap @options "-p:ArtifactsPath=$qa/wapide" `
    -p:BuildingInsideVisualStudio=true -p:GenerateAppxPackageOnBuild=false
if ($LASTEXITCODE) { throw '开发布局构建失败' }

$publish = "$qa/wap2/bin/FancyToolAva/release_win-x64/msixpublish"
$release = "$qa/wap2/bin/FancyToolAva.Msix/x64/Release"
$packages = @(Get-ChildItem "$qa/wap2/packages" -Recurse -File -Include '*.msixbundle','*.msixupload')
$single = Get-ChildItem $release -File -Filter '*.msix' | Select-Object -First 1
foreach ($pkg in $packages + $single) {
    & ./FancyToolAva.Msix/Test-Package.ps1 -PackagePath $pkg.FullName `
        -PublishDirectory $publish -WorkDirectory "$qa/msix-probe"
}
[IO.Compression.ZipFile]::ExtractToDirectory($single.FullName, "$qa/extracted")
& "$qa/extracted/cli/fancy-tool.exe" --version
& "$qa/extracted/cli/fancy-tool.exe" --help --lang en
& "$qa/extracted/cli/fancy-tool.exe" skill print --lang en
```

[打包记录](../../.qa/cli-review-2026-12-26/wap2.log)和[IDE 模式构建](../../.qa/cli-review-2026-12-26/wapide.log)分别用独立输出目录。[逐文件结果](../../.qa/cli-review-2026-12-26/msix-verified.json)检查 `FancyToolAva/` 与 `cli/` 的所有应用文件，排除发布目录里的 PDB，不计算商店符号包、图标及打包工具生成的元数据。仅含原始清单和错误 CLI 文件的[反例](../../.qa/cli-review-2026-12-26/msix-invalid.log)被拒绝。[开发布局及解包检查](../../.qa/cli-review-2026-12-26/msix-layout-check.json)记录 IDE 配方 583 条、源文件缺失 0 条，包含 252 个 CLI 文件。解包后的三个 CLI 命令均退出 0，干净源码副本未新增 `bin`、`obj`、`AppPackages` 目录。

### Linux GUI 的 Debian 包

```powershell
$dest = New-Item -ItemType Directory -Path "$qa/debian-final out"
$sentinel = Join-Path $dest.FullName 'unrelated.deb'
[IO.File]::WriteAllText($sentinel, 'keep')
[IO.File]::SetLastWriteTimeUtc($sentinel, [DateTime]::UtcNow.AddDays(1))
$relative = [IO.Path]::GetRelativePath($PWD.ProviderPath, $dest.FullName)
pwsh -NoProfile -File FancyTool/publish-linux-deb.ps1 -Managed `
    -ArtifactsPath "$qa/debian-final" -OutputDir $relative
if ($LASTEXITCODE -or [IO.File]::ReadAllText($sentinel) -ne 'keep') { throw '打包或旧文件保护失败' }
$audit = New-Item -ItemType Directory -Path "$qa/debian-final audit"
$deb = Join-Path $dest.FullName 'fancy-tool.1.1.0.0.linux-x64.deb'
tar.exe -xf $deb -C $audit.FullName control.tar.gz data.tar.xz
tar.exe -xOf "$audit/control.tar.gz" control
tar.exe -tf "$audit/data.tar.xz"
tar.exe -xOf "$audit/data.tar.xz" ./usr/share/applications/fancy-tool.desktop
tar.exe -tvf "$audit/data.tar.xz" ./usr/local/bin/FancyToolAva
```

[实际构建](../../.qa/cli-review-2026-12-26/debian-final.log)保留了日期更新的旧文件，完成后没有遗留本轮临时目录。[包摘要](../../.qa/cli-review-2026-12-26/debian-final-payload.json)记录 SHA-256、大小、版本、入口和依赖检查结果。

## 当日合并后复验

使用同一台机器和本地依赖缓存。首轮保存了[三种 MSIX 校验结果](../../.qa/rel-1226-c4e2/msix-verified.json)和[托管 Debian 包摘要](../../.qa/rel-1226-c4e2/deb-payload.json)。主窗口和资源项调整后，重新取[工作树文件副本](../../.qa/rel-1226-c4e2/final-files.csv)，再跑两种 GUI 打包。[两轮差异](../../.qa/rel-1226-c4e2/changes.csv)不涉及独立 CLI、Core 和发布脚本。IDE 开发布局沿用较早一轮结果。此次 GUI 包已包含导航与资源调整，未包含随后对 `CliSkillPromptService.cs` 的修改。首次弹窗关闭时仅在明确点击跳过按钮后才记录跳过，这项改动需另看 Windows NativeAOT 验证。

- [脚本回归](../../.qa/rel-1226-c4e2/scripts.log)共 24 项通过，包含 4 项 Inno 静态检查。
- [未签名打包](../../.qa/rel-1226-c4e2/wap.log)生成版本 `1.2.0.0` 的 MSIX、Bundle、Upload。[逐文件核对](../../.qa/rel-1226-c4e2/wap-verified.json)每种包均通过 545 个应用文件，含 CLI 252 个。另核对[两端入口版本及资源摘要](../../.qa/rel-1226-c4e2/wap-probe.json)。
- [Linux 托管打包](../../.qa/rel-1226-c4e2/deb2.log)生成 `1.1.0.0` 的 amd64 包。[清单](../../.qa/rel-1226-c4e2/deb2-files.txt)共 305 个条目，[摘要](../../.qa/rel-1226-c4e2/deb2-payload.json)确认 GUI 入口有执行权限，桌面入口与链接一致，旧文件保留且无残留暂存目录。另从包内读取 [x64 ELF 入口、六份 FFmpeg 库与两份语言文件](../../.qa/rel-1226-c4e2/deb2-probe.json)，库和语言文件与发布源码目录的 SHA-256 一致。
- 在两次还原所用的隔离目录下分别读取 [Windows](../../.qa/rel-1226-c4e2/wap-resources.json) 和 [Linux](../../.qa/rel-1226-c4e2/deb2-resources.json) 的 `AvaloniaResource`。每端只有 `Assets\storeIcon.ico` 一个不同路径，项目和 Avalonia 构建目标各声明一次。此结论仅覆盖该 MSBuild 项，不包含其他资源项或独立分发文件。

复验沿用上文命令，MSIX 和 Debian 的构建根分别换为 `$qa/wap`、`$qa/deb2`，并在子进程里设置 `DOTNET_HOST_PATH` 和精简的工具搜索路径。两端 GUI 均有实验性 GC 警告 `SATORI002`。以下命令在对应项目还原后运行，另保留[本地命令摘录](../../.qa/rel-1226-c4e2/commands.txt)。

```powershell
$common = @('-p:Configuration=Release', '-p:UseArtifactsOutput=true', '-p:SelfContained=true',
    '-p:PublishAot=false', '-getItem:AvaloniaResource',
    '-getProperty:ProjectAssetsFile,TargetFramework,RuntimeIdentifier,PublishAot')
dotnet msbuild FancyTool/FancyToolAva.csproj @common "-p:ArtifactsPath=$qa/wap" `
    -p:RuntimeIdentifier=win-x64 -p:Platform=x64 -p:FancyToolMsixBuild=true
dotnet msbuild FancyTool/FancyToolAva.csproj @common "-p:ArtifactsPath=$qa/deb2" `
    -p:RuntimeIdentifier=linux-x64 -p:FancyToolMsixBuild=false
```

## 最终候选包与 Inno 实编

截至 2026-12-26 最后一次窗口验证，Windows 独立版和 MSIX 均含新的文件密钥备份提示、导航恢复和首次安装选择修复。下列验证同时保留编译器来源、清单与校验结果。验证用工作树在 [final-files.csv](../../.qa/fancy-review-2026-12-26/final-files.csv) 中逐文件登记，随后仅对 Linux 维护人参数及相应脚本测试补做[增量记录](../../.qa/fancy-review-2026-12-26/debian-contact-source.json)。

- Windows 发行入口通过 [NativeAOT 发布](../../.qa/fancy-review-2026-12-26/native-candidate.log)。[ZIP 清单](../../.qa/fancy-review-2026-12-26/portable-manifest.json)中 291 个文件重新解压并逐文件对照 SHA-256，排除了 7 个 PDB 与 Linux 的桌面项。解压后复测普通启动、首次关窗和日志路径不可用，CLI 107 项通过。见[综合报告](fancy-review-2026-12-26.md)。
- [Inno Setup 官方下载页](https://jrsoftware.org/inno-setup/downloads)列出的签名发布者为 Pyrsys B.V.，本机核对 [6.7.4 发行页](https://github.com/jrsoftware/issrc/releases/tag/is-6_7_4)所列摘要和 Authenticode 签名，再按[官方脚本](https://github.com/jrsoftware/issrc/blob/is-6_7_4/setup.iss)的便携参数解压到本次验证目录。记录见[数字签名](../../.qa/fancy-review-2026-12-26/inno-provenance.json)、[发行摘要](../../.qa/fancy-review-2026-12-26/inno-release.json)和[便携解压](../../.qa/fancy-review-2026-12-26/inno-portable.log)。
- `pack-win-installer.ps1` 使用 [ISCC 6.7.4 实际编译](../../.qa/fancy-review-2026-12-26/inno-compiled.log)。[安装包](../../.qa/fancy-review-2026-12-26/inno-compiled.json)大小 196,873,853 B，[编译文件清单](../../.qa/fancy-review-2026-12-26/inno-files.txt)与 ZIP 的文件名集合一致。未执行产品安装器。安装器的 [MinVersion](https://jrsoftware.org/inno-setup/documentation/topic_setup_minversion.htm) 与 `SupportedOSPlatformVersion`、MSIX 最低系统版本一致。
- [脚本检查](../../.qa/fancy-review-2026-12-26/installer-scripts.log)现为 28 项。实际安装器和 [Test-CliPath.iss](../_tools/CliSmokeTest/Test-CliPath.iss) 均包含同一份 [CliPath.iss](../packaging/CliPath.iss)。[24 项执行记录](../../.qa/fancy-review-2026-12-26/inno-path-run.log)覆盖缺失、空值、前后分号、重复安装、大小写、引号、目录分隔符、用户手工修改和仅移除一项。测试只传入字符串，`InitializeSetup` 明确返回 False，Inno Setup 6.7.4 因此返回 1。判定同时要求完整的成功日志和预期终止记录。没有向真实环境变量写值。
- [最终 MSIX 核验](../../.qa/fancy-review-2026-12-26/msix-standalone-verified.json)中三种未签名包分别有 545 个文件通过，含 CLI 252 个。此处沿用上文 VS 命令，独立输出目录改为 `msix-standalone`。
- [Linux 实包](../../.qa/fancy-review-2026-12-26/debian-contact-payload.json)含 305 个条目，核对入口、软链接、桌面项、[ELF 头和文件摘要](../../.qa/fancy-review-2026-12-26/debian-contact-probe.json)。首次解包发现默认维护人使用示例地址。增加 `-Maintainer` 和 `FANCYTOOL_DEB_MAINTAINER`，支持一行名称和邮箱，拒绝换行与缺少姓名或地址。默认保留开发包示例并发出警告。用专门的测试值复验[控制文件](../../.qa/fancy-review-2026-12-26/debian-contact-control.txt)的维护人和项目主页。正式发布须改用实际维护人信息。

在上述 `$qa` 测试根下复现。将 `$iscc` 指向本机编译器，示例的维护人仅作测试。

```powershell
$iscc = (Get-Command ISCC.exe -CommandType Application).Source
$pathTest = New-Item -ItemType Directory -Path "$qa/path-test"
& $iscc "/O$($pathTest.FullName)" FancyTool/_tools/CliSmokeTest/Test-CliPath.iss
if ($LASTEXITCODE) { throw '编译失败' }
$log = Join-Path $pathTest.FullName 'path-test.log'
$probe = Start-Process -FilePath "$pathTest/TestCliPath.exe" -WindowStyle Hidden -PassThru -Wait `
    -ArgumentList @('/VERYSILENT','/NORESTART','/SP-','/SUPPRESSMSGBOXES',"/LOG=`"$log`"")
if ($probe.ExitCode -ne 1 -or !(Select-String -LiteralPath $log -Quiet 'TEST END count=24 failures=0') -or
    !(Select-String -LiteralPath $log -Quiet 'InitializeSetup returned False')) { throw 'PATH 检查失败' }
pwsh -File FancyTool/pack-win-installer.ps1 -Configuration Release -IsccPath $iscc `
    -OutputDir "$qa/inno" -ArtifactsPath "$qa/native-candidate"
pwsh -File FancyTool/publish-linux-deb.ps1 -Managed -OutputDir "$qa/deb" `
    -ArtifactsPath "$qa/debian-contact" -Maintainer 'FancyTool QA <packaging@example.invalid>'
```

## 发布前剩余检查

- 已完成 Inno 实际编译，仍需在隔离 Windows 环境验证首次安装、升级、卸载、预先存在的 PATH、非管理员安装、用户改写 PATH 及失败提示。
- 未签名、安装或向商店提交 MSIX，未验证已注册执行别名、系统激活、真实购买或试用状态。解包运行的命令均不依赖许可门禁。
- Linux 尚需真机验证 NativeAOT 构建、包管理器升级与卸载、桌面入口、执行权限和动态库加载。Windows 普通 NativeAOT 发布的验证范围由项目总审查另列。

加入路径别名保护后，另用干净副本将上述输出根从 `wap2` 改为 `wap-final`，在同卷临时目录重跑[未签名打包](../../.qa/cli-review-2026-12-26/wap-final.log)。[复核结果](../../.qa/cli-review-2026-12-26/msix-paths-verified.json)仍为三种包各 545 个应用文件通过，CLI 占 252 个。当日后续 MSIX 与 Debian 验证见上节「当日合并后复验」。

原始记录保存在本机[首轮测试目录](../../.qa/cli-review-2026-12-26/)和[合并后复验目录](../../.qa/rel-1226-c4e2/)。最终候选验证另见[综合记录](../../.qa/fancy-review-2026-12-26/)。仅保留单独的 Windows 候选安装包、免安装 ZIP、校验文件与许可文件，既有发行包未改动。
