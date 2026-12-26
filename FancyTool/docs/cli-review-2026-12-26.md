# CLI 交付与数据完整性复核

2026-12-26，基线 `01ea385`。在 Windows x64 上，独立 CLI 调试版与托管自包含发布版各通过 107 项检查。另有 8 项文件别名和 CSV 写入保护检查通过，8.3 短文件名一项跳过。Linux x64 自包含 CLI 已交叉发布并检查文件，尚未在 Linux 上运行。MSIX、Inno 和 Debian 分发见[打包复核报告](packaging-review-2026-12-26.md)。

## 问题与处理

| 优先级 | 基线触发条件与影响 | 修改位置和行为 |
| --- | --- | --- |
| 高 | 哈希写入已有 `-o` 目标会直接覆盖，错误解密可能删除用户原文件。RSA 旧的固定 `.tmp` 文件名还会碰到同名文件 | `CliContext`、`CliBatch` 和相关 Core 服务在目标目录保留独占临时路径，处理完成并关闭文件后再提交。显式输出默认拒绝覆盖，`--force` 仍检查输入与输出。自动命名遇到重名避让 |
| 高 | 静默加密会丢失自动生成的密钥，显式密钥可能出现在回执中，批量部分失败后不易定位已完成文件 | `FileCommands`、`CryptoCommands` 和 `CliBatch` 仅将自动生成的密钥或 IV 放进加密回执。静默模式需要生成材料时要求 `--json`。批处理保留成功项、失败项及原因，取消时返回已经完成的项目 |
| 高 | 密钥对第二个文件不可写时，第一个文件已被替换。带有旧标记的个人技能文档可能被直接覆盖或卸载 | `AsymmetricCommands` 将同名密钥对的提交串行化，第二步失败时尝试还原第一步。`SkillInstaller` 校验内容摘要和受管片段，逐个目标返回结果，保留修改过的正文和同目录个人文件 |
| 高 | `--stdin` 输入的二进制哈希与文件哈希不一致，Base64 需要整文件和多份字符串 | `CryptoCommands` 和 `Base64Commands` 按字节流处理，分块时保留边界状态。末块格式错误会阻止文件提交。流式 JSON 在晚期失败时闭合已有对象，附加失败信息 |
| 中 | 无效选项、缺值、冲突输入、非法布尔值或非有限数值会被忽略。负增益被当成选项。图像 Base64 还原走预览而缩小 | `Program`、`CliArgs`、`CommandCatalog` 与命令处理器按同一目录处理参数和帮助。图像还原调用原尺寸 PNG 路径，显式超分只准备所选模型 |
| 中 | 递归批处理会重扫输出目录，文件夹对比不能区分读取错误。设置写入可能覆盖桌面端变更 | `BatchFileScanner` 允许调用方排除输出子树并接收错误，文件批处理排除密钥文件。对比返回 `CompareState.Error` 和非零退出码。`CliPreferences` 在提交前使用共享 `StateFileLock` 复核原内容 |
| 中 | IPv6 UDP 环回失败，TCP 服务端可能在客户端接入前发送，联测失败仍显示成功 | `NetworkCommands` 配合通信服务校验地址及选项，等待连接、发送并报告超时或失败，结束时解除事件订阅并停止会话 |

首轮 [before.log](../../.qa/cli-review-2026-12-26/before.log) 记录 54 项针对性检查，其中 49 项未通过。多条检查会命中同一根因，也有依赖前置文件的连带失败。后续扩展到 107 项，不能用两次的条目数相减来估算缺陷数。

### 调用约定

- 实际目录包含 18 个命令组、56 个子命令。`fancy-tool --help`、`fancy-tool help hash sha256` 和 `fancy-tool skill print --lang en` 共用目录。技能目标为 Claude Code、Cursor、Gemini CLI、Codex、GitHub Copilot CLI、Qoder。
- 退出码 `0` 表示成功，`1` 表示操作失败或批次含失败项，`2` 表示用法错误，`3` 表示 MSIX 许可门禁拒绝，`130` 表示用户取消。网络事件按行输出 JSON，批处理应同时检查退出码与各项结果。
- 同批次提供多个输入或提供目录时使用 `--out-dir`。自动命名即使遇到并发文件创建也不会强制替换。明确要求覆盖单个输出才使用 `-o ... --force`。已提交的结果逐文件保留，整批没有事务回滚。
- `file keygen` 生成的 JSON 以及完整自动生成密钥和 IV 的 `file encrypt --json` 回执可作为 `--key-file`。回执包含敏感材料，需妥善保管。显式传入部分材料时，调用方需自行保留该部分。
- `skill uninstall` 不会递归删除个人技能目录。已编辑、内容不明或标记冲突的文件会保留并报告。`skill install --force` 可显式替换单个技能正文，损坏的 `AGENTS.md` 片段仍保留。

## 同一文件的路径别名

在测试目录让 `alias` 联接到 `source`。修复前，文本命令读取 `source/probe.bin` 后关闭句柄，再用 `-o alias/probe.bin --force` 提交时，[原文件被替换](../../.qa/cli-review-2026-12-26/alias-aes-before.json)。同样的路径交给 [`file compare --csv`](../../.qa/cli-review-2026-12-26/alias-csv-before.json) 也会覆盖参与比较的文件。单靠字符串正规化无法识别这类别名。哈希命令因保持了读句柄而[恰好被拒绝](../../.qa/cli-review-2026-12-26/alias-baseline.json)，不能用该行为推断其他命令也安全。

`AtomicOutputFile.EnsureDifferentPaths` 通过 `FilePathIdentity` 检查已有文件。Windows 通过[只查询元数据的句柄](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-createfilew)比较[卷序列号和文件 ID](https://learn.microsoft.com/en-us/windows/win32/api/winbase/ns-winbase-file_id_info)。Linux 按 [statx](https://man7.org/linux/man-pages/man2/statx.2.html) 和[内核结构布局](https://raw.githubusercontent.com/torvalds/linux/master/include/uapi/linux/stat.h)比较设备号与 inode。文件系统无法提供标识时逐级检查链接。CSV 还会检查路径实际所属的目录，比较开始时尚不存在的输出仅允许新增。

[Windows 专项实测](../../.qa/cli-review-2026-12-26/paths-probe.log)覆盖联接父目录作为输入和输出、异名硬链接、卷 GUID 别名、扩展路径、不同文件合法覆盖、CSV 双侧源保护和目录外替换。本机测试卷没有可用的 8.3 短名，未启用该系统功能。未在 Linux 或网络卷实测。检查和提交之间仍存在路径被外部进程再次修改的时间窗口。

## 复现构建和测试

从仓库根目录执行 PowerShell 7。测试使用独立目录和环回地址。先按仓库约定准备 Windows 与 Linux 的 FFmpeg shared 库。每次运行选择新目录，避免重复使用用户配置、密钥或旧包。下列 `NuGetAudit=false` 只用于此次依赖已缓存的本地验证，未执行联网依赖审计。

```powershell
$qa = Join-Path $PWD ('.qa/cli-replay-' + [Guid]::NewGuid().ToString('N'))
$env:FANCYTOOL_DATA_DIRECTORY = Join-Path $qa 'data'
$env:FANCYTOOL_SKILL_HOME = Join-Path $qa 'home'
$env:NUGET_SCRATCH = Join-Path $qa 'nuget-scratch'
$cli = 'FancyTool/FancyTool.Cli/FancyTool.Cli.csproj'
$test = 'FancyTool/_tools/CliSmokeTest/CliSmokeTest.csproj'
$common = @('--disable-build-servers', '-p:NuGetAudit=false')

dotnet build $cli -c Debug @common --artifacts-path "$qa/build"
dotnet build $test @common --artifacts-path "$qa/test"
foreach ($rid in @('win-x64', 'linux-x64')) {
    dotnet publish $cli -c Release -r $rid @common --artifacts-path "$qa/$rid" `
        -p:PublishSelfContained=true -p:PublishAot=false -p:FancyToolMsixBuild=false
    if ($LASTEXITCODE) { throw "发布失败 $rid" }
}
$tester = "$qa/test/bin/CliSmokeTest/debug/CliSmokeTest.exe"
$debug = "$qa/build/bin/FancyTool.Cli/debug_win-x64/fancy-tool.exe"
$release = "$qa/win-x64/publish/FancyTool.Cli/release_win-x64/fancy-tool.exe"
& $tester $debug "$qa/debug-run"
if ($LASTEXITCODE) { throw '调试版测试失败' }
& $tester $release "$qa/release-run"
if ($LASTEXITCODE) { throw '发布版测试失败' }
pwsh -NoProfile -File FancyTool/_tools/CliSmokeTest/Test-OutputAliases.ps1 `
    -Cli $release -WorkDirectory "$qa/aliases"
pwsh -NoProfile -File FancyTool/_tools/CliSmokeTest/Measure-Base64.ps1 `
    -Cli $debug -OutputDirectory "$qa/measure"
```

Linux 输出入口为 `$qa/linux-x64/publish/FancyTool.Cli/release_linux-x64/fancy-tool`，须连同同目录依赖分发。从 Windows 传送时检查执行权限。既有 Linux `.deb` 只安装桌面应用。

| 范围 | 结果与原始记录 |
| --- | --- |
| Windows Debug | [构建](../../.qa/cli-review-2026-12-26/paths-debug.log) 0 警告 0 错误，[107 项通过](../../.qa/cli-review-2026-12-26/paths-debug-run.log) |
| Windows 自包含 Release | [发布](../../.qa/cli-review-2026-12-26/paths-win.log)成功，[107 项通过](../../.qa/cli-review-2026-12-26/paths-release-run.log)。含实际 FFmpeg 转码、探测与拼接，IPv4/IPv6 UDP、TCP 和两种链路联测环回，密钥对并发提交、设置写锁、部分失败、已有文件保留、取消及临时文件清理 |
| 图像 | 常规回归验证九种输出。另在本机逐个执行 `image convert -i input.png -o out.<扩展名>` 及 `image convert -i out.<扩展名> -o readback.png`，[十种格式探测](../../.qa/cli-review-2026-12-26/format-probe.json)含 HEIC。HEIC 受 Windows 编码器能力限制 |
| 旧版技能 | 旧版中英文 Qoder 技能与受管片段分别切换语言、升级、卸载，结果见 [legacy-upgrade.json](../../.qa/cli-review-2026-12-26/legacy-upgrade.json)。当前回归另测编辑冲突、无效 UTF-8、重复标记和其他文件保留 |
| Linux 自包含 Release | [发布成功](../../.qa/cli-review-2026-12-26/paths-linux.log)，[入口为 x64 ELF](../../.qa/cli-review-2026-12-26/linux-cli-elf.json)。[修复前清单](../../.qa/cli-review-2026-12-26/payload-before.json)缺少 Linux Skia 原生库和 Windows CLI 的 Windows ML 许可文件，[修复后清单](../../.qa/cli-review-2026-12-26/payload-after.json)显示两端均有对应 Skia 库、六个 FFmpeg shared 库、十份内置模型及两种语言资源 |

## 当日合并后复验

基于 [源码副本清单](../../.qa/rel-1226-c4e2/files.csv) 重跑上文的 Release 发布、烟测和文件别名脚本。依赖只从本机 NuGet 缓存还原。调试版、十种格式探测和峰值工作集沿用前一轮记录。

- [Windows x64 发布](../../.qa/rel-1226-c4e2/win-x64.log)成功，[107 项全部通过](../../.qa/rel-1226-c4e2/release-run.log)。沙箱[首次拒绝创建硬链接](../../.qa/rel-1226-c4e2/aliases.log)，获准后在新的隔离目录[复测 8 项通过](../../.qa/rel-1226-c4e2/aliases2.log)。该卷未提供 8.3 短名，仍跳过这一项。
- [Linux x64 交叉发布](../../.qa/rel-1226-c4e2/linux-x64.log)成功。[两端的文件检查](../../.qa/rel-1226-c4e2/cli-payload.json)确认 Windows x64 PE、Linux x64 ELF、各自的 CoreCLR、Skia、ONNX、十份模型、许可和中英文资源。各平台六份 FFmpeg 库逐一与源目录的 SHA-256 匹配。Linux 未实机运行。

## Base64 文件峰值工作集

在 [Windows 10.0.26300、i5-13600KF、SDK 11.0.101](../../.qa/cli-review-2026-12-26/perf-env.json) 上分别运行基线和修复版 Debug win-x64。显卡为 RTX 5070 Ti，驱动 32.0.16.1714，此场景不调用 GPU。每轮使用 33,554,433 字节的零填充文件，执行 `base64 encode` 和 `base64 decode`，输出文件每轮新建，校验解码结果 SHA-256。用上述测量脚本分别指向两个版本，均运行三轮。

| 操作 | [基线](../../.qa/cli-review-2026-12-26/perf-before.json) | [流式处理](../../.qa/cli-review-2026-12-26/perf-after.json) |
| --- | ---: | ---: |
| 编码 | 150.6–150.8 MiB | 32.2–32.5 MiB |
| 解码 | 490.8–500.0 MiB | 32.7–34.0 MiB |

测量边界为 CLI 进程启动至退出，包括文件读写，每 10 ms 读取一次 `PeakWorkingSet64`。末次读取至退出间的峰值可能漏采。该指标包含原生库和运行时驻留内存，不能推算托管分配量或其他命令的吞吐。

## 仍需验证

- 取消测试向已构建 CLI 的 `Program.RunAsync` 传入取消令牌，等到实际文件写入开始后取消，验证退出码与旧文件保留。未向桌面控制台广播 Ctrl+C。
- 未执行 Linux 真机、实体串口、外部网络、在线大模型下载或各 GPU/NPU 全矩阵。实际运行的网络测试仅用本机环回。
- 文本加解密命令仍需读取整段文本。大文件请使用文件模式。本文的峰值工作集实测只覆盖 Base64 文件往返。
- 两个密钥文件分两步提交，第二步失败可回滚第一步。突然断电或进程在两次提交之间被强制终止仍需人工检查密钥对。
- 清理了本轮可重建产物，保留[原始日志与采样](../../.qa/cli-review-2026-12-26/)。这是本机忽略目录，其他检出需按上面的命令重新生成。
