# MOXA 映射串口断开现场测试

日期 2026-12-01

本次试验针对串口断开路径中的 `SerialPort.Dispose → SerialStream.Flush → FlushFileBuffers` 调用。Windows 上的 `System.IO.Ports` 10.0.11 在外层串口和底层流释放过程中分别主动排空一次。Win32 串口的 `FlushFileBuffers` 等待待发数据，`WriteTimeout` 无法限制这段等待。[SerialPort 10.0.11 源码](https://github.com/dotnet/runtime/blob/v10.0.11/src/libraries/System.IO.Ports/src/System/IO/Ports/SerialPort.cs#L537-L553) · [SerialStream 10.0.11 源码](https://github.com/dotnet/runtime/blob/v10.0.11/src/libraries/System.IO.Ports/src/System/IO/Ports/SerialStream.Windows.cs#L638-L711) · [Microsoft 串口读写文档](https://learn.microsoft.com/en-us/windows/win32/devio/read-and-write-operations)

Windows 诊断构建使用应用私有派生包 `System.IO.Ports` `10.0.11-fancytool-noflush.1`。`FancyTool.SerialPort.SkipCloseFlush` 开启时，仅跳过两个 `Dispose(bool)` 中的 `Flush` 调用。仍执行事件掩码和 DTR 清理、收发缓冲清除、事件任务收尾和句柄释放。该诊断模式可能丢弃尚未发送的字节。驱动不响应时，清除队列、等待事件任务或释放句柄也可能耗时，现场以实际返回和再次独占打开为准。[Microsoft PurgeComm 文档](https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-purgecomm)

应用先禁止新写，尝试中止并清空 TX、RX，再在后台调用串口和已保存的底层流的 Dispose。Dispose 返回后，等待旧连接已经启动的写入结束。只有这些步骤都完成才释放应用内的 COM 预留并记录成功。若停在写入收尾，日志最后会记录 `Serial close: waiting for outstanding write completion`。

## 现场 A/B

解压 Windows x64 测试包。每轮先退出正在运行的 FancyTool，再从解压目录启动同一可执行文件。

正常模式

```powershell
$env:FANCYTOOL_SERIAL_CLOSE_MODE = $null
.\FancyToolAva.exe
```

诊断模式

```powershell
$env:FANCYTOOL_SERIAL_CLOSE_MODE = 'discard'
.\FancyToolAva.exe
```

1. 两轮选择同一个 MOXA 映射 COM 端口，使用相同的波特率、数据位、校验、停止位和控制线设置。执行原来会触发阻塞的收发步骤。
2. 点击断开，记录等待时间和最后一条 `Serial close` 日志。诊断模式应包含 `discard close mode: True`，成功完成应包含 `Serial close completed`。如失败，保存 `SerialPort close error` 的完整异常。
3. 保持进程运行，断开成功后立即再次打开同一个 COM 并确认收发。重新打开成功可以验证该操作已释放 Windows 端口占用。

普通便携版日志在 `%LOCALAPPDATA%\FancyTool\logs\tool-*.log`。如启动脚本设置了 `FANCYTOOL_DATA_DIRECTORY`，取该目录的 `logs\tool-*.log`。现场记录请包含 NPort 型号、固件、Windows 及 Real COM 驱动版本。部分 NPort 驱动提供 `Network Timeout` 和 `Fast Flush`，可随日志记录设置用于比对。[MOXA NPort 5000 用户手册](https://moxa.com/getmedia/b4a07eff-9d07-421d-8ea9-7bc9278b35c0/moxa-manual-for-nport-5000-series-manual-v7.6.pdf#page=140)

## 生成和核验

在仓库根目录执行以下命令。应用私有包由固定的 Mono.Cecil 0.11.6 工具从官方 `System.IO.Ports` 10.0.11 包生成。需要先还原官方包至 NuGet 缓存。

```powershell
$upstream = Join-Path $env:USERPROFILE '.nuget\packages\system.io.ports\10.0.11\system.io.ports.10.0.11.nupkg'
dotnet run --project FancyTool/_tools/SerialClosePatch -- $upstream private-packages
dotnet publish FancyTool/FancyToolAva.csproj -c Release -f net11.0-windows10.0.19041.0 -r win-x64 -p:PublishSelfContained=true -p:FancyToolMoxaCloseTest=true
```

生成器校验原版 Windows `net10.0` DLL 的 SHA-256 并验证两个 `Dispose` 内精确的 IL 调用位置。包内只有该 DLL 和 NuGet 元数据被更新。其他运行时资源、MIT 授权声明和第三方通知逐字节保留。此派生包由应用本地引用，属于非微软签名的测试组件。

| 资产 | SHA-256 |
| --- | --- |
| 原版 Windows DLL | `9D694A86E9894A37D12972C8CB673198D569450F29DD53C84D6170A12FEFCD39` |
| 诊断 Windows DLL | `63D7F1C6E3C49416D385AB79EC037A7C72ECB95C406A09C60D4875348C155D86` |
| 诊断 NuGet 包 | `EBB356E88D666198BDE1E617B552770A95B79687925F31F1ED854CC178BC69B4` |

已检查两个 IL 分支分别越过各自的 `Flush`。使用诊断 DLL 的 Windows x64 .NET 11 NativeAOT 探针实际运行得到 `default=False, on=True, off=False`。这一探针验证开关与 NativeAOT 兼容性，真实 NPort 上的断开和重开以现场记录为准。

## 测试包验收

验收使用 Windows x64 NativeAOT ZIP 解压后的程序，连接本机 VSerial 的 COM1 ↔ COM2，参数为 9600、8N1。启动器模式通过文本和 HEX 双向收发，活动定时发送在断开后停止，并连续 5 次由另一个进程独占重开 COM1；窗口随后正常退出。直接打开 EXE 的默认排空模式通过双向收发、独占重开和正常退出。日志分别证实两次运行的 discard 模式为 True 和 False。

本次验收未复现现场 MOXA 驱动卡住的环境。原始输出在交付工作区的 MoxaDebug/obj/LittleFancy-Moxa-Verification 下，分别为 discard-mode.txt、default-mode.txt 及两轮各自的关闭阶段日志。
