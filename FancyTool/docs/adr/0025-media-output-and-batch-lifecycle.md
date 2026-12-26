# 0025 音视频文件提交、时间轴、设备识别与批处理生命周期

日期为 2026-12-26。已采用。补充 [ADR 0011](0011-gpu-resident-video-frames.md)、[ADR 0018](0018-concat-mode.md) 和 [ADR 0019](0019-video-stream-copy.md)。

## 背景与约束

基线 `01ea385` 的常规视频矩阵在本机未报告失败。加入原文件保护、错误传播、声道、时间轴用例后，最初的十项视频完整性检查全部失败。独立音频转换也能在提交前报告完成、覆盖受保护文件或用空输出替换已有文件。诊断记录见本地 [基线](../../../.qa/media-review-2026-12-26/baseline-full.log)、[视频复现](../../../.qa/media-review-2026-12-26/failing-video.log)、[音频复现](../../../.qa/media-review-2026-12-26/failing-audio.log) 和 [截断音频](../../../.qa/media-review-2026-12-26/damaged-audio.log)。

项目沿用进程内 FFmpeg、Windows ML、Avalonia 与现有的硬件回退策略。视频、音频、音频提取、拼接和 CLI 入口需共用底层输出契约。取消必须等到原生调用、管线工作线程和文件清理完成。窗口关闭后不能有后台工作继续访问已释放的服务。

## 决策

### 文件、编解码与进度

- 使用 `AtomicOutputFile` 在目标目录以随机文件名独占预留临时文件，保留容器扩展名。先检查输入输出异名，再执行封装、写尾、检查底层 I/O、关闭文件及适用的音频标签处理。确认有有效输出并检查取消令牌后才提交。`OverwriteOutput` 传递覆盖意图，GUI 的唯一文件名模式禁止覆盖。完成进度在提交成功后报告。
- 两通编码的统计数据和首通输出位于每次任务专用的临时目录。给 x265 明确设置 `x265-params` 的 `stats`，避免在当前目录共用 `x265_2pass.log` 和伴随文件。清理失败记录日志，异步管线只让封装线程写入输出。
- `FfmpegInput` 在打开、探测、读取和关闭期间持有中断回调及状态句柄，文件输入只允许 `file` 协议。`FfmpegFile` 区分正常结束、暂时无数据、解码失败和损坏标记，检查写包、写尾、缓冲错误与关闭结果。遇到无有效帧的区间或已知损坏，保留原目标。
- `FfmpegAudio` 按编码器实际能力匹配采样率、采样格式和声道布局，必要时重采样、下混。`AudioFrameFeeder` 共用于独立音频、视频音轨和拼接，按编码器要求组帧，复用可写缓冲并冲洗尾帧。拼接用首个带音轨的片段确定音频参数，后续片段使用各自的输入布局。无音轨片段保留时间间隔，所有片段均无音轨时不创建音轨。

### 时间轴与关键帧

- 音视频使用共同的容器时间原点。复制包同时平移 PTS 和 DTS，保留 B 帧的解码提前量和原有音视频偏移。仅复制音频时沿用视频裁剪区间，复制视频时从可复制的前一个关键帧开始，音频跟随该起点。原始帧的 I 帧类型不再强制传给输出编码器。
- MPEG-TS 的时间定位可能越过需要的关键帧。逐步扩大回看窗口，复制时取窗口内不晚于目标的最近关键帧。若需回到片头，按字节定位到起点，避免首帧 DTS 早于容器起点而丢帧。预览、转码和拼接共用解码定位。
- 复制按包和解码顺序裁剪，受关键帧、编码预卷、B 帧重排和音频包粒度限制。起点可能提前，终点也可能有偏差。需要帧级裁剪时应重新编码。
- 拼接服务按真实段切换通知进度，循环、两通编码和非零起始时间使用同一时间线。仅在成片提交后标记整组成功，取消后未提交的行恢复待处理，失败时保留对应明细。

### UI 与原生资源所有权

- FFmpeg 首次校验在后台共享执行。`MediaProbeQueue` 只同时启动有限数量的探测，服务稍后可用时继续处理。删除、清空和关闭窗口会阻止过期结果写回。切换页面时保留转换和有效的在途探测，暂停分发新的探测，返回后恢复。
- `MediaBatch` 在后台扫描、规划输出并编解码，行状态和命令在 UI 线程更新。单项路径规划失败不阻断其他文件。暂停只阻止领取下一项，恢复或停止会唤醒等待的工作循环。每次任务自行持有取消源并等待所有工作结束，UI 进度合并更新，成功时明确写入最终值。
- `UiOperationTracker` 记录仍在运行的扫描、探测、预览、安装和转码。`StopAsync` 先拒绝新任务，再请求取消，等待在途工作全部退出后允许上层释放依赖。清除视图时不抢先释放由工作任务持有的句柄和缓冲。

### TensorRT RTX 与 CUDA

在本机 Windows ML 提供程序上，`EpOptions` 未返回 `device_id`，而默认显存分配器报告 `TensorRTRTX/0`。旧代码读取空编号，17 项视频超分测试有 13 项失败。见 [旧日志](../../../.qa/media-review-2026-12-26/stopped-sr.log) 与 [设备及堆栈](../../../.qa/media-review-2026-12-26/gpu-null.log)。

`WindowsMlAccelerator` 从 TensorRT GPU 的默认 `OrtMemoryInfo.Id` 确认设备，旧选项存在时额外核对。跨 API 共享显存前，张量、上采样器和像素会话须能确认同一 GPU 编号。编号缺失或冲突时禁用相关共享路径，不猜测设备 0。保留现有 Windows 条件编译、硬件选择、DirectML 回退和禁用 CPU 算子回落的配置。

## 备选与后果

- 先删除目标、使用固定的 `.tmp` 文件或依赖存在性预检都会留下冲突窗口。采用同目录提交，代价是写入期间需要额外空间。文件系统本身的断电持久性、外部强制终止和无错误信号的截断仍有局限。
- 所有复制任务从头扫描能避开部分定位问题，但长视频成本高。保留索引定位并只对 MPEG-TS 扩大回看，极长 GOP、缺索引或损坏时间戳仍可能增加读取量。
- 按条目创建无限制任务、暂停时轮询或取消后立即释放资源会增加调度开销或引发迟到回调。限制探测并发、等待真实任务收尾后，关闭耗时取决于原生 I/O 和推理的响应。不可中断的外部调用仍可能延迟关闭。
- 硬编码 GPU 0 会在多设备环境指向错误的显存。本机只验证了单卡，未测多卡、真实 NPU、Intel QSV、AMD AMF、Linux/VAAPI、MSIX 或 NativeAOT 下的完整音视频矩阵。

## 验证范围和证据

实测日期为 2026-12-26。Windows 10.0.26300，i5-13600KF，RTX 5070 Ti，驱动 617.14，.NET SDK 11.0.101，Windows ML 2.4.89，进程内 FFmpeg N-127579-g5cb9fcd211-20261016。下表各项列出一次完整运行，不把重复运行或子集累加。日志内的瞬时速度仅供定位，本次没有建立性能基准或吞吐收益结论。原始结果位于忽略目录 [.qa/media-review-2026-12-26](../../../.qa/media-review-2026-12-26/)，含 [环境](../../../.qa/media-review-2026-12-26/environment.txt)、[版本](../../../.qa/media-review-2026-12-26/package-versions.txt) 和各项目 `latest-*-build.log`。

| 验证路径 | 本机结果 | 证据 |
| --- | --- | --- |
| 视频完整矩阵、拼接、流复制、完整性 | 145 项，143 通过，QSV 和 AMF 因本机无相应设备跳过。NVENC、10 位和 4:2:2 输入通过 | [矩阵](../../../.qa/media-review-2026-12-26/latest-video.log)、[像素格式](../../../.qa/media-review-2026-12-26/fixtures.log) |
| 独立音频和增强 | 音频 42 项、频谱增强 81 项通过 | [音频](../../../.qa/media-review-2026-12-26/latest-audio.log)、[频谱](../../../.qa/media-review-2026-12-26/latest-spectral.log) |
| 含真实服务的批处理和生命周期 | 29 项通过，覆盖 1500 个文件扫描、失败重试、暂停停止、关闭等待和迟到回调。可控时序测试使用替身，真实 FFmpeg 另测取消清理 | [批处理](../../../.qa/media-review-2026-12-26/latest-batch.log) |
| 裁剪、预览和窗口 | 13 项编辑用例通过。真实 Avalonia 编辑窗口通过范围约束、批量转码、忙碌态、预览复用和宽窄布局检查，未覆盖全部页面的人工交互 | [编辑](../../../.qa/media-review-2026-12-26/latest-editing.log)、[窗口](../../../.qa/media-review-2026-12-26/final-ui.log) |
| CPU 管线、HDR | CPU 管线 13 项、HDR 12 项通过 | [CPU 管线](../../../.qa/media-review-2026-12-26/latest-pipeline.log)、[HDR](../../../.qa/media-review-2026-12-26/latest-hdr.log) |
| 内置视频超分、CUDA 位图对照 | 视频超分 17 项通过，含 TensorRT RTX 与 DirectML。内置超分 36 组逐像素一致，加上 RIFE Lite 和 Full 后共 90 组逐像素一致，捕获 RIFE 的两路各 20 次并发调用结果一致 | [超分](../../../.qa/media-review-2026-12-26/gpufix-sr.log)、[模型](../../../.qa/media-review-2026-12-26/packaged-model-results.json)、[超分对照](../../../.qa/media-review-2026-12-26/cuda-adapters.json)、[全量对照](../../../.qa/media-review-2026-12-26/cuda-adapters-full.json)、[并发](../../../.qa/media-review-2026-12-26/latest-cuda-full.log) |
| 插帧、HDR CUDA 和 CUDA 集成 | 插帧 24 项，HDR CUDA 57 项，CUDA 集成 16 项通过，覆盖 NVIDIA 光流、NVDEC、NVENC、RIFE、取消与复用 | [插帧](../../../.qa/media-review-2026-12-26/final-interpolation.log)、[HDR CUDA](../../../.qa/media-review-2026-12-26/final-hdr-cuda.log)、[色彩与解码记录](../../../.qa/media-review-2026-12-26/hdr-cuda.json)、[集成](../../../.qa/media-review-2026-12-26/final-cuda-integration.log) |

额外核对了以下回归。

- 基线 2 秒、10 fps 的 H.264 样本 20 个包全为关键帧。修复后同一合成输入的 20 个包中有 1 个关键帧。恢复常规 GOP 后曾暴露 MPEG-TS 预览回归，最后一轮非零时间戳用例通过。见 [包时间戳](../../../.qa/media-review-2026-12-26/track-timings.json) 和 [中间失败](../../../.qa/media-review-2026-12-26/damaged-editing.log)。
- 28 秒、10 fps 的长 GOP 样本从 26.5 秒请求复制，前一关键帧在 25 秒。修正前 MPEG-TS 会回到片头，导出整段 28 秒。修正后 MP4 和 MPEG-TS 均得到视频 3.000 秒、音频约 2.995 秒。见 [修复前](../../../.qa/media-review-2026-12-26/long-editing.log)、[修复后](../../../.qa/media-review-2026-12-26/long-fix-editing.log) 和 [ffprobe 结果](../../../.qa/media-review-2026-12-26/long-gop.json)。
- 独立运行的拼接 17 项、流复制 12 项、完整性 13 项均通过，涵盖不同长度的并行 x265 两通编码与禁止覆盖的同名竞争。检查任务工作目录，原先遗留的两通统计文件在复测中未出现。见 [拼接](../../../.qa/media-review-2026-12-26/long-fix-concat.log)、[流复制](../../../.qa/media-review-2026-12-26/long-fix-copy.log)、[完整性](../../../.qa/media-review-2026-12-26/long-fix-integrity.log) 和 [目录清单](../../../.qa/media-review-2026-12-26/output-integrity.json)。
- RIFE 模型通过项目固定版本清单校验，保留 [Lite](../../../.qa/media-review-2026-12-26/rife-lite.json) 与 [Full](../../../.qa/media-review-2026-12-26/rife-full.json) 的哈希。下载模型、生成媒体、中间目录和构建输出不纳入版本库。

## 复现

在仓库根目录打开独立 PowerShell 会话。需已准备项目规定的 FFmpeg 共享库。系统 `ffmpeg` 仅生成两项附加输入，`ffprobe` 仅复核码流。真实窗口和 GPU 用例需要桌面及相应硬件，插帧首次运行需访问项目模型清单中的下载源。下面的脚本每次使用新的隔离目录。

```powershell
$qa = Join-Path (Get-Location) ".qa/media-review-2026-12-26/repro-$([guid]::NewGuid().ToString('N'))"
$env:FANCYTOOL_DATA_DIRECTORY = Join-Path $qa "data"
New-Item -Path "$qa/video/work", $env:FANCYTOOL_DATA_DIRECTORY -ItemType Directory -Force | Out-Null
foreach ($p in "FfmpegSmokeTest", "AudioSmokeTest", "BatchSmokeTest", "SpectralEnhancementSmokeTest") {
    dotnet build "FancyTool/_tools/$p" --artifacts-path "$qa/out" -m:1 --disable-build-servers -p:NuGetAudit=false
    if ($LASTEXITCODE -ne 0) { throw "Build failed for $p" }
}

ffmpeg -v error -f lavfi -i testsrc2=duration=2:size=160x120:rate=10 -c:v libx265 -x265-params log-level=error -preset ultrafast -pix_fmt yuv420p10le "$qa/video/work/sample10bit.mkv"
if ($LASTEXITCODE -ne 0) { throw "10-bit fixture failed" }
ffmpeg -v error -f lavfi -i testsrc2=duration=2:size=160x120:rate=10 -c:v libx264 -preset ultrafast -pix_fmt yuv422p "$qa/video/work/sample422.mkv"
if ($LASTEXITCODE -ne 0) { throw "4:2:2 fixture failed" }

function Invoke-FancyMediaCheck([string]$name, [string]$project = "FfmpegSmokeTest", [string]$mode = "") {
    $env:TEMP = $env:TMP = Join-Path $qa "$name/temp"
    New-Item -Path $env:TEMP, "$qa/$name/work" -ItemType Directory -Force | Out-Null
    $binary = Join-Path $qa "out/bin/$project/debug_win-x64/$project.exe"
    $options = @()
    if ($mode) { $options += $mode }
    Push-Location "$qa/$name"
    try {
        & $binary "$qa/$name/work" @options *> "$qa/$name.log"
        if ($LASTEXITCODE -ne 0) { throw "$name failed" }
    }
    finally { Pop-Location }
}

Invoke-FancyMediaCheck video
Invoke-FancyMediaCheck audio AudioSmokeTest
Invoke-FancyMediaCheck batch BatchSmokeTest
Invoke-FancyMediaCheck spectral SpectralEnhancementSmokeTest
foreach ($mode in "editing-only", "concat-only", "copy-only", "integrity-only", "pipeline-cpu", "hdr-only", "editing-ui", "sr-only", "pipeline-cuda-sr", "interpolation-only", "hdr-cuda", "pipeline-cuda", "pipeline-cuda-integration") {
    Invoke-FancyMediaCheck $mode -mode "--$mode"
}

foreach ($name in "sample10bit.mkv", "sample422.mkv", "x-10bit.mp4", "x-422.mp4") {
    ffprobe -v error -show_entries stream=codec_name,pix_fmt,width,height -of compact "$qa/video/work/$name"
}
foreach ($name in "editing-long.mp4", "editing-long.ts", "editing-tail-mp4.mp4", "editing-tail-ts.mp4") {
    $path = Join-Path $qa "editing-only/work/$name"
    ffprobe -v error -show_entries stream=codec_name,start_time,duration -of compact $path
    ffprobe -v error -select_streams v -show_entries packet=pts_time,dts_time,flags -of csv=p=0 $path | Select-String "K"
}
Get-ChildItem -LiteralPath $qa -Recurse -Force -File | Where-Object { $_.Name -like ".ft-*.tmp*" -or $_.Name -like "x265_2pass.log*" }
```

## 补充决策与复测（2026-12-26）

### 预设和时间轴

- 新选择的 18 个 p30 预设使用 30 fps 上限和 AAC，退出插帧。GIF 预设关闭声音，使用 15 fps。旧状态中与 p30 冲突的手动参数按自定义恢复，避免改变已保存的音轨选择。手动指定固定帧率仍通过 FFmpeg 的 `fps` 滤镜补帧或丢帧。
- Peak 用首帧作为时间原点，在滤镜图的去隔行之后、降噪与缩放之前，用 `select` 按输入 PTS 取每个目标时间窗的第一帧。分窗允许半个输入时钟刻度的量化误差。仅比较平均帧率会漏掉变帧率中的高速段，复用固定帧率滤镜则会在低速段复制画面。[修复前的实测](../../../.qa/media-peak-2026-12-26/prior.log)有 3 个失败。
- 同源和 Peak 在 MP4、MOV、MKV 使用 1/60000 秒编码时钟，和编码器标称帧率分开。原先按平均帧距量化会让同源变帧率的相邻帧共用时间戳，出现 [FFmpeg -22](../../../.qa/media-peak-2026-12-26/v2.log)。AVI 延续固定帧时钟，GIF 和插帧使用各自的帧率规则。本次未验证 AVI 的变帧率时间线。
- 采用细时钟后，长 GOP 的 MPEG-TS 样本出现无包时长的情况。复制到 MP4 时虽然写入了 30 帧，但最后显示的一帧被标为丢弃。仅对缺少时长的视频包按有效平均帧率或标称帧率补一个帧距。原始时长可用时照常保留。该案例的尾段由 2.900 秒恢复至 3.000 秒，见 [故障](../../../.qa/media-peak-2026-12-26/final-editing-only.log)、[末尾包与标志](../../../.qa/media-peak-2026-12-26/transport-tail.json) 和 [复测](../../../.qa/media-peak-2026-12-26/verified-editing-only.log)。

### 结果和边界

同上文机器、SDK、FFmpeg 和 GPU，Debug 托管构建。每项记录一轮，独立子集不重复累加。[构建](../../../.qa/media-peak-2026-12-26/verified-build.log)通过。[完整视频矩阵](../../../.qa/media-peak-2026-12-26/verified-all.log)包含 162 项，160 项通过，QSV、AMF 因本机无设备跳过。另跑的 [编辑](../../../.qa/media-peak-2026-12-26/verified-editing-only.log) 13 项、[CPU 管线](../../../.qa/media-peak-2026-12-26/verified-pipeline-cpu.log) 13 项、[HDR](../../../.qa/media-peak-2026-12-26/verified-hdr-only.log) 12 项、[视频超分](../../../.qa/media-peak-2026-12-26/verified-sr-only.log) 17 项和 [CUDA 集成](../../../.qa/media-peak-2026-12-26/verified-pipeline-cuda-integration.log) 16 项通过。CUDA 复测使用 [校验过的 RIFE Lite](../../../.qa/media-peak-2026-12-26/rife-lite.json)。

[帧率 17 项](../../../.qa/media-peak-2026-12-26/verified-rates-only.log)通过，含独立的变帧率样本校验。对 [ffprobe 逐包结果](../../../.qa/media-peak-2026-12-26/frame-times.json)的核对如下。

| 样本 | 限帧结果 | 对照与边界 |
| --- | --- | --- |
| 2 秒，24、30、60 fps | 上限 30 时为 48、60、60 帧，音视频从 0 开始，均为 2 秒 | 固定 30 时 24 和 60 fps 均得到 60 帧，60 fps 同源保留 120 帧 |
| 2 秒 15 fps 加 1 秒 60 fps | 直接拼接和重新编码均保留前 30 帧，后段取 30 帧。视频时长分别为 3.000 和 3.001117 秒 | 同源保留 90 帧，视频 3.017783 秒，音频 3 秒 |
| 从 24 fps 视频的 0.01 秒处裁剪 | 视频从 0.031667 秒开始，音频从 0 开始，两轨均在 1.99 秒结束 | 保留第一个有效画面相对音频的延迟 |
| 2 秒 50 fps 限至 30，2 秒 60 fps 手动限至 23.976 | 分别为 60 帧、1.993333 秒和 48 帧、2.008383 秒，音频均为 2 秒 | Peak 是名义上限。保留源 PTS 后相邻帧间距会变化，末帧时长也有误差。前例的平均值约为 30.10 fps。要求恒定帧距时请选择固定帧率 |

### 小窗口和语言切换

音视频选项保留用于持久化的原标识，运行时切换语言只刷新标签。容器或拼接模式发生变化时重新核对有效编码器。界面区分可滚动的参数和队列，长错误文本省略显示，保留行操作按钮。

- [基线](../../../.qa/media-ui-2026-12-26/baseline.log)在 920×640 窗口复现长错误把移除按钮挤到窗口外，视频转换时没有完整可见的列表行。[真实窗口复测](../../../.qa/media-peak-2026-12-26/layout.log) 54 条断言通过，覆盖简体中文深色、英文浅色、列表操作、拼接排序、暂停、取消、混合成功失败和下拉选项。保留 [截图](../../../.qa/media-peak-2026-12-26/shots-layout/)。探针检查控件中心命中并调用按钮事件，未模拟系统级鼠标输入。
- [编辑窗口](../../../.qa/media-peak-2026-12-26/verified-editing-ui.log)逐一选择 GIF 和所有 p30 预设，验证手动帧率和旧设置恢复。静态核对两页 XAML、主 ViewModel、MediaOption 和动态编码速度使用的 [156 个双语键](../../../.qa/media-peak-2026-12-26/localization.json)，均存在且非空。

复用上文的隔离构建脚本及矩阵输入。设置好 `$qa` 和 `Invoke-FancyMediaCheck` 后，执行以下命令。窗口探针源文件保留在本机 [MediaUiProbe](../../../.qa/media-ui-2026-12-26/MediaUiProbe/Program.cs)，预设回归用例已纳入仓库中的 `--editing-ui`。

```powershell
foreach ($mode in "rates-only", "editing-only", "editing-ui", "pipeline-cpu", "hdr-only", "sr-only", "pipeline-cuda-integration") {
    Invoke-FancyMediaCheck $mode -mode "--$mode"
}
Get-ChildItem "$qa/rates-only/work/rates/*.mp4" | ForEach-Object {
    ffprobe -v error -show_entries stream=codec_name,start_time,duration,avg_frame_rate,nb_frames:packet=stream_index,pts_time,dts_time,duration_time -of json $_.FullName
}

$probe = ".qa/media-ui-2026-12-26/MediaUiProbe"
dotnet build $probe --artifacts-path "$qa/uiout" -m:1 --disable-build-servers -p:NuGetAudit=false
if ($LASTEXITCODE) { throw "MediaUiProbe build failed" }
$env:FANCYTOOL_DATA_DIRECTORY = "$qa/layout/app-data"
New-Item -ItemType Directory -Force $env:FANCYTOOL_DATA_DIRECTORY, "$qa/shots-layout" | Out-Null
Push-Location "$qa/layout"
try {
    ffmpeg -v error -f lavfi -i testsrc2=duration=8:size=640x360:rate=24 -f lavfi -i sine=frequency=440:duration=8:sample_rate=48000 -c:v libx264 -preset ultrafast -c:a aac "Short video 24 fps.mp4"
    ffmpeg -v error -f lavfi -i anullsrc=r=48000:cl=stereo -t 18 -c:a pcm_s16le "Silent audio 48 kHz.wav"
    & "$qa/uiout/bin/MediaUiProbe/debug_win-x64/MediaUiProbe.exe" "$qa/shots-layout" *> "$qa/layout.log"
    if ($LASTEXITCODE) { throw "MediaUiProbe failed" }
}
finally { Pop-Location }
```
