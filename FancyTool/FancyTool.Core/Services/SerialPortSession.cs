using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Ports;
using System.Runtime.InteropServices;
using FancyToolAva.Models;
using FancyToolAva.Utils;
using Microsoft.Extensions.Logging;

namespace FancyToolAva.Services
{
    /// <summary>持有一个串口、接收帧缓冲和读写生命周期。</summary>
    public class SerialPortSession : ISerialPortService, IDisposable
    {
        private const int ReceiveReadBufferSize = 4096;
        private const string SkipCloseFlushSwitch = "FancyTool.SerialPort.SkipCloseFlush";
        private static readonly ConcurrentDictionary<string, byte> ReservedPorts = new(StringComparer.OrdinalIgnoreCase);

        private readonly Lock _lifecycleLock = new();
        private readonly Lock _receiveLock = new();
        private readonly List<byte> _receiveBuffer = [];
        private readonly ILogger<SerialPortSession> _logger;
        private volatile PortConnection? _connection;
        private volatile bool _isClosing;
        private Task? _openTask;
        private Task? _closeTask;
        private Timer? _frameTimer;
        private int _frameBreakInterval = 20;
        private int _frameGeneration;
        private bool _disposed;

        internal static bool UsesDiscardClose { get; } = ConfigureCloseMode();

        public bool IsOpen => !_isClosing && _connection is { Port.IsOpen: true } connection && !connection.StopToken.IsCancellationRequested;
        public bool HasPort => _connection is not null || Volatile.Read(ref _openTask) is { IsCompleted: false };

        public event Action<byte[]>? BytesReceived;
        public event Action<string>? DataReceived;
        public event Action<byte[]>? DataSent;
        public event Action<string>? StatusChanged;
        public event EventHandler<ConnectionEventArgs>? ConnectionStateChanged;

        public SerialPortSession(ILogger<SerialPortSession> logger)
        {
            _logger = logger;
            _logger.LogInformation("SerialPortSession created; discard close mode: {DiscardClose}", UsesDiscardClose);
        }

        private static bool ConfigureCloseMode()
        {
#if FANCYTOOL_MOXA_CLOSE_TEST
            if (!OperatingSystem.IsWindows()) return false;

            if (string.Equals(Environment.GetEnvironmentVariable("FANCYTOOL_SERIAL_CLOSE_MODE"), "discard", StringComparison.OrdinalIgnoreCase))
            {
                AppContext.SetSwitch(SkipCloseFlushSwitch, true);
            }

            return AppContext.TryGetSwitch(SkipCloseFlushSwitch, out bool enabled) && enabled;
#else
            return false;
#endif
        }

        public Task OpenAsync(string portName, int baudRate, Parity parity, int dataBits, StopBits stopBits, CancellationToken ct = default)
        {
            string name = portName.Trim();
            lock (_lifecycleLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                ct.ThrowIfCancellationRequested();
                if (_isClosing || _closeTask is { IsCompleted: false } || _openTask is { IsCompleted: false } || _connection is not null)
                {
                    throw new InvalidOperationException(LocalizationRegistry.Get("ServiceStatus.Serial_PortReserved", name));
                }
                if (!ReservedPorts.TryAdd(name, 0))
                {
                    throw new InvalidOperationException(LocalizationRegistry.Get("Serial.Msg_PortInUseBySession", name));
                }

                _openTask = Task.Run(() => OpenCore(name, baudRate, parity, dataBits, stopBits, ct));
                return _openTask;
            }
        }

        private async Task OpenCore(string portName, int baudRate, Parity parity, int dataBits, StopBits stopBits, CancellationToken ct)
        {
            PortConnection? connection = null;
            try
            {
                ct.ThrowIfCancellationRequested();
                var port = new SerialPort(portName, baudRate, parity, dataBits, stopBits)
                {
                    ReadTimeout = 500,
                    WriteTimeout = 500
                };
                connection = new PortConnection(port);
                _connection = connection;
                port.DataReceived += OnSerialDataReceived;
                port.ErrorReceived += OnSerialErrorReceived;
                port.PinChanged += OnSerialPinChanged;
                port.Open();
                connection.WasOpened = true;
                connection.Stream = port.BaseStream;
                ct.ThrowIfCancellationRequested();

                _logger.LogInformation("SerialPort opened: {PortName} ({BaudRate},{Parity},{DataBits},{StopBits})",
                    portName, baudRate, parity, dataBits, stopBits);
                if (!_isClosing)
                {
                    StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_Connected", portName, baudRate, parity, dataBits, stopBits));
                    ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(
                        ConnectionEventType.Connected, LocalizationRegistry.Get("Serial.Status_ConnectedShort", portName)));
                }
            }
            catch (OperationCanceledException)
            {
                await CleanupFailedOpenAsync(connection, portName).ConfigureAwait(false);
                _logger.LogWarning("SerialPort open cancelled: {PortName}", portName);
                StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_Cancel"));
                ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(
                    ConnectionEventType.Error, LocalizationRegistry.Get("ServiceStatus.Serial_Timeout")));
                throw;
            }
            catch (Exception ex)
            {
                await CleanupFailedOpenAsync(connection, portName).ConfigureAwait(false);
                _logger.LogError(ex, "SerialPort open failed: {PortName}", portName);
                StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_ConnectFail", ex.Message));
                ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(
                    ConnectionEventType.Error, LocalizationRegistry.Get("ServiceStatus.Serial_ConnectFail", ex.Message), ex));
                throw;
            }
        }

        private async Task CleanupFailedOpenAsync(PortConnection? connection, string portName)
        {
            if (connection is null)
            {
                ReservedPorts.TryRemove(portName, out _);
                return;
            }

            try { await ClosePortAsync(connection).ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogWarning(ex, "SerialPort failed-open cleanup error: {PortName}", portName); }
        }

        public Task CloseAsync()
        {
            lock (_lifecycleLock)
            {
                if (_closeTask is { IsCompleted: false }) return _closeTask;
                Task? opening = _openTask is { IsCompleted: false } ? _openTask : null;
                if (_connection is null && opening is null) return Task.CompletedTask;
                _isClosing = true;
                _closeTask = Task.Run(() => CloseCoreAsync(opening));
                return _closeTask;
            }
        }

        public void Close() => CloseAsync().GetAwaiter().GetResult();

        private async Task CloseCoreAsync(Task? opening)
        {
            long started = Stopwatch.GetTimestamp();
            try
            {
                if (opening is not null)
                {
                    _logger.LogInformation("Serial close: waiting for the current open operation");
                    try { await opening.ConfigureAwait(false); }
                    catch { /* 打开操作已记录错误，并保留尚待释放的端口。 */ }
                }

                if (_connection is not { } connection) return;
                string portName = connection.Port.PortName;
                _logger.LogInformation("Serial close requested: {PortName}; discard mode: {DiscardClose}", portName, UsesDiscardClose);
                StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_Closing", portName));
                await ClosePortAsync(connection).ConfigureAwait(false);
                _logger.LogInformation("Serial close completed: {PortName}; elapsed {ElapsedMs:F0} ms",
                    portName, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_Disconnected"));
                ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(
                    ConnectionEventType.Disconnected, LocalizationRegistry.Get("Serial.Status_Closed")));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SerialPort close error");
                StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_CloseError", ex.Message));
                throw;
            }
            finally
            {
                _isClosing = false;
            }
        }

        private async Task ClosePortAsync(PortConnection connection)
        {
            var port = connection.Port;
            connection.StopWrites.Cancel();
            port.DataReceived -= OnSerialDataReceived;
            port.ErrorReceived -= OnSerialErrorReceived;
            port.PinChanged -= OnSerialPinChanged;
            lock (_receiveLock)
            {
                _frameGeneration++;
                _frameTimer?.Dispose();
                _frameTimer = null;
                _receiveBuffer.Clear();
            }

            if (UsesDiscardClose && port.IsOpen)
            {
                StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_ClosePurging", port.PortName));
                Purge(port, transmit: true);
                Purge(port, transmit: false);
            }

            StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_CloseReleasing", port.PortName));
            _logger.LogInformation("Serial close: entering SerialPort.Dispose for {PortName} (discard mode: {DiscardClose})",
                port.PortName, UsesDiscardClose);
            try
            {
                port.Dispose();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Serial close: SerialPort.Dispose failed for {PortName}", port.PortName);
                throw;
            }
            finally
            {
                // Windows 的 IsOpen 也依赖事件循环。即使外层 Dispose 跳过内部流，也显式释放已保存的属主流。
                if (UsesDiscardClose && connection.Stream is { } stream)
                {
                    _logger.LogInformation("Serial close: ensuring the captured stream is disposed for {PortName}", port.PortName);
                    stream.Dispose();
                }
            }

            if (UsesDiscardClose && connection.WasOpened && connection.Stream is null)
            {
                throw new IOException(LocalizationRegistry.Get("ServiceStatus.Serial_CloseUnconfirmed", port.PortName));
            }

            StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_CloseWaitingForWrites", port.PortName));
            _logger.LogInformation("Serial close: waiting for outstanding write completion for {PortName}", port.PortName);
            await connection.WriteGate.WaitAsync().ConfigureAwait(false);
            connection.WriteGate.Release();

            _connection = null;
            ReservedPorts.TryRemove(port.PortName, out _);
            connection.StopWrites.Dispose();
        }

        private void Purge(SerialPort port, bool transmit)
        {
            string direction = transmit ? "TX" : "RX";
            long started = Stopwatch.GetTimestamp();
            _logger.LogInformation("Serial close: {Direction} purge started for {PortName}", direction, port.PortName);
            try
            {
                if (transmit) port.DiscardOutBuffer();
                else port.DiscardInBuffer();
                _logger.LogInformation("Serial close: {Direction} purge returned for {PortName} after {ElapsedMs:F0} ms",
                    direction, port.PortName, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Serial close: {Direction} purge failed for {PortName}; proceeding with disposal", direction, port.PortName);
            }
        }

        public async Task SendAsync(string data, bool isHex, string encoding)
        {
            if (_isClosing || _connection?.StopToken.IsCancellationRequested == true) return;
            if (_connection is not { Port.IsOpen: true, Stream: { } stream } connection)
            {
                _logger.LogWarning("SendAsync called but port is unavailable");
                StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_NotOpen"));
                return;
            }

            try
            {
                byte[] bytes;
                if (isHex)
                {
                    if (!ToolMethod.TryHexStringToBytes(data, out bytes) || bytes.Length == 0)
                    {
                        var message = LocalizationRegistry.Get("ServiceStatus.Serial_HexInvalid");
                        StatusChanged?.Invoke(message);
                        ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(ConnectionEventType.Error, message));
                        return;
                    }
                }
                else
                {
                    bytes = ToolMethod.GetEncodedData(data, ParseEncoding(encoding));
                }

                var token = connection.StopToken;
                await connection.WriteGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    token.ThrowIfCancellationRequested();
                    if (_isClosing || !ReferenceEquals(_connection, connection)) return;
                    await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                    if (!UsesDiscardClose && !token.IsCancellationRequested && !_isClosing)
                    {
                        await stream.FlushAsync(token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    connection.WriteGate.Release();
                }

                if (!_isClosing && ReferenceEquals(_connection, connection) && !token.IsCancellationRequested)
                {
                    DataSent?.Invoke(bytes);
                    _logger.LogDebug("SerialPort sent {ByteCount} bytes", bytes.Length);
                    StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_BytesSent", bytes.Length));
                }
            }
            catch (Exception ex) when (connection.StopToken.IsCancellationRequested || _isClosing || !ReferenceEquals(_connection, connection))
            {
                _logger.LogDebug(ex, "Serial write ended as its port closed: {PortName}", connection.Port.PortName);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                _logger.LogError(ex, "SerialPort write failed: {PortName}", connection.Port.PortName);
                StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_SendFail", ex.Message));
                string key = ex is IOException ? "ServiceStatus.Serial_SendLost" : "ServiceStatus.Serial_PortClosed";
                ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(ConnectionEventType.Lost, LocalizationRegistry.Get(key, ex.Message), ex));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SerialPort send error");
                StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_SendFail", ex.Message));
            }
        }

        public string[] GetPortNames() => SerialPortCatalog.GetPortNames();

        public void SetFrameBreakInterval(int ms) => Volatile.Write(ref _frameBreakInterval, Math.Max(10, ms));

        public void SetHandshake(bool rts, bool dtr)
        {
            if (_isClosing || _connection is not { Port.IsOpen: true } connection || connection.StopToken.IsCancellationRequested) return;
            try
            {
                connection.Port.RtsEnable = rts;
                connection.Port.DtrEnable = dtr;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SerialPort set handshake failed");
                StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_PortError", ex.Message));
            }
        }

        private void OnSerialDataReceived(object? sender, SerialDataReceivedEventArgs e)
        {
            if (sender is not SerialPort port || !IsActivePort(port)) return;
            try
            {
                int bytesToRead = port.BytesToRead;
                if (bytesToRead <= 0) return;

                byte[] rented = ArrayPool<byte>.Shared.Rent(Math.Max(bytesToRead, ReceiveReadBufferSize));
                try
                {
                    int read = port.Read(rented, 0, bytesToRead);
                    if (read <= 0) return;

                    lock (_receiveLock)
                    {
                        if (!IsActivePort(port)) return;
                        int currentCount = _receiveBuffer.Count;
                        CollectionsMarshal.SetCount(_receiveBuffer, currentCount + read);
                        rented.AsSpan(0, read).CopyTo(CollectionsMarshal.AsSpan(_receiveBuffer)[currentCount..]);

                        int generation = ++_frameGeneration;
                        _frameTimer?.Dispose();
                        _frameTimer = new Timer(OnTimerTick, new FrameState(port, generation),
                            Volatile.Read(ref _frameBreakInterval), Timeout.Infinite);
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented, clearArray: false);
                }
            }
            catch (Exception ex)
            {
                if (!IsActivePort(port)) return;
                _logger.LogError(ex, "SerialPort receive error");
                StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_ReceiveError", ex.Message));
            }
        }

        private bool IsActivePort(SerialPort port) =>
            !_isClosing && _connection is { } connection && ReferenceEquals(connection.Port, port)
            && !connection.StopToken.IsCancellationRequested && port.IsOpen;

        private void OnSerialErrorReceived(object? sender, SerialErrorReceivedEventArgs e)
        {
            if (sender is not SerialPort port || !IsActivePort(port)) return;
            _logger.LogWarning("SerialPort error received: {EventType}", e.EventType);
            StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_PortError", e.EventType));
            if (e.EventType is SerialError.Frame or SerialError.RXOver or SerialError.TXFull or SerialError.RXParity)
            {
                ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(
                    ConnectionEventType.Error, LocalizationRegistry.Get("ServiceStatus.Serial_PortError", e.EventType)));
            }
        }

        private void OnSerialPinChanged(object? sender, SerialPinChangedEventArgs e)
        {
            if (e.EventType != SerialPinChange.CDChanged || sender is not SerialPort port || !IsActivePort(port)) return;
            try
            {
                bool cdState = port.CDHolding;
                _logger.LogInformation("SerialPort CD (Carrier Detect) changed: {CDState}", cdState);
                StatusChanged?.Invoke(LocalizationRegistry.Get(
                    "ServiceStatus.Serial_CDSignal",
                    cdState ? LocalizationRegistry.Get("ServiceStatus.Serial_CDDetect") : LocalizationRegistry.Get("ServiceStatus.Serial_CDLost")));
                if (!cdState)
                {
                    ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(
                        ConnectionEventType.LineDisconnect, LocalizationRegistry.Get("ServiceStatus.Serial_CDLineDisconnect")));
                }
            }
            catch (Exception ex)
            {
                if (IsActivePort(port))
                    _logger.LogWarning(ex, "SerialPort read modem status failed: {PortName}", port.PortName);
            }
        }

        private void OnTimerTick(object? state)
        {
            var frame = (FrameState)state!;
            try
            {
                byte[] bytes;
                lock (_receiveLock)
                {
                    if (frame.Generation != _frameGeneration || !IsActivePort(frame.Port)) return;
                    _frameTimer?.Dispose();
                    _frameTimer = null;
                    if (_receiveBuffer.Count == 0) return;
                    bytes = _receiveBuffer.ToArray();
                    _receiveBuffer.Clear();
                }

                if (!IsActivePort(frame.Port)) return;
                _logger.LogDebug("SerialPort received {ByteCount} bytes", bytes.Length);
                StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_BytesReceived", bytes.Length));
                BytesReceived?.Invoke(bytes);
                DataReceived?.Invoke(DecodeBytes(bytes));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SerialPort frame timer error");
                if (IsActivePort(frame.Port))
                    StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_FrameTimerError", ex.Message));
            }
        }

        private static ToolMethod.EncodingMode ParseEncoding(string encoding) => encoding switch
        {
            "UTF8" => ToolMethod.EncodingMode.UTF8,
            "ASCII" => ToolMethod.EncodingMode.ASCII,
            "GB2312" or "GB18030" => ToolMethod.EncodingMode.GB2312,
            _ => ToolMethod.EncodingMode.Auto
        };

        private static string DecodeBytes(byte[] bytes)
        {
            try { return ToolMethod.GetEncoding(ToolMethod.EncodingMode.Auto).GetString(bytes); }
            catch { return ToolMethod.ByteArrayToHexString(bytes); }
        }

        public void Dispose()
        {
            lock (_lifecycleLock)
            {
                _disposed = true;
            }

            Close();
            _logger.LogInformation("SerialPortSession disposed");
            GC.SuppressFinalize(this);
        }

        private sealed class PortConnection
        {
            internal PortConnection(SerialPort port)
            {
                Port = port;
                StopToken = StopWrites.Token;
            }

            internal SerialPort Port { get; }
            internal bool WasOpened { get; set; }
            internal Stream? Stream { get; set; }
            internal CancellationTokenSource StopWrites { get; } = new();
            internal CancellationToken StopToken { get; }
            internal SemaphoreSlim WriteGate { get; } = new(1);
        }

        private sealed record FrameState(SerialPort Port, int Generation);
    }
}
