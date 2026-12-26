# 通信模块审查与验证记录

2026-12-26。审查基线为 `01ea3854b907d2df96dd41a642672a37f2f52809`。覆盖串口、TCP、UDP、链路测试、共享终端视图、日志与上述模块的两套烟测。设计与兼容性决策见 [ADR 0027](adr/0027-communication-lifecycle-and-buffers.md)。

## 结论

原有网络烟测 45 项和链路烟测 17 项在基线全部通过。加入首批回归用例后，网络组 57 项中 13 项失败，链路与终端组 37 项中 16 项失败。多个断言可以指向同一缺陷。首阶段修复后完整运行三轮，网络组每轮通过 65 项，链路与终端组每轮通过 78 项。

本次验证使用进程内真实套接字和无头页面。后续桌面交互调整与追加测试见下文。实体串口、远端网络、桌面 GPU 绘制和分发包仍有未验证区域，不能据此判定所有商业部署场景均已通过。

## 主要问题与处理

下表按影响程度列出可复现的问题，路径相对 `FancyTool/`。首批失败来自基线。追加测试中的快速重启、串口分段、广播背压和多会话内存问题复现于修复过程中的版本，单独标出。

| 级别 | 触发与影响 | 修复位置与行为 | 回归入口 |
| --- | --- | --- | --- |
| 高 | TCP 断开后立即重连，旧读取任务清理新连接。待处理的 UI 添加也可能让已停服务再次显示客户端。踢出时曾有两次离开事件。 | `FancyTool.Core/Services/TcpServerService.cs` 的 `BeginRun`、`RemovePeer` 与接入循环按运行和客户端身份判定归属。 | `Tcp.ReconnectRetainsNewClient`、`Tcp.NoLateClientAddedAfterStop`、`Tcp.KickRaisesClientDisconnected` |
| 高 | 输入无法解析的 UDP 目标后仍发给本机。IPv6 环回又因套接字地址族不匹配失败。 | `BindEndpoint.RequireAddress`、`UdpService.StartAsync/SendAsync` 严格校验，按本地地址族建套接字。 | `Udp.NoInvalidHostRedirect`、`Udp.IPv6Loopback` |
| 高 | 发送端与另一来源交错发送数据、重复包和 FIN。基线误计 8 个包并把回执发给另一来源。 | `UdpLinkTestService.RunReceiverAsync` 限定对端，检查格式和序号，固定 FIN 收尾期限。相同输入应计 3 包共 768 字节，声明 4 包，丢失 1 包。 | `Udp.FilterDuplicateAndForeignDatagrams`、`Udp.AckOnlySessionPeer`、`Udp.FinTailDeadline` |
| 高 | 保存 8,192 行日志时立即清空。基线写到第 166 行抛出集合修改异常，目录路径错误也会逃逸到调用方。 | `Utils/LogFileHelper.cs` 在 UI 截取快照并在后台原子提交。已确认的写入完成后才退出，尚未确认的路径不再写入。 | `Terminal.LiveLogSaveSnapshot`、`Terminal.SaveErrorHandled`、`Terminal.ExitWaitsForSaveAndLink` |
| 高 | 连接中无法停止且目标仍可编辑。已释放的服务可重新启动，重复释放同一个会话两次。 | `TerminalSessionViewModelBase.StartConnectionCoreAsync`、三页启动与停止命令、`SessionHub`、`SerialPortHub` 检查资源状态并跟踪退出。 | `Terminal.CanStopAndFreezeDuringStart`、`Terminal.ShutdownStopsAllTransports`、`Hub.DisposeDuringCreate` |
| 高 | 持续输入 256 KiB 且空闲分帧间隔为 10 秒，原实现 2 秒内无帧可见，持续不断流会继续累积。接收队列还可挤爆行数上限。 | `TerminalFrameBuffer.Append` 按空闲或 64 KiB 交付。`LogBuffer.TrimPending/RemoveOldest` 同时控制行数和字符数，超限显示累计移除量。 | `Tcp.ContinuousStreamBounded`、`Tcp.ContinuousStreamOrder`、`Terminal.CharacterLimit` |
| 中 | 200 ms 轮询第一间隔实测 420 ms，启动后编辑文本会改变已经运行的内容。TCP 没有客户端时还会误耗次数。 | `TerminalSessionViewModelBase.PollAsync` 使用单调时钟，发送前取快照，实际成功才计数。手动发送也统一按钮和命令守卫。 | `Terminal.PollSnapshot`、`Terminal.TcpPollCountsActualWrites`、`Terminal.ManualSendGuard` |
| 中 | TCP 限速为每秒 4,096 字节、时长 1 秒时首块就写入 65,536 字节并超时。UDP 等待回执时取消却返回已完成。 | `TcpLinkTestService.RunSenderAsync` 限定首块和截止时间，按实际写入计数。两种传输由 `LinkTestLifetime` 等待底层任务结束。 | `Tcp.RateLimitHonorsDuration`、`Udp.StopWhileAwaitingAck`、`Tcp.StopWhileAwaitingEof` |
| 中 | 清空后属性通知来自工作线程，界面行数不能及时更新。 | `LogBuffer.Clear/Flush`、`TerminalPageViewModelBase.OnLogPropertyChanged` 在 UI 线程更新集合与展示计数。 | `Terminal.ClearNotifiesOnUi`、`Terminal.LogCountUpdates` |

追加验证发现并修复以下问题。

- `Tcp.RepeatedStartStopStart` 连续 100 次启动、停止、重启。中间版本的旧绑定操作晚于下一次启动，导致新监听失败。现在绑定前在同一临界区检验本次启动身份。
- `Tcp.BroadcastNotBlockedBySlowPeer` 先让一台本机客户端停止读取，分块写至观察到真实背压，再触发广播。另一客户端原先在 2 秒内收不到首字节。现在按连接独立写入，并可取消尚未完成的广播。该测试不依赖固定的操作系统发送缓冲大小。
- `SerialProbe` 只替换驱动边界，用实际串口页面和命令模拟打开延迟。设置 1 秒超时后，中间版本等待 2.2 秒仍未恢复。另将“通信”在第一个字节后切分，UTF-8 和 GB18030 都出现乱码。现在超时先恢复界面，继续跟踪原任务，退出等待实际返回。流式解码器按连接或会话保存跨段状态。
- 旧扁平存档和包含空条目、重复标识的会话列表经真实页面恢复。重复标识的首个有效会话保留原标识，其余生成新标识。空载荷、切换到非活动会话后发送全部、未读与合并日志、实时语言切换、踢出定点轮询客户端均走实际绑定验证。

## 测量条件

Windows 11 专业版 10.0.26300 x64，Intel Core i5-13600KF，14 核 20 逻辑处理器，NVIDIA GeForce RTX 5070 Ti 驱动 32.0.16.1714，.NET SDK 11.0.101，Release 托管构建。测量没有使用 GPU。Avalonia 桌面应用装载共享样式与三页真实 XAML，使用 `Avalonia.Headless` 12.1.0，不显示桌面窗口。

### 日志热路径

对基线和本次工作区中实际的 `LogBuffer`、`LogEntry` 和 `LogKind` 源码分别编译。每种场景先预热 2 轮，再各测 10 轮。固定单线程，循环调用 `Enqueue` 和 `Flush`，每批读取最后 32 行时间戳。表内分配量来自 `GC.GetAllocatedBytesForCurrentThread`，耗时取中位数。复用输入字符串，排除逐行构造报文、网络收发、解码、UI 布局和渲染。

| 场景 | 刷新后行数，基线 → 当前 | 每轮线程分配字节，基线 → 当前 | 中位耗时毫秒，基线 → 当前 |
| --- | ---: | ---: | ---: |
| 96 字符，80 批，每批 500 行 | 20,000 → 20,000 | 15,108,976 → 2,746,384 | 23.716 → 4.953 |
| 96 字符，一批 100,000 行 | 100,000 → 20,000 | 40,196,520 → 5,850,824 | 38.429 → 6.485 |
| 12,287 字符，20 批，每批 500 行 | 10,000 → 682 | 3,880,248 → 613,328 | 1.565 → 1.621 |

后两组保留行数有变化，适合检查淘汰逻辑。长文本组耗时未改善。并发构建等系统负载会影响计时，不能把局部耗时换算成界面帧率或端到端吞吐。

### 128 路会话的保留量

每轮通过 `UdpViewModel` 恢复 128 路会话，各自在 `127.0.0.1` 独立绑定端口并收到一个实际数据报。随后停止界面节拍、清空日志，向各路实际日志中写入 512 行独立字符串，每行 1,024 字符，同时触发合并日志。手动刷完后比较 `GC.GetTotalMemory(true)` 相对写入前的差值。每轮使用独立进程，各取 3 轮中位数，退出时校验所有服务停止。

| 日志策略 | 会话显示行合计 | 会话正文字符合计 | 合并正文字符 | 托管内存增量中位字节 |
| --- | ---: | ---: | ---: | ---: |
| 本次修复中间版本，仅各路独立限额 | 65,536 | 67,108,864 | 8,388,339 | 157,472,616 |
| 同页后台共享配额 | 8,640 | 8,847,360 | 8,388,339 | 36,008,320 |

前一行来自本次开发中的对照版本，基线提交没有这一组测量。该差值反映强制回收后的托管保留量，未测量峰值、进程工作集、内核套接字缓冲或每秒 128 路满载收包能力。两组差别主要来自更早淘汰后台旧行。每路仍会保留完整末行，单个过长文本可超过该路字符预算。

## 复现与证据

在已准备好仓库原生依赖和 NuGet 缓存的 Windows x64 开发环境中，从仓库根目录运行。首次使用 `dotnet run` 编译并执行，各自再启动同一产物两轮。`NuGetAudit=false` 仅用于离线验证，依赖审计不在本组结果内。

```powershell
$qa = [IO.Path]::GetFullPath('.qa/comms-review-2026-12-26')
$env:FANCYTOOL_DATA_DIRECTORY = Join-Path $qa 'data'
$env:TMP = $env:TEMP = Join-Path $qa 'temp'
$env:NUGET_SCRATCH = Join-Path $qa 'nuget-tmp'
[void][IO.Directory]::CreateDirectory($env:TEMP)
[void][IO.Directory]::CreateDirectory($env:NUGET_SCRATCH)
foreach ($suite in 'NetworkSessionSmokeTest','LinkTestSmokeTest') {
    $tag = if ($suite -eq 'NetworkSessionSmokeTest') { 'final' } else { 'release' }
    dotnet run --project "FancyTool/_tools/$suite" -c Release --artifacts-path "$qa/artifacts" --disable-build-servers -p:NuGetAudit=false -p:BuildInParallel=false *>&1 | Tee-Object "$qa/$suite-$tag.log"
    if ($LASTEXITCODE) { throw "$suite 首轮失败" }
    foreach ($run in 2..3) {
        & "$qa/artifacts/bin/$suite/release_win-x64/$suite.exe" *>&1 | Tee-Object "$qa/$suite-$tag-$run.log"
        if ($LASTEXITCODE) { throw "$suite 第 $run 轮失败" }
    }
}
pwsh -NoProfile -File FancyTool/_tools/LinkTestSmokeTest/Measure-LogBuffer.ps1 -RunName comms-review-2026-12-26
```

基准脚本用 `git show` 提取基线源码，不切换工作区分支。复跑时可以换用新的目录名和对应的 `-RunName` 以保留现有结果。原始证据在本机被 Git 忽略的 `.qa/comms-review-2026-12-26/`。

| 文件 | 用途 |
| --- | --- |
| `environment.txt`、`hardware.json` | SDK、系统、CPU 与显示驱动 |
| `*-baseline.log`、`*-fail.log` | 原烟测与首批新增失败 |
| `NetworkSessionSmokeTest-step4.log`、`NetworkSessionSmokeTest-broadcast-pressure.log`、`LinkTestSmokeTest-serial-before.log` | 快速重启、流式解码、背压与模拟驱动的追加复现 |
| `NetworkSessionSmokeTest-final*.log`、`LinkTestSmokeTest-release*.log` | 最终两组各 3 轮结果 |
| `LinkTestSmokeTest-stress-before*.log`、`LinkTestSmokeTest-stress-after*.log`、`stress-before/` | 多会话策略各 3 轮结果及对照源码快照 |
| `log-bench-before.csv`、`log-bench-after.csv` | 日志场景逐轮数据 |
| `checks.txt`、`paths.txt`、`check.ps1` | 本次改动的行尾、空白检查及 244 个通信资源键在中英文文件中的静态核对 |

## 桌面通信交互与布局补测

本节使用相同开发机与 SDK，额外启用 Avalonia.Headless 的 Skia 绘制和 Inter 字体。将真实页面放入无头窗口，内容区按 852×552 深色和 1020×772 浅色两组尺寸检查，中英文分别运行。用控件相对视图和各级裁切区域的坐标验证主要操作是否完整可见，另保存截图供复核。尺寸为测试窗口内容区，不包含主窗口导航栏。下列结论限于这两组设置。

| 触发条件与证据 | 处理及验证 |
| --- | --- |
| 旧界面 20 个场景有 9 个失败，包括英文窄窗口的链路测试启停按钮、宽窗口的串口关闭会话按钮部分超出可见区域。 | 三页共用 `TerminalWorkspace` 和 `TerminalSendOptions`，TCP、UDP 共用 `LinkTestWorkspace`。配置区独立滚动，主要按钮保留在滚动区外。原有 20 项与展开配置、负索引、运行状态等新增场景合计 40 项通过。 |
| 进入链路模式后继续追加日志，返回调试页时跟随模式停留在纵向偏移 5265，末尾已为 7965。 | `TerminalWorkspace` 恢复可见时请求 `LogBufferView` 在布局后滚动，仍检查手动暂停状态。覆盖初始跟随、暂停时追加、暂停后隐藏再返回、恢复、跟随时隐藏再返回。 |
| 开始测试会停止同页所有运行中或正在连接的调试会话。发送全部与定时发送采用不同的目标和文本规则。 | 在开始按钮上方显示停止会话提示。对发送全部及定时发送同时提供工具提示和辅助功能说明。实际 UDP 会话定时发送至本机接收端，随后在同一本地端口启动链路接收，核对警告消失、启停状态、切回调试时释放测试。中英文切换时刷新按钮、说明与状态栏，已写入日志保留原文。 |
| TCP 服务端选中单个客户端后需要在保持两个连接的前提下恢复广播。 | `ClearClientSelectionCommand` 清空选择并更新两项命令的可用性。通过实际列表绑定与两个环回客户端的可读字节数核验广播，再次选中后验证踢出只停止指定目标的定时发送。已经启动的定时发送保留原目标，变更需重新启动。 |

界面调整后追加运行网络组 65 项、链路与终端组 79 项，均通过。布局 40 项与链路及终端 79 项各复跑一次也通过。原始证据位于本机 `.qa/communication-layout-2026-12-26/`。复现时请使用新的目录名，避免覆盖已有证据。

```powershell
$qa = [IO.Path]::GetFullPath('.qa/communication-layout-2026-12-26-repeat')
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:FANCYTOOL_DATA_DIRECTORY = Join-Path $qa 'data'
$env:TMP = $env:TEMP = Join-Path $qa 'temp'
$env:NUGET_SCRATCH = Join-Path $qa 'nuget-tmp'
$env:FANCYTOOL_LAYOUT_SCREENSHOTS = '1'
[void][IO.Directory]::CreateDirectory($env:TEMP)
[void][IO.Directory]::CreateDirectory($env:NUGET_SCRATCH)
foreach ($suite in 'NetworkSessionSmokeTest','LinkTestSmokeTest') {
    dotnet build "FancyTool/_tools/$suite" -c Release --artifacts-path "$qa/artifacts" --disable-build-servers -p:NuGetAudit=false -p:BuildInParallel=false *>&1 | Tee-Object "$qa/$suite-build.log"
    if ($LASTEXITCODE) { throw "$suite 构建失败" }
    $dll = "$qa/artifacts/bin/$suite/release_win-x64/$suite.dll"
    dotnet $dll *>&1 | Tee-Object "$qa/$suite-final.log"
    if ($LASTEXITCODE) { throw "$suite 失败" }
    if ($suite -eq 'LinkTestSmokeTest') {
        dotnet $dll --layout *>&1 | Tee-Object "$qa/layout-final.log"
        if ($LASTEXITCODE) { throw "布局验证失败" }
    }
}
```

- `layout-before.log`、`layout-pass1.log` 记录布局调整前后各 20 项。截图子目录见各日志首行。
- `layout-scroll-before.log` 保留隐藏后滚动失败记录，同轮 `Polling-en-US.png` 中状态栏仍为中文。`layout-extended-pass1.log`、`layout-final.log` 记录修复后两轮完整验证和截图目录。
- `*-build.log`、`*-final.log` 与 `LinkTestSmokeTest-pass1.log` 保存构建及套接字、链路和终端结果。`check.ps1`、`paths.txt` 与 `checks.txt` 记录本轮通信文件及静态检查范围。

## 剩余验证

- 串口测试没有打开实体设备，尚需验证拔插、各型号 USB 转串口驱动、硬件握手和极慢关闭。驱动不返回时，退出等待也可能被拖延。
- 组播只验证本机环回接口的同端口加入与释放，没有外部主机流量。真实丢包、高时延、超大乱序和多网卡路由仍需异机检查。
- 无头测试覆盖真实 XAML 绑定与 UI 线程通知，不含系统文件选择器、物理鼠标键盘、桌面 GPU 绘制、Linux 或 NativeAOT 运行。本报告不对这些路径给出通过结论。
