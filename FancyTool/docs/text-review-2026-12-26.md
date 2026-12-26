# 文本工具评审与验证

日期为 2026-12-26。范围包括桌面文本 Base64、摘要、对称与非对称工具。参照版本为 `01ea3854`。未改变密文格式、密钥导入导出格式、填充约定或算法库。

## 主要问题与修复

| 级别 | 触发与影响 | 修复位置与行为 |
| --- | --- | --- |
| 高 | 920 × 640 下对称页参数占满左栏，输入区与加密按钮落到窗口外。长串粘贴还会先在 UI 线程排版。 | `Views/Controls/SymmetricCipherView.axaml` 把参数放在上方。四个文本页共用 `TextToolEditor`，在 `PastingFromClipboard` 阶段处理选区。 |
| 高 | 计算同步占用 UI，或在输入、密钥和算法变化后回写旧结果。退出期间后台工作可能继续触发通知。 | `TextToolViewModelBase` 在 UI 线程取得不可变输入，后台调用既有库，按编辑版本发布。停止后拒绝新工作、抑制迟到结果，通过 `UiOperationTracker` 等待实际调用结束。 |
| 高 | 更改生成长度、恢复选项时可能重写手填 Key/IV。切换算法或语言时下拉框可能显示空选。 | `AlgorithmToolViewModelBase` 按算法保留独立状态。`TextToolComboBox` 在空选后重读当前绑定。生成长度只控制生成操作，导入密钥的实际长度由平台库识别。对称页只初始化空白配置，非对称页需显式生成。 |
| 中 | 二进制 Base64 解码成替代字符后覆盖原文。摘要参数变化后仍显示上次结果。 | `Base64Encryption` 严格校验 UTF-8，失败时保留两侧原文。`HashEncryptionViewModel` 在编辑或参数变更后清除只读旧摘要，并过滤损坏存档中的异常长度。 |

超过 4,096 个 UTF-16 代码单元的正文转为预览，首尾各最多 256 个单元。可复制全文、粘贴替换全文或清空后继续编辑。运算与页面状态捕获始终读取完整文本，落盘沿用全局隐私偏好和状态文件容量限制。Base64 临时字节缓冲在 512 字节内使用栈，至 4 MiB 使用共享池，更长按实际容量申请，使用后清空。超长文本的结果字符串仍占用内存。

## 验证

在 Windows 11 专业版 10.0.26300 x64、i5-13600KF（14 核 20 线程）、RTX 5070 Ti（驱动 32.0.16.1714）上使用 SDK 11.0.101、运行时 11.0.1、Release 托管构建。证据位于本机忽略目录 `.qa/text-review-2026-12-26/`，环境见 `environment.txt` 和 `hardware.json`。

- `_tools/DesktopSmokeTest/TextToolCases.cs` 的 7 个用例覆盖空输入、无效数据、重试、粘贴边界、超过 150 万个字符的文本往返、真实算法互操作、选项恢复及在途编辑/退出。阻塞替身只用于控制线程时序。
- 隔离工程 `probe/` 另用 Avalonia 12.1.1 和 Avalonia.Headless 12.1.0 实例化四个视图，检查中英切换、原生选择区、负索引、清空、复制、替换和完整内容。三轮各 11/11 通过，见 `probe-final-1.log` 至 `probe-final-3.log`。
- 单靠绑定预览仍会触发原生排版。前期单次诊断中，粘贴 100,000 个 ASCII 字符时 `TextBox.Paste()` 同步调用耗时约 6,945 ms，隐藏输入框仍持有全文，见 `probe-clipboard2.log`。提前处理粘贴后，三轮同场景同步调用为 0.30、0.44、0.43 ms，隐藏框长度均为 0。该边界仅包含无头内存剪贴板到方法返回，不含系统剪贴板、异步等待、后续渲染或显示器刷新。
- 桌面可视检查另走 `DesktopSmokeTest --ui`。无头测试没有访问系统剪贴板。真实跨应用粘贴、输入法、Linux 桌面和 NativeAOT 的时延仍需实机验证。

## 单次调用的托管分配

对固定 ASCII 文本预热后，在同一线程用 `GC.GetAllocatedBytesForCurrentThread()` 计量，表中为三轮中位数，四舍五入到字节。32 字符每轮 50,000 次，1,048,576 字符每轮 12 次。解码输入在计量前由对应原文编码。旧版见 `baseline-replay.log`，更新后见 `desktop-perf-text.log`。这里不含 UI、线程调度、原生分配和进程峰值。

| 操作 | 32 字符旧版 | 32 字符更新后 | 1,048,576 字符旧版 | 1,048,576 字符更新后 |
| --- | ---: | ---: | ---: | ---: |
| Base64 编码 | 168 | 112 | 3,844,832 | 2,796,232 |
| Base64 解码 | 144 | 88 | 3,145,776 | 2,097,176 |
| MD5 输出 16 个大写字符 | 1,136 | 112 | 1,049,717 | 1,048,656 |
| SHA-256 小写输出 | 1,824 | 208 | 1,050,405 | 1,048,752 |

## 复现

在仓库根目录运行。后两条使用本机保留的试验源码和参照版本快照，首次构建按项目说明准备 FFmpeg 共享库。

```powershell
$qa = [System.IO.Path]::GetFullPath('.qa/text-review-2026-12-26')
$env:FANCYTOOL_DATA_DIRECTORY = Join-Path $qa 'data'
$build = @('-c', 'Release', '--artifacts-path', "$qa/artifacts", '--disable-build-servers', '-p:NuGetAudit=false', '-p:BuildInParallel=false')
dotnet run --project FancyTool/_tools/DesktopSmokeTest @build -- "$qa/data/desktop"
dotnet run --project FancyTool/_tools/DesktopSmokeTest @build -- "$qa/data/desktop" --perf-text
dotnet run --project FancyTool/_tools/DesktopSmokeTest @build -- "$qa/data/desktop" --ui
dotnet run --project "$qa/probe" @build
dotnet run --project "$qa/baseline-source" @build
```
