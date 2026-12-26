[**English**](README.en.md) | **中文**

<div align="center">
  <img src="FancyTool/Assets/storeIcon.ico" alt="Logo" width="96">


  <h1>妙妙工具</h1>

  <h3>FancyTool</h3>

  <h4>
    基于 Avalonia 12 + FluentAvalonia 构建的轻量级桌面工具集<br>
    面向 Windows 与 Linux 平台，集成通信调试、加密、文件、图片与音视频处理工具
  </h4>
  <div>
    <a href="https://github.com/Johnwikix/LittleFancyToolAva/releases/latest"><img src="https://img.shields.io/github/downloads/Johnwikix/LittleFancyToolAva/total?label=%E4%B8%8B%E8%BD%BD%E9%87%8F" alt="下载量"></a>
    <img src="https://img.shields.io/badge/语言-C%23-purple" alt="C#">
    <img src="https://img.shields.io/badge/UI-Avalonia%2012-blue" alt="Avalonia">
    <img src="https://img.shields.io/badge/主题-FluentAvalonia-blue" alt="FluentAvalonia">
    <img src="https://img.shields.io/badge/.NET-11.0-purple" alt=".NET 11">
    <img src="https://img.shields.io/badge/平台-Windows%20%7C%20Linux-blue" alt="Platform">
    <img src="https://img.shields.io/badge/许可证-GPL--3.0-blue" alt="License">
  </div>

  <div>
    <a href="https://github.com/Johnwikix/LittleFancyToolAva"><img src="https://img.shields.io/badge/GitHub-Johnwikix%2FLittleFancyToolAva-181717?logo=github&logoColor=white" alt="GitHub Repo"></a>
    <img src="https://img.shields.io/github/stars/Johnwikix/LittleFancyToolAva?style=social" alt="Stars">
    <img src="https://img.shields.io/github/forks/Johnwikix/LittleFancyToolAva?style=social" alt="Forks">
    <img src="https://img.shields.io/github/watchers/Johnwikix/LittleFancyToolAva?style=social" alt="Watchers">
  </div>


  <br>

</div>

<br>

## 📥 下载与安装

<div align="center">

| Microsoft Store（推荐） |
| :---: |
| <a href="https://apps.microsoft.com/detail/9P543GHQQKVK?referrer=appbadge&mode=direct"><img src="https://get.microsoft.com/images/en-us%20dark.svg" width="200"/></a><br>通过 Microsoft Store 获取最佳安装与更新体验 |

</div>

MSIX 版启动时需要有效的正式许可或尚未到期的 Store 试用许可。首次验证失败时工具保持锁定。已确认的许可在同一进程中遇到临时查询故障时保留，试用到期时间不延长。明确撤权或试用到期时，应用锁定窗口，停止任务并重新进入授权页。非 MSIX 的 Windows 和 Linux 发行版无需 Store 许可。详见[授权策略](FancyTool/docs/adr/0016-msix-application-license.md)和[临时故障处理](FancyTool/docs/adr/0020-license-transient-failure-retention.md)。

<br>

## 🌟 核心功能

在首页按工具名、用途或格式搜索，按 Enter 打开首项，用 Esc 清空搜索。分类浏览和搜索不会启动后台通信、下载模型或生成密钥。首次打开工具后，切换页面可保留当前会话。

### 🛰️ 通信调试

- 串口、TCP 和 UDP 支持多个会话，可单独查看日志或合并显示。暂停滚动时仍会接收和记录数据。
- TCP 可作服务器或客户端。服务器支持向选中的客户端发送数据，取消选择后恢复广播。UDP 支持单播和组播。
- TCP / UDP 链路测试用于测量带宽，UDP 同时记录丢包。开始测试会停止同页活动中的调试会话。

### 🔐 加解密与编码

- 🔒 **对称加密**：DES、AES、SM4（国密）字符串加解密
- 🔑 **非对称加密**：RSA、SM2（国密）密钥对生成与加解密
- #️⃣ **哈希计算**：MD5、SHA 系列、SM3（国密）摘要
- 🅱️ **Base64 编解码**支持 UTF-8 文本。长文本提供预览，复制和转换使用完整内容。

### 🗂️ 文件与图片工具

- 📁 **文件夹比较**按相对路径配对，可核对 SHA-256 和音乐标题。读取失败会单独列出。
- 🔐 **文件加解密**支持批量 AES 加密和解密。首次用新生成或编辑过的密钥加密时，可选择先导出密钥及 IV，或确认已备份。请将明文 JSON 与加密文件分开保管。退出应用会丢弃文件密钥。
- 🖼️ **图片与 Base64**支持双向转换。预览可能按比例缩小，保存图片时保留原始分辨率。
- 🖼️ **图片转换**支持 JPEG、PNG、BMP、WebP、TIFF、DDS、JXL、ICO、GIF 和 Windows 上的 HEIC 输出。动画输入只转换首帧。文件加解密和图片队列均可拖入文件或目录，取消或部分失败后可只重试未完成项。

图片超分提供 RealESRGAN x4plus、x4plus anime、general x4v3 和 ClearReality V1 四款模型，支持 2× / 4×，默认使用 ClearReality。已移除采用非商业许可的模型；旧版本中选择这些模型的设置会回退到 ClearReality，其他模型选择和有效倍率保持不变。详见[模型移除决策](FancyTool/docs/adr/0015-remove-noncommercial-image-models.md)。

透明图片的像素转换与透明度合成支持 SIMD 加速。保留模型的真实 GPU 复测、输出一致性和性能边界见[图片 / 视频验证报告](FancyTool/docs/gpu-inference-validation-2026-10-23.md)。

### 🎬 视频转码

视频转码基于进程内 FFmpeg，支持批量转换、单独剪辑与 GIF 导出。帧率上限模式保留较低的源帧率。固定帧率模式按指定节奏输出。

拼接模式：勾选后按列表顺序把多个视频合并为一个文件，用每行的 ↑↓ 按钮调整顺序，每段可设置循环次数（该片段在成片中重复几次）并保留各自的裁剪范围。分辨率不一致的片段以第一个视频为基准等比缩放并加黑边，帧率保留各段原始时间戳；一次编码完成输出（无中间文件）。拼接模式下 AI 超分与插帧不可用。设计见 [ADR 0018](FancyTool/docs/adr/0018-concat-mode.md)。

“滤镜”页支持 RIFE AI 插帧和无需模型的 CPU 运动补偿插帧，可选择 2×、4× 或 6× 源帧率，保持原时长和音画同步，并默认启用场景切换保护。AI 插帧提供 RIFE 4.25 Lite（默认）与 4.25，沿用 Windows ML 的 GPU/NPU 加速和 DirectML GPU 回退；模型按需下载至统一模型目录的 `Interpolation` 子目录，支持校验和目录迁移。开启插帧后，GIF 同样使用所选倍率；RIFE 可对 HDR 输入映射后补帧并输出 10 位 HDR；其他插帧方式仍需选择“强制 SDR”。与超分同时启用时自动选择处理顺序，也可手动选择先插帧或先超分；未开启超分的降分辨率输出会先缩小画面，以降低插帧计算量。NPU 首次编译大画面可能较慢，速度优先推荐 GPU。

NVIDIA 光流使用 `fruc_vulkan`，要求驱动暴露 `VK_NV_optical_flow` 等所需能力，并通过应用的 2×/4×/6× 实际生成帧校验；RTX 5070 Ti 已验证。该路径通过上传/回读接入现有处理链，尚非 CUDA 全显存路径。CPU 运动补偿的 `minterpolate` 核心不支持切片多线程，总 CPU 占用低不代表单核没有饱和。

“画质”页集中显示 AI 视频超分和 HDR 输出选项。HDR 输出可选“与源一致”“强制 HDR”“强制 SDR”：强制 HDR 将 SDR 经 BT.2446 逆映射转换为 1000 尼特目标的 10 位 PQ / BT.2020；强制 SDR 对 HDR 做亮度映射并输出 BT.709。与源一致保留 SDR、PQ 或 HLG 类型，GIF 始终输出 SDR。不支持 10 位 HDR 的编码器或档次会提示调整设置。

视频超分提供 Anime4K CNN S/M、FSRCNNX s/m 和 RAVU Lite r2/r3 六档，模型随应用分发，可离线安装与校验，存放在模型管理目录的 `VideoSr` 子目录。仅使用 GPU，按模型自动选择已验证的后端，没有 CPU 回退。Anime4K / FSRCNNX 可选 FP16，使用厂商 GPU 加速（Intel 为 OpenVINO）；RAVU r2 使用 DirectML FP32，r3 使用厂商 GPU FP32。缺少兼容组件时可点击安装 GPU 加速。批量视频独占租用并复用已编译会话。2×运行一次，4×运行两次，耗时和内存更高。旧视频模型选择会迁移到 Anime4K S。模型来源及许可见 [模型说明](FancyTool/Libraries/VideoSr/NOTICE.md)。

超分和插帧使用有界流水线，让解码、推理、编码与封装处理不同的帧。Windows 的 NVIDIA 编码任务优先使用 NVDEC；常见 8 位 SDR 和 10 位 4:2:0 PQ/HLG 输入可经 CUDA 像素转换、色调映射、超分、RIFE 直接交给 NVENC，HDR 使用 P010 硬件帧，整帧保留在显存。场景检测仅回读标志，预览先在 GPU 缩小；CPU 负责音频、调度和封装。特殊滤镜、色彩格式及 DirectML 等路径保留混合处理，硬件解码协商失败会完整重试软件解码。GPU 色彩转换与原 zscale 路径存在舍入和采样差异，不能宣称逐像素相同。设计及验证见 [显存管线设计](FancyTool/docs/adr/0011-gpu-resident-video-frames.md) 和 [RTX 5070 Ti 实测](FancyTool/docs/video-cuda-pipeline-2026-10-17.md)。

现有超分与 RIFE 模型处理 SDR 图像；HDR 素材会先映射为 SDR，再按输出选择生成 1000 尼特目标的 HDR。逆映射可扩展高光，但不能保证恢复 SDR 中已经丢失的细节。算法与模型目录说明见 [设计记录](FancyTool/docs/adr/0005-model-storage-and-hdr-output.md)，GPU 实现与边界见 [HDR 管线设计](FancyTool/docs/adr/0012-hdr-cuda-video-pipeline.md) 和 [HDR 实测](FancyTool/docs/video-hdr-cuda-2026-10-17.md)。

### 🎵 音频转码

音频转码同样基于进程内 FFmpeg，支持批量转换，标签与封面跟随写入：无损输出支持 FLAC / ALAC / WAV / AIFF（可选位深，Auto 按源推断 16/24/32bit 或 float），有损输出支持 MP3 / AAC / OGG / Opus / WMA / AC3 / MP2；采样率可跟随源并按编码器支持表自动对齐（如 MP3 上限 48 kHz、Opus 仅 8/12/16/24/48 kHz，DSD 源默认 176.4 kHz）。内置 DSP 升频：对 44.1/48 kHz 单/双声道 PCM 输入补全高频并提升采样率，倍率决定目标采样率，最高 192 kHz，仅无损输出可用。

### ⌨️ 命令行（CLI）

`fancy-tool` 与桌面应用共用 `FancyTool.Core`。18 个命令组、56 条命令涵盖文本、文件、图片、音视频、通信调试、模型管理和技能安装。使用 `--help` 查看命令和示例。

```powershell
fancy-tool --help                  # 命令组索引
fancy-tool video transcode -help   # 单命令选项与示例
fancy-tool file keygen --key-length 256 --key-type hex -o key-iv.json
fancy-tool file encrypt -i report.pdf --key-file key-iv.json --out-dir out
```

进度写 stderr、结果写 stdout，`--json` 输出机器可读结果，`-lang zh|en` 切换帮助语言。批处理语义（可重复 `-i`、`--out-dir`、失败明细）与 GUI 一致，`file keygen` 生成的密钥文件在 GUI 与 CLI 之间互通。

MSIX 注册 `fancy-tool.exe` 执行别名，Inno 安装器将 `cli` 目录追加到当前用户的 PATH。首次启动可选择跳过，或为 Claude Code、Cursor、Gemini CLI、Codex、GitHub Copilot CLI 和 Qoder 安装技能。只有选中附加项或使用 `--agents-md` 才会更新 `~/.qoder-cn/AGENTS.md` 中的受管区段。单独安装可用 `fancy-tool skill install --agent codex`。详见 [CLI 验证和文件保护](FancyTool/docs/cli-review-2026-12-26.md)。

## 📊 功能矩阵

| 类别 | 工具 | 说明 | 算法 / 实现 | 主要依赖 |
| :--- | :--- | :--- | :--- | :--- |
| 通信 | 串口调试 | 串口收发与调试 | `System.IO.Ports` | System.IO.Ports |
| 通信 | TCP 调试 | 服务端、客户端和带宽测试 | `TcpListener` / `Socket` | .NET BCL |
| 通信 | UDP 通信 | UDP 收发调试 + 链路测试（带宽与丢包率） | `UdpClient` | .NET BCL |
| 对称加密 | DES | DES 加解密 | DES | .NET System.Security.Cryptography |
| 对称加密 | AES | AES 加解密 | AES | .NET System.Security.Cryptography |
| 对称加密 | SM4 | SM4 国密加解密 | SM4 | BouncyCastle.Cryptography |
| 非对称加密 | RSA | RSA 加解密 | RSA | .NET System.Security.Cryptography |
| 非对称加密 | SM2 | SM2 国密加解密 | SM2 | BouncyCastle.Cryptography |
| 哈希 | MD5 | MD5 摘要 | MD5 | .NET System.Security.Cryptography |
| 哈希 | SHA | SHA-1/256/384/512 | SHA 系列 | .NET System.Security.Cryptography |
| 哈希 | SM3 | SM3 国密摘要 | SM3 | BouncyCastle.Cryptography |
| 编码 | Base64 | 文本编解码 | Base64 | .NET BCL |
| 文件 | 文件夹比较 | 两个目录差异对比 | SHA-256 哈希 / 音乐标题 | .NET BCL / ATL |
| 文件 | 文件加解密 | 批量加密和解密 | AES 流式读写 | .NET BCL |
| 图片 | 图片与 Base64 | 双向转换、预览 | PNG、Base64 | .NET BCL / SkiaSharp |
| 图片 | 图片转换 | 多格式输出、降采样、首帧转换 | 像素解码、缩放和编码 | SkiaSharp / FFmpeg / Windows HEIC |
| 图片 | 图片超分 | AI 图片超分辨率（2× / 4×，GPU 加速） | RealESRGAN / ClearReality 等（ONNX 推理） | ONNX Runtime / Windows ML |
| 音视频 | 视频转码 | 批量视频转码、拼接（顺序调整 + 每段循环次数）与 GIF 导出，支持 HDR 输出、AI 超分与插帧 | FFmpeg 滤镜图 + 显存管线（NVDEC/NVENC）+ 超分/插帧模型 | FFmpeg.AutoGen / ONNX Runtime |
| 音视频 | 音频转码 | 批量音频转换与 DSP 升频（最高 192 kHz） | FFmpeg 编码 + 托管 DSP 升采样 | FFmpeg.AutoGen |
| 命令行 | `fancy-tool` | 18 组、56 条命令 | `FancyTool.Core` | .NET BCL / FFmpeg / Windows ML 或 ONNX Runtime |

## 🖼️ 软件截图

以下为历史版本截图。新版首页、批处理和通信页面的验证范围见[桌面复核记录](FancyTool/docs/fancy-review-2026-12-26.md)。

<img src="FancyTool/docs/img/zh/1.png" width="50%"><img src="FancyTool/docs/img/zh/2.png" width="50%">
<img src="FancyTool/docs/img/zh/3.png" width="50%"><img src="FancyTool/docs/img/zh/4.png" width="50%">
<img src="FancyTool/docs/img/zh/5.png" width="50%"><img src="FancyTool/docs/img/zh/6.png" width="50%">
<img src="FancyTool/docs/img/zh/7.png" width="50%"><img src="FancyTool/docs/img/zh/8.png" width="50%">
<img src="FancyTool/docs/img/zh/9.png" width="50%"><img src="FancyTool/docs/img/zh/10.png" width="50%">
<img src="FancyTool/docs/img/zh/11.png" width="50%"><img src="FancyTool/docs/img/zh/12.png" width="50%">
<img src="FancyTool/docs/img/zh/13.png" width="50%"><img src="FancyTool/docs/img/zh/14.png" width="50%">
<img src="FancyTool/docs/img/zh/15.png" width="50%"><img src="FancyTool/docs/img/zh/16.png" width="50%">

## 🧱 技术架构

- **工程划分**：`FancyTool.Core`（算法、服务、模型、音频 DSP、进程内 FFmpeg、命令行命令目录）+ `FancyToolAva`（Avalonia 界面与 ViewModel）+ `FancyTool.Cli`（`fancy-tool` 可执行文件，仅引用 Core）。Core 通过 `IUiDispatcher`、`LocalizationRegistry.Provider`、PNG 字节预览和 `ISuperResolutionPreferences` 四个接缝与 UI 解耦，界面与命令行复用同一实现
- **UI**：Avalonia 12 桌面端 + FluentAvalonia 3.0（FANavigationView / Frame / ContentDialog 体系），跟随系统 / 浅色 / 深色三套主题
- **MVVM**：`CommunityToolkit.Mvvm`（`[ObservableProperty]` / `[RelayCommand]` 源生成）
- **依赖注入**：`Microsoft.Extensions.DependencyInjection` 容器统一管理 Services、ViewModels、Algorithms（`AddSingleton` / `AddTransient` / `AddKeyedSingleton`），在 `App.axaml.cs` 中配置
- **导航**：`NavigationFactory` 实现 `IFANavigationPageFactory`，通过 `FAFrame.NavigateFromObject` 跳转；`IViewLifecycle` 钩子在进入 / 离开页面时调度 ViewModel 生命周期
- `IViewStateService` 按需恢复页面设置。`ApplicationHostService` 退出前捕获已打开工具的状态，同时保留尚未访问的页面。
- `Serilog` 通过 `Microsoft.Extensions.Logging` 写入应用数据目录的 `logs` 子目录。
- `Program.cs` 捕获启动异常并返回非零退出码，Windows 上可显示系统错误框。
- Windows 独立版默认使用自包含 NativeAOT。MSIX 使用 `FancyToolMsixBuild=true` 切换为托管发布。CLI 使用托管自包含发布，Windows 版放在 `cli` 子目录，Linux 版独立发布。

## 🛠️ 构建

### 前置条件

- [.NET 11 SDK](https://dotnet.microsoft.com/)（仓库不再提供 `global.json`，默认使用本机已安装的最高版本 SDK；CI 建议显式安装 11.0.100 固定版本）
- 推荐 Windows 10 19041 或更高版本。Inno 与 MSIX 安装包的系统下限为 18362。
- Linux x64（如 Ubuntu 22.04+，需安装 `.deb` 运行时依赖）
- 推荐使用 Visual Studio 2026

### 从源码构建

请在仓库根目录运行。先按目标平台获取并校验 FFmpeg 库，缺少任一依赖会导致构建报错 `FT1001`。跨平台打包可指定 `-Platform all`。

```powershell
pwsh -File ./FancyTool/Libraries/FFmpeg/fetch-ffmpeg.ps1 -Platform win
pwsh -File .\FancyTool\publish-win.ps1
```

可选参数：

```powershell
# 自定义配置与输出目录
pwsh -File .\FancyTool\publish-win.ps1 -Configuration Debug -Output .\out\debug

# 只发布 GUI，跳过 CLI
pwsh -File .\FancyTool\publish-win.ps1 -SkipCli
```

Windows 默认发行目录为 `FancyTool/bin/Release/net11.0-windows10.0.19041.0/win-x64/publish`。运行 `FancyToolAva.exe` 或 `cli/fancy-tool.exe`。使用 `-Output` 自定义发布目录，用 `-ArtifactsPath` 隔离中间产物。

### 调试运行

脚本外如需快速迭代，可使用 dotnet CLI 直接启动：

```bash
dotnet run --project FancyTool/FancyToolAva.csproj -c Debug

# 命令行版本
dotnet run --project FancyTool/FancyTool.Cli -c Debug -- video probe -i D:\video\sample.mkv
```

### 跨平台分发

- Linux x64 先执行 `pwsh -File FancyTool/Libraries/FFmpeg/fetch-ffmpeg.ps1 -Platform linux`，再执行 `pwsh -File FancyTool/publish-linux-deb.ps1`。在 Linux 上默认发布 NativeAOT，从 Windows 交叉打包时追加 `-Managed`。`.deb` 仅包含桌面应用。正式打包时使用 `-Maintainer` 或环境变量 `FANCYTOOL_DEB_MAINTAINER` 提供“名称 <邮箱>”，未提供时沿用示例地址并提示。
- Windows MSIX 包：通过 `FancyToolAva.Msix` 项目打包（`FancyToolMsixBuild=true` 时使用独立输出目录 `bin/msix` / `obj/msix`），图标重采样脚本位于 `FancyToolAva.Msix/generate-msix-icons.ps1`；清单的第二个 Application 把 `cli\fancy-tool.exe` 注册为应用执行别名 `fancy-tool.exe`，安装后命令行可直接调用；生成与验证方式见 [ADR 0009](FancyTool/docs/adr/0009-msix-entry-point-output-metadata.md) 与 [ADR 0021](FancyTool/docs/adr/0021-cli-project-core-extraction-and-skill-install.md)
- 独立发布 Linux CLI 可用 `dotnet publish FancyTool/FancyTool.Cli -c Release -r linux-x64 --self-contained true`。

> Linux 版已验证托管交叉打包及包内文件。Linux 真机安装、桌面运行和原生发布仍需实测。详见[打包记录](FancyTool/docs/packaging-review-2026-12-26.md)。

### 回归验证

在仓库根目录运行 `pwsh -File FancyTool/_tools/DesktopSmokeTest/Test-Resources.ps1 -CheckChanges` 检查双语文案与本次变更的行尾。桌面、原生发布、通信、媒体和 CLI 的复现命令见[验证索引](FancyTool/docs/fancy-review-2026-12-26.md)。

## 💖 依赖与致谢

### 第三方库

| 库 | 用途 | 许可证 |
| :--- | :--- | :--- |
| [Avalonia](https://avaloniaui.net/) | 跨平台 UI 框架 | MIT |
| [Avalonia.Desktop](https://avaloniaui.net/) | 桌面端运行支持 | MIT |
| [Avalonia.Fonts.Inter](https://avaloniaui.net/) | Inter 字体 | MIT |
| [FluentAvaloniaUI](https://github.com/amwx/FluentAvalonia) | Fluent Design 控件库 | MIT |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | MVVM 源生成框架 | MIT |
| [Microsoft.Extensions.DependencyInjection](https://learn.microsoft.com/dotnet/core/extensions/dependency-injection) | 依赖注入容器 | MIT |
| [Microsoft.Extensions.Logging](https://learn.microsoft.com/dotnet/core/extensions/logging) | 统一日志抽象 | MIT |
| [Serilog](https://serilog.net/) | 结构化日志 | Apache-2.0 |
| [Serilog.Extensions.Logging](https://github.com/serilog/serilog-extensions-logging) | Serilog ↔ MEL 桥接 | Apache-2.0 |
| [Serilog.Sinks.File](https://github.com/serilog/serilog-sinks-file) | 文件日志输出 | Apache-2.0 |
| [BouncyCastle.Cryptography](https://www.bouncycastle.org/csharp/) | SM2、SM3、SM4 | MIT |
| [z440.atl.core](https://github.com/Zeugma440/atldotnet) | 音频元数据（音乐标题提取） | MIT |
| [System.IO.Ports](https://learn.microsoft.com/dotnet/api/system.io.ports) | 串口通信 | MIT |
| [Lang.Avalonia](https://github.com/avaloniaui/avalonia) | 多语言运行时（`I18nManager` / `lan:I18n`） | MIT |
| [Lang.Avalonia.Json](https://github.com/avaloniaui/avalonia) | JSON 多语言插件（`i18n\*.json`） | MIT |
| [Avalonia.Skia](https://github.com/AvaloniaUI/Avalonia) | Skia 渲染层（Avalonia Desktop 传递依赖） | MIT |
| [SkiaSharp](https://github.com/mono/SkiaSharp) | 图片处理与格式转换（直接用于 ICO / PNG / JPEG / WebP / HEIF / GIF / BMP 编码） | MIT |
| [HarfBuzzSharp](https://github.com/harfbuzz/harfbuzz-sharp) | 文字整形（Avalonia Desktop 传递依赖） | MIT |
| [FFmpeg](https://ffmpeg.org/) | 视频/音频转码（FFmpeg GPL shared 库（固定 N-127579，六库 ABI 与 9.0 绑定兼容）随应用分发，进程内经 FFmpeg.AutoGen 直调；二进制不入库，首次构建前运行 `FancyTool/Libraries/FFmpeg/fetch-ffmpeg.ps1`，见 `FancyTool/Libraries/FFmpeg/BUILD_INFO.md`） | GPL-3.0 |
| [FFmpeg.AutoGen](https://github.com/Ruslan-B/FFmpeg.AutoGen) | FFmpeg C API 的 .NET 绑定 | MIT |
| [Packaging.Targets](https://github.com/qmfrederik/dotnet-packaging) | Linux `.deb` 包打包（`CreateDeb` MSBuild 目标） | MIT |

## 📄 许可证

本项目基于 [GPL-3.0 许可证](LICENSE) 授权。

视频转码功能捆绑分发 FFmpeg GPL shared 库（固定 N-127579，六库 ABI 与 9.0 绑定兼容）（含 libx264/libx265 等 GPL 组件，位于应用根目录，
许可证文本随应用分发至 `Licenses/FFmpeg.txt`），因此本仓库自捆绑之日起由 MIT 变更为 GPL-3.0。
六库二进制不入库（单文件超过 GitHub 的 100 MB 限制），首次构建前运行 `pwsh -File FancyTool/Libraries/FFmpeg/fetch-ffmpeg.ps1` 获取并校验。
GPLv3 对应源码：FFmpeg 源码（提交 [5cb9fcd211](https://github.com/FFmpeg/FFmpeg/commit/5cb9fcd211)）与完整构建脚本（[BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds) tag `autobuild-2026-10-16-13-04`）；随包分发的 `Licenses/FFmpeg.txt` 头部含完整书面 offer，链接失效时经 [仓库 issue](https://github.com/Johnwikix/LittleFancyToolAva/issues) 索取。

## 🗂️ 数据存储

应用程序数据存储位置：

- Windows 数据目录为 `%LocalAppData%\FancyTool\`，MSIX 由系统重定向到包内 LocalCache。Linux 使用 `SpecialFolder.ApplicationData` 下的 `fancy-tool`，通常为 `~/.config/fancy-tool/`。`FANCYTOOL_DATA_DIRECTORY` 可以指定独立数据目录。
- `logs` 按日期和大小滚动，单文件阈值 50 MiB，最多保留 30 个文件。
- `preferences.json` 保存应用偏好，`view-states.json` 保存工具选项。新安装默认不保存文本工具的输入、密钥或通信发送内容。旧版已保存输入会沿用原选择。开启保留会在本机以明文保存，关闭会清除已保存的输入。文件加密的密钥和 IV 始终需要单独导出。
- 多个实例同时使用时，旧窗口不会覆盖其他实例已保存的新配置。请在最近一次保存设置的窗口中继续修改。
- 设置页可切换模型目录。迁移按清单与 SHA-256 校验文件，保存成功后自动生效。同名的个人文件不会被当成模型删除。首次使用图片超分时下载所选模型。RIFE 插帧模型按需下载至 `Interpolation`，随应用提供的视频超分模型可离线校验并安装到 `VideoSr`。
  - 海外/高级用户可通过设置系统环境变量 `HF_ENDPOINT` 自定义镜像站
  - 旧版本若把 `preferences.json` 放在 EXE 旁，首次启动会自动迁移到 `%LocalAppData%\FancyTool\`

---
