using System.IO.Ports;
using FancyToolAva.Models;
using FancyToolAva.Services;

/// <summary>替代真实设备边界，无设备访问。模拟驱动进入 Open 后不能立即响应取消。</summary>
internal sealed class SerialProbe : ISerialPortHub, ISerialPortService
{
    private TaskCompletionSource? _nextOpen;
    private bool _created;

    public bool IsOpen { get; private set; }

    public event Action<byte[]>? BytesReceived;
    public event EventHandler<ConnectionEventArgs>? ConnectionStateChanged;
    public event Action<string>? DataReceived { add { } remove { } }
    public event Action<byte[]>? DataSent { add { } remove { } }
    public event Action<string>? StatusChanged { add { } remove { } }

    public TaskCompletionSource BlockNextOpen()
        => _nextOpen = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task OpenAsync(string portName, int baudRate, Parity parity, int dataBits, StopBits stopBits,
        CancellationToken ct = default)
    {
        var pending = Interlocked.Exchange(ref _nextOpen, null);
        if (pending is not null) await pending.Task.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        IsOpen = true;
        ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(ConnectionEventType.Connected, portName));
    }

    public void Deliver(byte[] bytes) => BytesReceived?.Invoke(bytes);
    public void Close() => IsOpen = false;
    public void Dispose() => Close();

    public Task StopAsync()
    {
        Close();
        return Task.CompletedTask;
    }

    public Task SendAsync(string data, bool isHex, string encoding, CancellationToken ct = default)
        => throw new NotSupportedException();

    public string[] GetPortNames() => ["test-port"];
    public void SetFrameBreakInterval(int ms) { }
    public void SetHandshake(bool rts, bool dtr) { }
    public string[] GetAvailablePorts() => GetPortNames();

    public IReadOnlyList<ISerialPortService> Sessions => _created ? [this] : [];

    public ISerialPortService CreateSession()
    {
        _created = true;
        return this;
    }

    public void ReleaseSession(ISerialPortService session)
    {
        _created = false;
        Close();
    }

    public Task DisconnectAllAsync() => StopAsync();
    public void RaiseStatus(string message) { }
}
