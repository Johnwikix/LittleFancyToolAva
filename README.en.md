**English** | [**中文**](README.md)

<div align="center">
  <img src="FancyTool/Assets/storeIcon.ico" alt="Logo" width="96">


  <h1>FancyTool</h1>

  <h3>妙妙工具</h3>

  <h4>
    A lightweight desktop toolkit built with Avalonia 12 + FluentAvalonia<br>
    Targeting Windows and Linux, bundling communication debugging, encryption, file, image and media tools
  </h4>

  <div>
    <a href="https://github.com/Johnwikix/LittleFancyToolAva/releases/latest"><img src="https://img.shields.io/github/downloads/Johnwikix/LittleFancyToolAva/total?label=Downloads" alt="Downloads"></a>
    <img src="https://img.shields.io/badge/Language-C%23-purple" alt="C#">
    <img src="https://img.shields.io/badge/UI-Avalonia%2012-blue" alt="Avalonia">
    <img src="https://img.shields.io/badge/Theme-FluentAvalonia-blue" alt="FluentAvalonia">
    <img src="https://img.shields.io/badge/.NET-11.0-purple" alt=".NET 11">
    <img src="https://img.shields.io/badge/Platform-Windows%20%7C%20Linux-blue" alt="Platform">
    <img src="https://img.shields.io/badge/License-GPL--3.0-blue" alt="License">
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

## 📥 Download & Install

<div align="center">

| Microsoft Store (Recommended) |
| :---: |
| <a href="https://apps.microsoft.com/detail/9P543GHQQKVK?referrer=appbadge&mode=direct"><img src="https://get.microsoft.com/images/en-us%20dark.svg" width="200"/></a><br>Get the best installation and update experience via Microsoft Store |

</div>

The MSIX app checks for a full or unexpired trial license at startup. An unsuccessful initial check keeps tools locked. A transient query failure during a verified session preserves the last decision without extending a trial. Explicit revocation or expiration locks the window, stops work and returns to the license screen. Standalone Windows and Linux distributions work without Store licensing. See [license checks](FancyTool/docs/adr/0016-msix-application-license.md) and [transient failures](FancyTool/docs/adr/0020-license-transient-failure-retention.md).

<br>

## 🌟 Features

Search Home by tool name, task or format. Enter opens the first result and Esc clears the search. Browsing and searching leave communication services, model downloads and key generation idle. Open tools keep their current session when you change pages.

### 🛰️ Communication Debug

- Serial, TCP and UDP support multiple sessions with separate or merged logs. Pausing auto-scroll keeps receiving and recording data.
- Use TCP in server or client mode. Servers can target selected clients or clear the selection to broadcast. UDP supports unicast and multicast.
- TCP and UDP link tests measure throughput. UDP also tracks packet loss. Starting a link test stops the active debug sessions on that page.

### 🔐 Encryption & Encoding

- 🔒 **Symmetric Ciphers**: DES, AES, SM4 (national cipher)
- 🔑 **Asymmetric Ciphers**: RSA, SM2 (national cipher) key pair generation and encryption
- #️⃣ **Hashing**: MD5, SHA family, SM3 (national cipher) digests
- 🅱️ **Base64** encodes and decodes UTF-8 text. Long inputs use a preview. Copy and conversion operate on the full text.

### 🗂️ File & Image Tools

- 📁 **Folder Compare** matches relative paths, optionally comparing SHA-256 digests and music titles. Read errors appear separately.
- 🔐 **File Encryption** processes batches using AES. Before using a new or edited key, export the key and IV or confirm that you have a backup. Store the plain-text JSON securely and separately from the encrypted files. The app discards file keys on exit.
- 🖼️ **Image ↔ Base64** converts in both directions. Large previews may be scaled down. Saving uses the full resolution.
- 🖼️ **Image Convert** writes JPEG, PNG, BMP, WebP, TIFF, DDS, JXL, ICO and GIF. HEIC output is available on Windows. Animated inputs use the first frame. Drop files or folders into either batch tool and retry unfinished items after cancellation or partial failure.

Image enhancement offers four models: RealESRGAN x4plus, x4plus anime, general x4v3 and ClearReality V1, with 2× / 4× output and ClearReality selected by default. Models with noncommercial licenses have been removed. Legacy selections of removed models fall back to ClearReality; other model selections and valid scales are preserved. See the [model removal decision](FancyTool/docs/adr/0015-remove-noncommercial-image-models.md).

Transparent image conversion and alpha compositing use SIMD acceleration. See the [image / video GPU validation report](FancyTool/docs/gpu-inference-validation-2026-10-23.md) for hardware tests, output comparisons, and performance limits.

### 🎬 Video Transcoding

Video transcoding uses in-process FFmpeg for batch conversion, trimming and GIF export. A peak frame rate caps faster input while preserving slower sources. Fixed frame rate produces a regular output cadence.

Concatenate mode: check it to merge all videos in list order into a single file. Use each row's up/down buttons to reorder, set a per-clip loop count (how many times the clip repeats in the output), and keep each clip's own trim range. Mismatched resolutions are scaled to the first video with letterboxing; frame rates keep each clip's original timing. The output is encoded in a single pass with no intermediate files. AI super-resolution and interpolation are unavailable in this mode. See [ADR 0018](FancyTool/docs/adr/0018-concat-mode.md).

The Filters tab offers RIFE AI interpolation and model-free CPU motion compensation, with 2×, 4×, or 6× the source frame rate. Playback duration and audio sync are preserved, with scene-cut protection enabled by default. RIFE 4.25 Lite (default) and 4.25 use Windows ML GPU/NPU providers with DirectML GPU fallback. Models download on demand into the shared model directory's `Interpolation` subfolder and support verification and directory migration. With interpolation enabled, GIF uses the selected multiplier too; RIFE can tone-map HDR input and produce 10-bit HDR output; other interpolation modes require Force SDR. The combined processing order is automatic or can be selected manually. When upscaling is disabled, output downscaling runs before interpolation to reduce processing cost. NPU compilation may take longer for large frames; GPU is recommended for speed.

NVIDIA optical flow uses `fruc_vulkan`, requires the necessary driver capabilities including `VK_NV_optical_flow`, and is exposed only after real 2×/4×/6× frame generation probes pass. RTX 5070 Ti has been verified. This path uploads and downloads frames; it is not the CUDA GPU-resident path. CPU motion compensation uses `minterpolate`, whose core does not support slice threading, so low overall CPU utilization can still mean a saturated single core.

The Quality tab contains AI video enhancement and HDR output controls. Choose Same as Source, Force HDR or Force SDR. Force HDR expands SDR through BT.2446 inverse tone mapping to a 1000-nit target with 10-bit PQ / BT.2020 output. Force SDR tone-maps HDR to BT.709. Same as Source retains SDR, PQ or HLG; GIF is always SDR. Incompatible eight-bit encoders or profiles report an error.

Video enhancement offers six tiers: Anime4K CNN S/M, FSRCNNX s/m and RAVU Lite r2/r3. Models are bundled for offline installation and verification in the managed model directory's `VideoSr` subfolder. Inference requires a GPU, with a validated backend selected automatically and no CPU fallback. Anime4K / FSRCNNX support optional FP16 through vendor GPU acceleration (OpenVINO on Intel); RAVU r2 uses DirectML FP32 and r3 uses vendor GPU FP32. Install GPU acceleration if compatible components are missing. Batch videos lease compiled sessions exclusively and reuse them. 2× runs once and 4× runs twice, using more time and memory. Legacy video selections migrate to Anime4K S. See [model provenance and licenses](FancyTool/Libraries/VideoSr/NOTICE.md).

Enhancement and interpolation use bounded queues so decoding, inference, encoding and muxing can process different frames concurrently. On Windows, NVIDIA encoding tasks prefer NVDEC. Common 8-bit SDR and 10-bit 4:2:0 PQ/HLG input can stay in GPU memory through CUDA color conversion, tone mapping, enhancement, RIFE and NVENC, using P010 hardware frames for HDR. Scene detection reads back flags, and previews are resized on the GPU before download. Audio, scheduling and muxing still use the CPU. Special filters, color formats and DirectML retain hybrid processing; failed hardware format negotiation restarts software decoding. GPU color conversion has rounding and sampling differences from zscale, so outputs are not pixel-identical. See the [GPU frame design](FancyTool/docs/adr/0011-gpu-resident-video-frames.md) and [RTX 5070 Ti measurements](FancyTool/docs/video-cuda-pipeline-2026-10-17.md).

The existing enhancement and RIFE models process SDR images. HDR inputs are tone-mapped before inference and expanded to a 1000-nit HDR target when requested. Inverse tone mapping can expand highlights but cannot guarantee recovery of detail already lost in SDR. See the [design record](FancyTool/docs/adr/0005-model-storage-and-hdr-output.md) for algorithms and model storage behavior, and the [HDR GPU design](FancyTool/docs/adr/0012-hdr-cuda-video-pipeline.md) and [HDR measurements](FancyTool/docs/video-hdr-cuda-2026-10-17.md) for GPU behavior and limits.

### 🎵 Audio Transcoding

Audio transcoding also runs FFmpeg in-process with batch conversion, writing tags and cover art through: lossless output covers FLAC / ALAC / WAV / AIFF (optional bit depth, Auto infers 16/24/32-bit or float from the source), lossy output covers MP3 / AAC / OGG / Opus / WMA / AC3 / MP2. Sample rate can follow the source and is aligned to each encoder's supported table (MP3 caps at 48 kHz, Opus only 8/12/16/24/48 kHz, DSD sources default to 176.4 kHz). A built-in DSP upsampler restores high frequencies and raises the sample rate of 44.1/48 kHz mono/stereo PCM input; the multiplier sets the target rate, up to 192 kHz, available for lossless output only.

### ⌨️ Command Line (CLI)

The `fancy-tool` CLI shares `FancyTool.Core` with the desktop app. Its 18 groups and 56 commands cover text, files, images, media, communication, models and skill installation. Use `--help` for options and examples.

```powershell
fancy-tool --help                  # group index
fancy-tool video transcode -help   # options and examples for one command
fancy-tool file keygen --key-length 256 --key-type hex -o key-iv.json
fancy-tool file encrypt -i report.pdf --key-file key-iv.json --out-dir out
```

Progress goes to stderr and results to stdout, `--json` emits machine-readable output, and `-lang zh|en` switches the help language. Batch semantics (repeatable `-i`, `--out-dir`, per-file failure detail) match the GUI, and `file keygen` writes key files both sides can use.

MSIX registers a `fancy-tool.exe` alias. The Inno installer adds the `cli` directory to the current user’s PATH. On first launch you can skip setup or install skills for Claude Code, Cursor, Gemini CLI, Codex, GitHub Copilot CLI and Qoder. The optional extra or `--agents-md` updates only the managed section in `~/.qoder-cn/AGENTS.md`. To select one client, use `fancy-tool skill install --agent codex`. See the [CLI verification report](FancyTool/docs/cli-review-2026-12-26.md).

## 📊 Feature Matrix

| Category | Tool | Description | Algorithm / Implementation | Main Dependency |
| :--- | :--- | :--- | :--- | :--- |
| Comms | Serial Port Debug | COM port send/receive | `System.IO.Ports` | System.IO.Ports |
| Comms | TCP | Server, client and throughput testing | `TcpListener` / `Socket` | .NET BCL |
| Comms | UDP Communication | UDP send/receive + link test (bandwidth & packet loss) | `UdpClient` | .NET BCL |
| Symmetric | DES | DES cipher | DES | .NET System.Security.Cryptography |
| Symmetric | AES | AES cipher | AES | .NET System.Security.Cryptography |
| Symmetric | SM4 | SM4 national cipher | SM4 | BouncyCastle.Cryptography |
| Asymmetric | RSA | RSA cipher | RSA | .NET System.Security.Cryptography |
| Asymmetric | SM2 | SM2 national cipher | SM2 | BouncyCastle.Cryptography |
| Hash | MD5 | MD5 digest | MD5 | .NET System.Security.Cryptography |
| Hash | SHA | SHA-1/256/384/512 | SHA family | .NET System.Security.Cryptography |
| Hash | SM3 | SM3 national digest | SM3 | BouncyCastle.Cryptography |
| Encoding | Base64 | Text encode/decode | Base64 | .NET BCL |
| File | Folder Compare | Diff two directories | SHA-256 hash / music title | .NET BCL / ATL |
| File | Batch encryption | Encrypt and decrypt files | Streaming AES | .NET BCL |
| Image | Image ↔ Base64 | Conversion and preview | PNG and Base64 | .NET BCL / SkiaSharp |
| Image | Image conversion | Multiple formats and downscaling | Decode, resize, encode | SkiaSharp / FFmpeg / Windows HEIC |
| Image | Image Super-Resolution | AI image upscaling (2× / 4×, GPU accelerated) | RealESRGAN / ClearReality and more (ONNX inference) | ONNX Runtime / Windows ML |
| Media | Video Transcode | Batch video transcoding, concatenation (reorder + per-clip loop counts) & GIF export with HDR output, AI super-resolution and frame interpolation | FFmpeg filter graph + GPU-resident pipeline (NVDEC/NVENC) + SR/interpolation models | FFmpeg.AutoGen / ONNX Runtime |
| Media | Audio Transcode | Batch audio conversion with DSP upsampling (up to 192 kHz) | FFmpeg encoding + managed DSP upsampler | FFmpeg.AutoGen |
| CLI | `fancy-tool` | 18 groups and 56 commands | `FancyTool.Core` | .NET BCL / FFmpeg / Windows ML or ONNX Runtime |

## 🖼️ Screenshots

These screenshots show an earlier build. See the [desktop verification report](FancyTool/docs/fancy-review-2026-12-26.md) for current Home, batch and communication checks.

<img src="FancyTool/docs/img/en/1.png" width="50%"><img src="FancyTool/docs/img/en/2.png" width="50%">
<img src="FancyTool/docs/img/en/3.png" width="50%"><img src="FancyTool/docs/img/en/4.png" width="50%">
<img src="FancyTool/docs/img/en/5.png" width="50%"><img src="FancyTool/docs/img/en/6.png" width="50%">
<img src="FancyTool/docs/img/en/7.png" width="50%"><img src="FancyTool/docs/img/en/8.png" width="50%">
<img src="FancyTool/docs/img/en/9.png" width="50%"><img src="FancyTool/docs/img/en/10.png" width="50%">
<img src="FancyTool/docs/img/en/11.png" width="50%"><img src="FancyTool/docs/img/en/12.png" width="50%">
<img src="FancyTool/docs/img/en/13.png" width="50%"><img src="FancyTool/docs/img/en/14.png" width="50%">
<img src="FancyTool/docs/img/en/15.png" width="50%"><img src="FancyTool/docs/img/en/16.png" width="50%">


## 🧱 Architecture

- **Projects**: `FancyTool.Core` (algorithms, services, models, audio DSP, in-process FFmpeg, the CLI command catalog) + `FancyToolAva` (Avalonia UI and ViewModels) + `FancyTool.Cli` (the `fancy-tool` executable, referencing only Core). Core stays UI-free behind four seams — `IUiDispatcher`, `LocalizationRegistry.Provider`, PNG-byte previews and `ISuperResolutionPreferences` — so the interface and the command line share one implementation
- **UI**: Avalonia 12 desktop + FluentAvalonia 3.0 (FANavigationView / Frame / ContentDialog family); supports System / Light / Dark themes
- **MVVM**: `CommunityToolkit.Mvvm` with `[ObservableProperty]` / `[RelayCommand]` source generation
- **Dependency Injection**: `Microsoft.Extensions.DependencyInjection` container wires up services, ViewModels and algorithms (`AddSingleton` / `AddTransient` / `AddKeyedSingleton`) in `App.axaml.cs`
- **Navigation**: `NavigationFactory` implements `IFANavigationPageFactory`; `FAFrame.NavigateFromObject` jumps between pages; `IViewLifecycle` hooks fire on entry / exit
- `IViewStateService` restores pages on demand. On exit, `ApplicationHostService` captures open tools and preserves settings for pages you did not visit.
- `Serilog` uses the `Microsoft.Extensions.Logging` bridge and writes to the `logs` subdirectory of the application data folder.
- `Program.cs` returns a nonzero exit code for startup errors and can show a native error dialog on Windows.
- Standalone Windows builds default to self-contained NativeAOT. MSIX uses a managed app host with `FancyToolMsixBuild=true`. The self-contained managed CLI lives in the Windows `cli` subdirectory and ships separately on Linux.

## 🛠️ Build

### Prerequisites

- [.NET 11 SDK](https://dotnet.microsoft.com/) (no `global.json` is shipped; the highest installed SDK is used by default — pin 11.0.100 explicitly on CI)
- Windows 10 build 19041 or later is recommended. Inno and MSIX packages declare build 18362 as the minimum.
- Linux x64 (e.g. Ubuntu 22.04+; `.deb` runtime dependencies required)
- Visual Studio 2026 recommended

### Build from Source

Run these commands from the repository root. Fetch and verify the FFmpeg libraries first. A missing dependency triggers build error `FT1001`. Use `-Platform all` to prepare both platforms.

```powershell
pwsh -File ./FancyTool/Libraries/FFmpeg/fetch-ffmpeg.ps1 -Platform win
pwsh -File .\FancyTool\publish-win.ps1
```

Optional parameters:

```powershell
# Custom configuration and output directory
pwsh -File .\FancyTool\publish-win.ps1 -Configuration Debug -Output .\out\debug

# GUI only, skip the CLI publish
pwsh -File .\FancyTool\publish-win.ps1 -SkipCli
```

The default Windows release directory is `FancyTool/bin/Release/net11.0-windows10.0.19041.0/win-x64/publish`. Run `FancyToolAva.exe` or `cli/fancy-tool.exe`. Use `-Output` to set the publish directory and `-ArtifactsPath` to isolate build artifacts.

### Debug Run

For quick iteration outside the script, use the dotnet CLI directly:

```bash
dotnet run --project FancyTool/FancyToolAva.csproj -c Debug

# the command-line build
dotnet run --project FancyTool/FancyTool.Cli -c Debug -- video probe -i D:\video\sample.mkv
```

### Cross-Platform Distribution

- For Linux x64 run `pwsh -File FancyTool/Libraries/FFmpeg/fetch-ffmpeg.ps1 -Platform linux`, then `pwsh -File FancyTool/publish-linux-deb.ps1`. NativeAOT is the default on Linux. Pass `-Managed` when building on Windows. The `.deb` contains the desktop app only. For distribution, set `-Maintainer` or `FANCYTOOL_DEB_MAINTAINER` to `Name <email>`. Local builds without a contact retain the sample address and show a warning.
- Windows MSIX package: packaged through the `FancyToolAva.Msix` project (`FancyToolMsixBuild=true` uses the dedicated `bin/msix` / `obj/msix` output); the icon resampling script lives at `FancyToolAva.Msix/generate-msix-icons.ps1`. The manifest's second Application registers `cli\fancy-tool.exe` as the app execution alias `fancy-tool.exe`, so the command resolves on PATH after install. See [ADR 0009](FancyTool/docs/adr/0009-msix-entry-point-output-metadata.md) and [ADR 0021](FancyTool/docs/adr/0021-cli-project-core-extraction-and-skill-install.md)
- To publish the Linux CLI separately, run `dotnet publish FancyTool/FancyTool.Cli -c Release -r linux-x64 --self-contained true`.

> Managed Linux cross-packaging and package contents were checked. Native publishing, installation and desktop execution still require a Linux machine. See [package verification](FancyTool/docs/packaging-review-2026-12-26.md).

### Regression tests

From the repository root, run `pwsh -File FancyTool/_tools/DesktopSmokeTest/Test-Resources.ps1 -CheckChanges` to check translations and line endings in changed files. The [verification index](FancyTool/docs/fancy-review-2026-12-26.md) covers the desktop, native publishing, communications, media and CLI suites.

## 💖 Dependencies & Credits

### Third-Party Libraries

| Library | Purpose | License |
| :--- | :--- | :--- |
| [Avalonia](https://avaloniaui.net/) | Cross-platform UI framework | MIT |
| [Avalonia.Desktop](https://avaloniaui.net/) | Desktop runtime | MIT |
| [Avalonia.Fonts.Inter](https://avaloniaui.net/) | Inter font | MIT |
| [FluentAvaloniaUI](https://github.com/amwx/FluentAvalonia) | Fluent Design control library | MIT |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | MVVM source generator | MIT |
| [Microsoft.Extensions.DependencyInjection](https://learn.microsoft.com/dotnet/core/extensions/dependency-injection) | DI container | MIT |
| [Microsoft.Extensions.Logging](https://learn.microsoft.com/dotnet/core/extensions/logging) | Logging abstractions | MIT |
| [Serilog](https://serilog.net/) | Structured logging | Apache-2.0 |
| [Serilog.Extensions.Logging](https://github.com/serilog/serilog-extensions-logging) | Serilog ↔ MEL bridge | Apache-2.0 |
| [Serilog.Sinks.File](https://github.com/serilog/serilog-sinks-file) | File log sink | Apache-2.0 |
| [BouncyCastle.Cryptography](https://www.bouncycastle.org/csharp/) | SM2, SM3 and SM4 | MIT |
| [z440.atl.core](https://github.com/Zeugma440/atldotnet) | Audio metadata (music title extraction) | MIT |
| [System.IO.Ports](https://learn.microsoft.com/dotnet/api/system.io.ports) | Serial port communication | MIT |
| [Lang.Avalonia](https://github.com/avaloniaui/avalonia) | i18n runtime (`I18nManager` / `lan:I18n`) | MIT |
| [Lang.Avalonia.Json](https://github.com/avaloniaui/avalonia) | JSON i18n plugin (`i18n\*.json`) | MIT |
| [Avalonia.Skia](https://github.com/AvaloniaUI/Avalonia) | Skia renderer (transitive via Avalonia Desktop) | MIT |
| [SkiaSharp](https://github.com/mono/SkiaSharp) | Image processing & format conversion (directly drives ICO / PNG / JPEG / WebP / HEIF / GIF / BMP encoding) | MIT |
| [HarfBuzzSharp](https://github.com/harfbuzz/harfbuzz-sharp) | Text shaping (transitive via Avalonia Desktop) | MIT |
| [FFmpeg](https://ffmpeg.org/) | Video/audio transcoding (FFmpeg GPL shared libraries (pinned N-127579, compatible with the 9.0 binding ABI) bundled with the app, called in-process via FFmpeg.AutoGen; the binaries are not tracked — run `FancyTool/Libraries/FFmpeg/fetch-ffmpeg.ps1` before the first build, see `FancyTool/Libraries/FFmpeg/BUILD_INFO.md`) | GPL-3.0 |
| [FFmpeg.AutoGen](https://github.com/Ruslan-B/FFmpeg.AutoGen) | .NET bindings for the FFmpeg C API | MIT |
| [Packaging.Targets](https://github.com/qmfrederik/dotnet-packaging) | Linux `.deb` packaging (`CreateDeb` MSBuild target) | MIT |

## 📄 License

This project is licensed under the [GPL-3.0 License](LICENSE).

The video transcode feature bundles FFmpeg GPL shared libraries (pinned N-127579, compatible with the 9.0 binding ABI; these include GPL components such as
libx264/libx265; placed next to the app executable, license text shipped as `Licenses/FFmpeg.txt`). Because of
this bundling, the repository license changed from MIT to GPL-3.0.
The six library binaries are not tracked (each exceeds GitHub's 100 MB limit); run
`pwsh -File FancyTool/Libraries/FFmpeg/fetch-ffmpeg.ps1` before the first build to fetch and verify them.
GPLv3 corresponding source: FFmpeg source ([commit 5cb9fcd211](https://github.com/FFmpeg/FFmpeg/commit/5cb9fcd211)) and the complete build scripts ([BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds), tag `autobuild-2026-10-16-13-04`). The full written offer ships at the top of `Licenses/FFmpeg.txt`; if a link goes down, request the source via the [repository issues](https://github.com/Johnwikix/LittleFancyToolAva/issues).

## 🗂️ Data Storage

Application data is stored at:

- Windows uses `%LocalAppData%\FancyTool\`. MSIX redirects this to the package’s LocalCache. Linux uses `fancy-tool` under `SpecialFolder.ApplicationData`, typically `~/.config/fancy-tool/`. Set `FANCYTOOL_DATA_DIRECTORY` for an isolated data directory.
- Files in `logs` roll daily and at a 50 MiB threshold, with up to 30 files retained.
- `preferences.json` stores app preferences and `view-states.json` stores tool settings. Fresh installations omit text tool inputs, keys and outgoing messages. Existing saved inputs retain their previous behavior. Enabling retention saves plain text locally. Disabling it clears saved inputs. Always export file encryption keys and IVs separately.
- If two windows change settings, an older snapshot cannot overwrite a newer save. Continue editing in the window that made the latest save.
- Choose a model directory in Settings. Migration checks the manifest and SHA-256 digest, preserves unrelated files and applies the change after saving. Image upscaling downloads the selected model on first use. RIFE models download on demand under `Interpolation`. Bundled video upscalers can be verified and installed offline under `VideoSr`.
  - Power users can override the mirror by setting the `HF_ENDPOINT` environment variable.
  - If you used an older build that stored `preferences.json` next to the executable, it is migrated to `%LocalAppData%\FancyTool\` on first launch.

---
