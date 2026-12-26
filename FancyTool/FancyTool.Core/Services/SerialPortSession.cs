using System.Buffers;
using System.IO.Ports;
using FancyToolAva.Models;
using FancyToolAva.Utils;
using Microsoft.Extensions.Logging;

namespace FancyToolAva.Services
{
    /// <summary>每次成功打开各持有一份端口、读写同步与分帧状态，迟到回调不能接触下一次连接。</summary>
    public class SerialPortSession : ISerialPortService, IDisposable
    {
        private sealed class Binding(SerialPort port, TerminalFrameBuffer frames)
        {
            public SerialPort Port { get; } = port;
            public TerminalFrameBuffer Frames { get; } = frames;
            public Lock ReadGate { get; } = new();
            public TerminalTextDecoder? Decoder { get; set; }
            public SemaphoreSlim Writer { get; } = new(1, 1);
        }

        private readonly Lock _gate = new();
        private readonly SemaphoreSlim _openGate = new(1, 1);
        private readonly ILogger<SerialPortSession> _logger;
        private Binding? _current;
        private long _generation;
        private volatile int _frameBreakInterval = 20;
        private bool _disposed;

        public bool IsOpen { get { lock (_gate) return _current?.Port.IsOpen == true; } }

        public event Action<byte[]>? BytesReceived;
        public event Action<string>? DataReceived;
        public event Action<byte[]>? DataSent;
        public event Action<string>? StatusChanged;
        public event EventHandler<ConnectionEventArgs>? ConnectionStateChanged;

        public SerialPortSession(ILogger<SerialPortSession> logger) => _logger = logger;

        public async Task OpenAsync(string portName, int baudRate, Parity parity, int dataBits, StopBits stopBits,
            CancellationToken ct = default)
        {
            long generation;
            Binding? previous;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                generation = ++_generation;
                previous = _current;
                _current = null;
            }
            if (previous is not null) Release(previous);

            // SerialPort.Open 不接受取消令牌。等它真正结束、释放旧句柄后再重试，避免两次打开抢占同一端口。
            await _openGate.WaitAsync(ct).ConfigureAwait(false);
            Binding? candidate = null;
            try
            {
                lock (_gate) CheckStartup(generation, ct);
                var port = new SerialPort(portName, baudRate, parity, dataBits, stopBits)
                {
                    ReadTimeout = 500,
                    WriteTimeout = 500
                };
                var binding = candidate = new Binding(port, new TerminalFrameBuffer(
                    bytes => PublishFrame(port, bytes),
                    ex => _logger.LogError(ex, "SerialPort frame timer error")));
                port.DataReceived += OnSerialDataReceived;
                port.ErrorReceived += OnSerialErrorReceived;
                port.PinChanged += OnSerialPinChanged;

                await Task.Run(port.Open, ct).ConfigureAwait(false);
                lock (_gate)
                {
                    CheckStartup(generation, ct);
                    _current = binding;
                    candidate = null;
                }

                StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_Connected", portName, baudRate, parity, dataBits, stopBits));
                ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(ConnectionEventType.Connected,
                    LocalizationRegistry.Get("Serial.Status_ConnectedShort", portName)));
                // 打开期间首个 DataReceived 可能早于句柄交接。
                ReadAvailable(binding);
            }
            catch (Exception ex)
            {
                Binding? active;
                lock (_gate)
                {
                    if (_generation != generation) throw new OperationCanceledException(null, ex);
                    active = _current;
                    _current = null;
                }
                if (active is not null) Release(active);
                if (ex is OperationCanceledException) throw;
                _logger.LogWarning(ex, "SerialPort open failed: {PortName}", portName);
                string message = LocalizationRegistry.Get("ServiceStatus.Serial_ConnectFail", ex.Message);
                StatusChanged?.Invoke(message);
                ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(ConnectionEventType.Error, message, ex));
                throw;
            }
            finally
            {
                if (candidate is not null) Release(candidate);
                _openGate.Release();
            }
        }

        private void CheckStartup(long generation, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (_generation != generation) throw new OperationCanceledException();
        }

        public void Close() => Close(dispose: false);

        private Binding? DetachLocked(bool dispose)
        {
            if (dispose) _disposed = true;
            ++_generation;
            var previous = _current;
            _current = null;
            return previous;
        }

        private void Close(bool dispose)
        {
            Binding? previous;
            lock (_gate) previous = DetachLocked(dispose);
            if (previous is null) return;
            Release(previous);
            PublishClosed();
        }

        public async Task StopAsync()
        {
            Binding? previous;
            Task acquired;
            long generation;
            lock (_gate)
            {
                previous = DetachLocked(dispose: false);
                generation = _generation;
                // 在新 Open 排队前取得关端口的次序。驱动的 Open 与 Dispose 均可能长时间阻塞。
                acquired = _openGate.WaitAsync();
            }
            await acquired.ConfigureAwait(false);
            try
            {
                if (previous is not null) await Task.Run(() => Release(previous)).ConfigureAwait(false);
            }
            finally
            {
                _openGate.Release();
            }
            lock (_gate)
            {
                if (previous is null || _generation != generation) return;
            }
            PublishClosed();
        }

        private void PublishClosed()
        {
            StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_Disconnected"));
            ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(ConnectionEventType.Disconnected,
                LocalizationRegistry.Get("ServiceStatus.Serial_Closed")));
        }

        private void Release(Binding binding)
        {
            var port = binding.Port;
            try
            {
                port.DataReceived -= OnSerialDataReceived;
                port.ErrorReceived -= OnSerialErrorReceived;
                port.PinChanged -= OnSerialPinChanged;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SerialPort unsubscribe failed");
            }
            binding.Frames.Dispose();
            try { port.Dispose(); }
            catch (Exception ex) { _logger.LogWarning(ex, "SerialPort close failed"); }
        }

        public async Task SendAsync(string data, bool isHex, string encoding, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Binding binding;
            lock (_gate)
            {
                binding = _current ?? throw new InvalidOperationException(LocalizationRegistry.Get("ServiceStatus.Serial_NotOpen"));
            }

            byte[] bytes;
            if (isHex)
            {
                if (!ToolMethod.TryHexStringToBytes(data, out bytes) || bytes.Length == 0)
                    throw new FormatException(LocalizationRegistry.Get("ServiceStatus.Serial_HexInvalid"));
            }
            else
            {
                var mode = encoding switch
                {
                    "UTF8" => ToolMethod.EncodingMode.UTF8,
                    "ASCII" => ToolMethod.EncodingMode.ASCII,
                    "GB2312" or "GB18030" => ToolMethod.EncodingMode.GB2312,
                    _ => ToolMethod.EncodingMode.Auto
                };
                bytes = ToolMethod.GetEncodedData(data, mode);
            }

            await binding.Writer.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var stream = binding.Port.BaseStream;
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                ct.ThrowIfCancellationRequested();
                HandleLoss(binding, ex, "ServiceStatus.Serial_SendLost");
                throw;
            }
            finally
            {
                binding.Writer.Release();
            }
            if (!IsCurrent(binding.Port)) return;
            DataSent?.Invoke(bytes);
            StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_BytesSent", bytes.Length));
        }

        public string[] GetPortNames() => SerialPortCatalog.GetPortNames();

        public void SetFrameBreakInterval(int ms) => _frameBreakInterval = Math.Max(10, ms);

        public void SetHandshake(bool rts, bool dtr)
        {
            SerialPort? port;
            lock (_gate) port = _current?.Port;
            if (port is null) return;
            try
            {
                port.RtsEnable = rts;
                port.DtrEnable = dtr;
            }
            catch (Exception ex)
            {
                if (!IsCurrent(port)) return;
                _logger.LogWarning(ex, "SerialPort set handshake failed");
                StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_PortError", ex.Message));
            }
        }

        private bool IsCurrent(object? port)
        {
            lock (_gate) return _current is not null && ReferenceEquals(_current.Port, port);
        }

        private void OnSerialDataReceived(object? sender, SerialDataReceivedEventArgs e)
        {
            Binding? binding;
            lock (_gate) binding = _current;
            if (binding is not null && ReferenceEquals(sender, binding.Port)) ReadAvailable(binding);
        }

        private void ReadAvailable(Binding binding)
        {
            try
            {
                lock (binding.ReadGate)
                {
                    if (!IsCurrent(binding.Port)) return;
                    int remaining = binding.Port.BytesToRead;
                    if (remaining <= 0) return;
                    byte[] rented = ArrayPool<byte>.Shared.Rent(Math.Min(remaining, 4096));
                    try
                    {
                        while (remaining > 0 && IsCurrent(binding.Port))
                        {
                            int read = binding.Port.Read(rented, 0, Math.Min(remaining, rented.Length));
                            if (read <= 0) break;
                            remaining -= read;
                            binding.Frames.Append(rented.AsSpan(0, read), _frameBreakInterval);
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                HandleLoss(binding, ex, "ServiceStatus.Serial_ReceiveError");
            }
            catch (Exception ex)
            {
                if (!IsCurrent(binding.Port)) return;
                _logger.LogWarning(ex, "SerialPort receive error");
                StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_ReceiveError", ex.Message));
            }
        }

        private void HandleLoss(Binding binding, Exception ex, string key)
        {
            lock (_gate)
            {
                if (_current != binding) return;
                _current = null;
            }
            Release(binding);
            _logger.LogWarning(ex, "SerialPort disconnected");
            string message = LocalizationRegistry.Get(key, ex.Message);
            StatusChanged?.Invoke(message);
            ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(ConnectionEventType.Lost, message, ex));
        }

        private void OnSerialErrorReceived(object? sender, SerialErrorReceivedEventArgs e)
        {
            if (!IsCurrent(sender)) return;
            string message = LocalizationRegistry.Get("ServiceStatus.Serial_PortError", e.EventType);
            StatusChanged?.Invoke(message);
            if (e.EventType is SerialError.Frame or SerialError.RXOver or SerialError.TXFull or SerialError.RXParity)
                ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(ConnectionEventType.Error, message));
        }

        private void OnSerialPinChanged(object? sender, SerialPinChangedEventArgs e)
        {
            if (e.EventType != SerialPinChange.CDChanged || sender is not SerialPort port || !IsCurrent(port)) return;
            try
            {
                bool detected = port.CDHolding;
                StatusChanged?.Invoke(LocalizationRegistry.Get(detected ? "ServiceStatus.Serial_CDDetect" : "ServiceStatus.Serial_CDLost"));
                if (!detected)
                    ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(ConnectionEventType.LineDisconnect,
                        LocalizationRegistry.Get("ServiceStatus.Serial_CDLineDisconnect")));
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                _logger.LogDebug(ex, "SerialPort pin callback after disconnect");
            }
        }

        private void PublishFrame(SerialPort port, byte[] bytes)
        {
            Binding binding;
            lock (_gate)
            {
                if (_current?.Port != port) return;
                binding = _current;
            }
            BytesReceived?.Invoke(bytes);
            if (DataReceived is { } receive)
            {
                binding.Decoder ??= new TerminalTextDecoder(ToolMethod.GetEncoding(ToolMethod.EncodingMode.Auto));
                string text = binding.Decoder.Decode(bytes);
                if (text.Length > 0) receive(text);
            }
            else binding.Decoder = null;
            StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Serial_BytesReceived", bytes.Length));
        }

        public void Dispose()
        {
            Close(dispose: true);
            GC.SuppressFinalize(this);
        }
    }
}
