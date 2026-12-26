# 妙妙工具全项目复核与发布候选验证

2026-12-26。工作分支为 `ffmpeg`，开始前执行 `git pull --ff-only origin ffmpeg`，本地与远端均为 `01ea3854b907d2df96dd41a642672a37f2f52809`。本文审查该版本及本轮未提交工作树。当前结论为可在 Windows 上进行候选版验收。商店签名与真实授权、现场设备和 Linux 原生环境仍需单独验证。

本轮覆盖 13 个桌面工具、设置、启动与退出、命令行、共享服务、两种桌面授权配置和发行脚本。按场景核对正常、失败、取消、重试和并发行为，保留可工作的功能和旧文件格式。架构决策见 [ADR 0026](adr/0026-desktop-workspace-and-file-safety.md)。

## 主要既有问题

按影响排序。表中位置均相对 `FancyTool/`，复现涉及的文件全部来自测试目录。日志中的失败项可能共享根因，不能相加计算缺陷总数。

| 风险 | 位置与触发方式 | 用户影响和本次处理 | 原始证据或专项报告 |
|---|---|---|---|
| 严重 | `FancyTool.Core/Services/FileEncryptionService.cs`、`ImageConversionService.cs`、`VideoTranscodeService*.cs`、`AudioConvertService.cs`。目标已存在时提供无效密钥、截断文件或运行中取消 | 原件可能被截断、删除或替换成空文件。现由 `AtomicOutputFile` 在同目录暂存，关闭文件并检查取消后才按覆盖意图提交。输入、输出同文件及路径别名在写入前检查 | [最早一轮桌面复现](../../.qa/fancy-review-2026-12-26/desktop-baseline.log)及 [ADR 0025](adr/0025-media-output-and-batch-lifecycle.md) |
| 严重 | `FancyTool.Core/Services/ModelStorage.cs`、`ModelDownloadService.cs`。迁移混放个人文件的模型目录，或下载失败、用户在迁移中改写文件 | 可能影响用户自己的同名文件。迁移按清单和 SHA-256 识别，核验副本及配置保存结果，删除原件前再检查。损坏模型修复会保留原件备份 | [状态与模型复现](../../.qa/fancy-review-2026-12-26/desktop-state-before.log)、[图片专项](image-qa-2026-12-26.md) |
| 高 | `Services/ViewStateService.cs`、`FileService.cs`、`ApplicationHostService.cs`。只访问部分工具后退出、状态损坏、超大输入或两个窗口先后保存 | 旧状态与密钥可能丢失，撤销保留后也可能被旧窗口写回。现在合并页面快照，保护读取失败的原件，优先丢弃过大正文。输入保存默认关闭，旧版已保存的输入沿用，关闭时立即清除磁盘输入。共享写锁和文件版本防止旧窗口回写 | [状态失败记录](../../.qa/fancy-review-2026-12-26/desktop-privacy-before.log)及 `state-*` 场景 |
| 高 | `ViewModels/FileEncryptionViewModel.cs`、`BatchFileViewModel.cs`。更改长度或格式，首次用自动生成的密钥加密，选输出目录时取消，再次处理部分失败的批次 | 参数改变不再静默替换密钥。加密前可导出或明确确认已备份，取消、保存失败、导出路径与队列冲突均保留原任务。已校验导入、已有备份和解密流程不重复询问。批量进度回到 UI 线程，继续操作只处理未完成项 | [原参数行为](../../.qa/fancy-review-2026-12-26/desktop-key-before.log)、[批量复测](../../.qa/fancy-review-2026-12-26/batch-final.log)及 `file-key-*`、`batch-*` |
| 高 | `FancyTool.Core/Services/FolderCompareService.cs`、`FolderCompareViewModel.cs`。两侧包含不同的文件、某侧读取失败、标题缺失或筛选后清空 | 无法读取的文件曾被判断为相同，进度也可能提前达到 100%。现按相对路径并集统计，读取失败单列，标题缺失按文件名处理，错误不会进入匹配项 | `folder-progress-union`、`folder-read-error-is-not-a-match`、`folder-title-*` |
| 高 | `FancyTool.Core/Services/ImageConversionService.cs`、`ViewModels/Img2Base64ViewModel.cs`、`ImageConvertViewModel.cs`。尝试 BMP、TIFF、DDS、JXL、HEIC、GIF，或导入带方向信息、透明边缘的大图 | 部分格式失败，缩略图可能被保存为原图，模型异常可能静默跳过放大。改用实际编解码器，校正方向、面积平均与透明通道，保存原始尺寸，超分失败保留请求供重试。动画输入只转换首帧，HEIC 输出仅 Windows | [图片专项](image-qa-2026-12-26.md)、[超分失败复现](../../.qa/fancy-review-2026-12-26/desktop-resume-before.log)及 `image-*` |
| 高 | `FancyTool.Core/Algorithms/Encryption/`、`ViewModels/TextToolViewModelBase.cs`。UTF-8 往返、CBC 缺 IV、无效 Base64、大文本编辑期间继续修改输入 | 修复 SM4 解码尾随空字符和参数检查，失败保留输入。大任务离开 UI 线程，旧结果不能覆盖新编辑。长结果保留完整复制能力，限制界面预览 | [文本专项](text-review-2026-12-26.md)、[算法复现](../../.qa/fancy-review-2026-12-26/desktop-text-before.log)和下文兼容性记录 |
| 高 | `FancyTool.Core/Services/*Session*.cs`、`TcpServerService.cs`、`UdpService.cs`、`ViewModels/Terminal*`。启动未完成时停止再启动，慢客户端、跨包字符、高吞吐记录或后台切页 | 修复迟到回调、重复启停、广播阻塞、目标验证、暂停滚动和会话日志积压。接收队列、行和总量均有限额 | [通信专项](communication-review-2026-12-26.md)和 [ADR 0027](adr/0027-communication-lifecycle-and-buffers.md) |
| 高 | 音视频转码、拼接、预览、裁剪、硬件编码及批量队列。切换 GIF 后恢复视频预设、带时间偏移的源、可变帧率与多声道输入 | 修复音轨丢失、时间轴和尾包错误，按编码器实际能力适配音频。取消时等待原生任务收尾，失败保留明细。峰值限帧按时间桶选择帧，短片平均值可能略高于目标，复制裁剪受关键帧限制 | [音视频决策、命令及验证记录](adr/0025-media-output-and-batch-lifecycle.md) |
| 高 | `FancyTool.Cli/Commands/`、`FancyTool.Core/Cli/`。参数冲突、文件别名、批量失败、较大 Base64 文件和已存在的技能文件 | 调整参数与错误退出码、输出保护、流式处理、技能安装与失败恢复。保留 18 组 56 条命令 | [CLI 专项](cli-review-2026-12-26.md) |
| 高 | `pack-win-installer.ps1`、`publish-win.ps1`、`publish-linux-deb.ps1`、`../FancyToolAva.Msix/`。已有暂存目录、上次的安装文件、过长 PATH 或指定独立构建目录 | 旧包可能误报成功，预存文件或 PATH 条目可能被删除。现在使用本次独立目录、验证入口和新包，保留预存项。隔离 MSIX 的发布路径，修复 Debian 版本和错误平台库 | [打包专项](packaging-review-2026-12-26.md) |
| 中 | `ViewModels/MainWindowViewModel.cs`、`Models/PageNavigationItem.cs`、`Views/HomeView.axaml`。首次启动、紧凑窗口、切换语言和后台通知 | 先加载首页与工具元数据，选中时才创建工具。首页支持分类、格式搜索及回车打开。侧栏直接列出工具，通知合并并限制排队数量，浅色、深色和跟随系统共用控件 | [常规窗口](../../.qa/fancy-review-2026-12-26/aot-smoke-ui.log)、[紧凑窗口](../../.qa/fancy-review-2026-12-26/aot-smoke-compact.log) |

## 本轮重构时发现并修正的回归

1. 直接给选择属性赋值，在折叠的嵌套菜单反复切换时曾触发 `SelectionModel` 索引越界。加载前选中子页也曾触发空引用。这些是程序化选择复现，未证明原版普通鼠标点击也会触发。改用平铺侧栏，保留首页分类。再模拟首次构造工具失败，发现仅恢复 ViewModel 仍会高亮失败项。现在延迟撤回对应的侧栏选择，保留原视图并允许重试，后续用户选择优先。见[索引异常](../../.qa/fancy-review-2026-12-26/desktop-ui-compact.log)、[三处状态对照](../../.qa/fancy-review-2026-12-26/desktop-retry-states.log)与[最终导航](../../.qa/fancy-review-2026-12-26/aot-smoke-early.log)。
2. 从通配符资源改为显式清单后，首次只保留了 SDK 默认图标，标题栏原资源路径丢失。补回同一图标的显式路径并通过 `AssetLoader` 实测。见[中间失败](../../.qa/fancy-review-2026-12-26/desktop-assets.log)。
3. 主窗口关闭会令安装提示返回与“暂不”相同的结果。中间版本退出成功却写入了完成标记。改为监听明确的关闭按钮点击，部分失败和宿主关窗可重试。连续三次首次关窗及 ZIP 解压后一次都保持未完成。见[实际磁盘字段](../../.qa/fancy-review-2026-12-26/first-launch-checks.json)。
4. 逐通道缩放的中间实现出现了预乘透明度越界和极窄图缩小时的采样偏差。修复后重跑像素、单像素边界、透明度与棋盘对照。[图片专项](image-qa-2026-12-26.md)包含参考计算和适用边界。

## 验证结果

本机 Windows 11 专业版 10.0.26300 x64，Core i5-13600KF，14 核 20 线程，RTX 5070 Ti，驱动 32.0.16.1714。SDK 11.0.101，运行时 11.0.1，Avalonia 12.1.1，FluentAvalonia 3.0.2。详见 [SDK](../../.qa/fancy-review-2026-12-26/sdk.log)、[硬件](../../.qa/text-review-2026-12-26/hardware.json)。以下不合并相互覆盖的套件。

| 场景 | 实际结果与边界 |
|---|---|
| 桌面服务、VM 和图像文件 | Release [托管](../../.qa/fancy-review-2026-12-26/desktop-review-final.log)与 [NativeAOT](../../.qa/fancy-review-2026-12-26/aot-smoke-test.log)各 79 项通过。包含文件内容、临时文件、续做方向、取消、重试、视图状态和跨实例清除 |
| 实窗 | 托管与 NativeAOT 各跑一次常规尺寸及一次紧凑尺寸，每次 56 项通过。常规为 1240×820 及 920×640，紧凑请求 900×600，本机实际客户区 900×630，缩放 150%。检查系统、浅色、深色，简体中文与英语，真实控件和命令。5000 行队列两种布局分别实现 11 和 10 个行控件。另跑[托管](../../.qa/fancy-review-2026-12-26/desktop-retry-rapid.log)与[原生](../../.qa/fancy-review-2026-12-26/aot-smoke-early.log)导航各 4 项，含加载前选择、52 次切页、失败重试与快速切页。截图见[本地目录](../../.qa/fancy-review-2026-12-26/ui-evidence/)。没有使用系统级鼠标或屏幕阅读器自动化 |
| 启动和退出 | 正式入口 NativeAOT EXE 五次启动，普通一次、首次提示时关闭三次、日志路径已被文件占用一次。ZIP 解压后再测上述三种条件各一次。八次均核对 PID、窗口响应、退出码、落盘状态、技能目录未写入及 CLI 版本。见 `native-candidate-*.log` 和 `portable-*.log`。交付后再从保留的发行目录验证校验值、解压并通过三种启动场景，见[交付复验](../../.qa/fancy-review-2026-12-26/portable-recheck.log) |
| 批处理与许可 | [批处理](../../.qa/fancy-review-2026-12-26/batch-final.log) 29 项。许可的[常规配置](../../.qa/fancy-review-2026-12-26/license-regular.json)和 [MSIX 编译配置](../../.qa/fancy-review-2026-12-26/license-msix.json)各 24 项，含真实重启与句柄释放。商店查询使用可控替身。自动审批拒绝了一个把解密中撤权和隐藏重启合并的测试进程，因为重入后可能反复创建隐藏进程。改为分开执行实际 `PrepareAsync`、64 MiB 解密与临时文件清理，以及独立的受控重启用例。未执行同一进程内的全链路撤权交易 |
| 图片 | [设置迁移](../../.qa/fancy-review-2026-12-26/settings.log)、[模型配置](../../.qa/fancy-review-2026-12-26/image-models.log)、[15,450,672 次像素比较](../../.qa/fancy-review-2026-12-26/image-pixels.log)，AVX2 和 SSE2 均可用。四个实际[模型](../../.qa/fancy-review-2026-12-26/image-model-hashes.json)在 Windows ML DirectML 使用 256×144 输入，[不透明 2 倍](../../.qa/fancy-review-2026-12-26/image-gpu-opaque-final.log)、[带透明度 4 倍](../../.qa/fancy-review-2026-12-26/image-gpu-alpha-final.log)均每模型冷启动一次、重复三次，检查硬件执行、重复结果、在途取消及重试。不能外推到其他 GPU |
| 通信与文本 | [网络 65 项、链路及终端 79 项、布局 40 项](communication-review-2026-12-26.md)。布局使用 Avalonia Headless 和 Skia。另在实窗检查各工具首页。文本控件三轮各 11 项见[文本专项](text-review-2026-12-26.md) |
| 媒体 | [视频矩阵](../../.qa/media-peak-2026-12-26/verified-all.log) 162 项，160 项通过，Intel QSV 与 AMD AMF 缺设备跳过。专项另测音频、HDR、超分、补帧、编辑、CUDA 和界面，详见 [ADR 0025](adr/0025-media-output-and-batch-lifecycle.md)。[FFmpeg 门控](../../.qa/fancy-review-2026-12-26/ffmpeg-gate.log)分别验证 Windows 及 Linux 的桌面和 CLI 工程。完整库通过，模拟只缺 swscale 均按预期触发 FT1001 |
| 发行 | Windows 自包含 GUI 和 CLI。免安装 ZIP 逐项重新解压并对照发布目录，[291 个文件哈希匹配](../../.qa/fancy-review-2026-12-26/portable-manifest.json)，解压后的 CLI [107 项通过](../../.qa/fancy-review-2026-12-26/portable-cli.log)。Inno Setup 6.7.4 编译通过，编译清单与 ZIP 文件名集合一致。另验证三种 MSIX 包和托管 .deb 内容。命令和结果见[打包专项](packaging-review-2026-12-26.md) |
| 资源 | [检查脚本](../_tools/DesktopSmokeTest/Test-Resources.ps1)覆盖 UTF-8、CRLF、重复键、双语结构、格式占位符、静态引用和已知动态引用。两种语言各 983 个键，核对引用 840 个，[无问题](../../.qa/fancy-review-2026-12-26/resources.log)。运行时另用实窗检查语言切换 |

## 兼容性与性能样本

- 用两个独立 `AssemblyLoadContext` 同时加载基线及当前 Release 目录。固定测试数据，比较 AES、DES、SM4 在受支持位数、CBC 或 ECB、PKCS7、三种输入表示、两种输出表示的 180 个文本样本。密文逐个相同，新版能还原全部旧样本。旧版能完整还原其中 144 个，其余 36 个 SM4 样本用旧版解密自身密文也带尾随空字符。另用 8 种长度、3 种密钥表示和 3 种密钥长度做 72 组文件双向兼容检查，内容一致。[对照源码](../../.qa/fancy-review-2026-12-26/compat/Program.cs)及[结果](../../.qa/fancy-review-2026-12-26/compatibility-final.log)仅验证格式互操作。
- 下表前两行均为同一台机器、Windows x64、Release、单线程，先测较小规模再测表中规模，表中各三次。耗时用 `Stopwatch`，托管分配用 `GC.GetAllocatedBytesForCurrentThread`。路径规划只创建一个已有文件，不写 5000 份目标文件。队列先创建 10 万个对象及前 20 个移除命令，只测加锁、可执行性检查和解锁，确认同一命令收到两次通知。两个样本均不计整个界面渲染、原生内存或实际编解码。
- 主程序文件大小分别取两次资源清单状态下各一个 Release 样本。变更前后使用同一开发目录，旧通配符包含三个本机未入库 ONNX 文件、示例媒体及设计素材。现有两项资源都指向同一图标，分别用于标题栏和 SDK 默认图标。未删除本机模型。数字只表示这台机器上单个文件的差异，不能外推到干净仓库、整个安装包或启动耗时。

| 样本 | 修复前 | 修复后 |
|---|---|---|
| `same_1.png` 已存在，规划 5000 个同名目标 | [1063.35–1124.58 ms，604,842,408 B](../../.qa/fancy-review-2026-12-26/perf-paths-before.log) | [245.59–291.24 ms，2,163,368–2,227,616 B](../../.qa/fancy-review-2026-12-26/perf-paths-after.log) |
| 批处理 10 万行切换锁定 | [8.148–13.152 ms，15,196,960 B](../../.qa/fancy-review-2026-12-26/perf-queue-before.log) | [1.036–1.685 ms，此循环计数器增量 0 B](../../.qa/fancy-review-2026-12-26/perf-queue-after.log) |
| CLI 编码、解码 32 MiB + 1 字节，Debug 进程峰值工作集，各三次 | [编码 150.6–150.8 MiB，解码 490.8–500.0 MiB](../../.qa/cli-review-2026-12-26/perf-before.json) | [编码 32.2–32.5 MiB，解码 32.7–34.0 MiB](../../.qa/cli-review-2026-12-26/perf-after.json)，每 10 ms 采样，见 [CLI 专项](cli-review-2026-12-26.md) |
| Avalonia 资源清单 | [19 项](../../.qa/fancy-review-2026-12-26/resource-items-before.json) | [2 项](../../.qa/fancy-review-2026-12-26/resource-items-candidate.json) |
| 托管 DLL，原生 EXE | [60,283,392 B，105,125,888 B](../../.qa/fancy-review-2026-12-26/resource-size-before.json) | [1,459,712 B，46,329,344 B](../../.qa/fancy-review-2026-12-26/resource-size-candidate.json) |

## 复现

从仓库根用 PowerShell 7 执行。安装支持 net11.0 的 SDK、Windows C++ 生成工具和项目约定的 FFmpeg shared 库。窗口测试要求交互式 Windows 桌面。这里使用独立目录，运行后按仓库约定保留证据并清理生成物。

```powershell
$q = Join-Path $PWD ('.qa/review-' + [Guid]::NewGuid().ToString('N'))
$art = Join-Path $q 'artifacts'
$env:FANCYTOOL_DATA_DIRECTORY = Join-Path $q 'data'
$env:FANCYTOOL_SKILL_HOME = Join-Path $q 'home'
$env:TEMP = $env:TMP = Join-Path $q 'temp'
$env:NUGET_SCRATCH = Join-Path $q 'nuget-tmp'
[IO.Directory]::CreateDirectory($env:TEMP) | Out-Null
pwsh -NoProfile -File FancyTool/_tools/DesktopSmokeTest/Test-Resources.ps1 -CheckChanges
foreach ($tool in 'DesktopSmokeTest','BatchSmokeTest','FfmpegSmokeTest') {
    dotnet build "FancyTool/_tools/$tool" -c Release --artifacts-path $art --disable-build-servers -m:1
    if ($LASTEXITCODE) { throw "$tool 构建失败" }
}
function Get-SmokeAssembly([string]$name) {
    (Get-ChildItem "$art/bin/$name" -File -Recurse -Filter "$name.dll" | Select-Object -First 1).FullName
}
$desktop = Get-SmokeAssembly DesktopSmokeTest
dotnet $desktop $q
dotnet $desktop $q --ui
dotnet $desktop $q --ui --compact
dotnet $desktop $q --early-navigation
dotnet $desktop $q --perf
dotnet $desktop $q --perf-queue
dotnet (Get-SmokeAssembly BatchSmokeTest) $q

$media = Get-SmokeAssembly FfmpegSmokeTest
dotnet $media "$q/settings" --settings-only
dotnet $media "$q/models" --image-models-only
dotnet $media "$q/pixels" --image-pixels-only

pwsh -File FancyTool/publish-win.ps1 -Configuration Release -ArtifactsPath "$q/native"
$p = "$q/native/publish/FancyToolAva/release_win-x64"
$argsDesktop = @{ PublishDirectory=$p; WorkDirectory=$q }
& ./FancyTool/_tools/DesktopSmokeTest/Test-NativeDesktop.ps1 @argsDesktop
1..3 | ForEach-Object { & ./FancyTool/_tools/DesktopSmokeTest/Test-NativeDesktop.ps1 @argsDesktop -FirstLaunch }
& ./FancyTool/_tools/DesktopSmokeTest/Test-NativeDesktop.ps1 @argsDesktop -UnavailableLogs
```

在 Windows ML 和模型可用的机器上复现图片推理。以下安装命令会将模型放到上方指定的独立目录。

```powershell
& "$p/cli/fancy-tool.exe" models install --image all --lang zh
$gpu = @('--image-gpu','--width','256','--height','144','--tile-index','0','--repeats','3','--cancel-in-flight')
dotnet $media "$q/gpu" @gpu --scale 2
dotnet $media "$q/gpu-alpha" @gpu --scale 4 --alpha
```

验证托管与原生 UI 使用相同用例。直接运行 `dotnet publish` 时需保证 VC 工具检测能调用 `where.exe`。本机超长 PATH 需要在当前验证进程中临时精简，应用的正式发布脚本会自行恢复 PATH。

```powershell
dotnet publish FancyTool/_tools/DesktopSmokeTest -c Release -r win-x64 -p:PublishAot=true --self-contained true --artifacts-path "$q/aot" -o "$q/aot/out" --disable-build-servers -m:1
& "$q/aot/out/DesktopSmokeTest.exe" $q
& "$q/aot/out/DesktopSmokeTest.exe" $q --ui
& "$q/aot/out/DesktopSmokeTest.exe" $q --ui --compact
& "$q/aot/out/DesktopSmokeTest.exe" $q --early-navigation
foreach ($mode in 'normal','msix') {
    $options = @()
    $testArgs = @("$q/results-$mode")
    if ($mode -eq 'msix') { $options += '-p:FancyToolMsixBuild=true'; $testArgs += '--expect-msix' }
    dotnet build FancyTool/_tools/LicenseSmokeTest -c Release --artifacts-path "$q/license-$mode" --disable-build-servers -m:1 @options
    & "$q/license-$mode/bin/LicenseSmokeTest/release_win-x64/LicenseSmokeTest.exe" @testArgs
}
```

兼容性复测需要本机留存的 [Compatibility.csproj](../../.qa/fancy-review-2026-12-26/compat/Compatibility.csproj) 和同目录探针。用 `git archive 01ea385` 导出独立副本并补充相同版本 FFmpeg 库，在副本和当前工作树分别构建 `FancyTool/FancyToolAva.csproj -c Release`，把两个 `FancyToolAva.dll` 所在目录和空白测试目录依次传给探针。原始命令和结果见[本地验证记录](../../.qa/fancy-review-2026-12-26/)与[命令摘录](../../.qa/fancy-review-2026-12-26/Test-UiCommands.txt)。另留存实跑过的[发行件复验](../../.qa/fancy-review-2026-12-26/Test-WindowsPortable.ps1)、[FFmpeg 门控](../../.qa/fancy-review-2026-12-26/Test-LibraryGate.ps1)和 [Debian 控制文件复验](../../.qa/fancy-review-2026-12-26/Test-DebianContact.ps1)脚本。日志、兼容性探针和选取的截图由 Git 忽略，仓库包含可反复运行的桌面、媒体、通信、CLI 与安装脚本测试源码。

## 发布边界和待验项

1. **外部分发前**。候选版保存在本机 `FancyTool/dist/2026-12-26-rc/`。两个包均未签名，仅作内部验收。MSIX 的商店身份和版本仍沿用原工程，不自动递增，不提交商店。未执行证书签名、真实商店购买、退款、试用到期或升级回滚。Linux 需由发行方配置真实的 `-Maintainer`。正式交付前还应复核实际所选依赖、模型的分发条件和相应源码供应。
2. **运行时和平台**。[原生发布日志](../../.qa/fancy-review-2026-12-26/native-candidate.log)含实验性 Satori GC 的 SATORI002、FluentAvalonia 与 DataGrid 的 IL2104、DataGrid 的 IL3053，以及 Avalonia.Win32 中两个 DirectComposition 回调的非 blittable 参数诊断。当前 Windows 实窗未触发相关异常，仍需在最低支持系统、不同图形驱动与远程桌面验证。MSIX 与 Inno 的系统下限均为 10.0.18362，开发与推荐环境仍为 19041 或更新。未实机安装或卸载 Inno、MSIX、Debian 包。未在 Linux 运行程序或构建 Linux NativeAOT。
3. **设备与交互**。未连接实物串口，未在 Intel QSV、AMD AMF、NPU、多网卡现场或其他显卡上验证。未做超长时间满载运行、系统睡眠及唤醒、完整读屏和高对比度验收。无对应硬件的测试只覆盖可执行分支。
4. **文件与状态**。保留旧版文件算法与格式，文件本身没有额外的认证标签。解密成功不构成来源或完整性证明。密钥备份是明文 JSON。关闭输入保存只处理应用管理的当前状态，无法清除既有备份、已导出的文件或外部剪贴板。两个状态文件分别原子写入，强制终止、断电或超过撤权等待期限仍可能留下暂存文件。旧窗口发生版本冲突时以磁盘的新状态为准。
