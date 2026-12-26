using FancyToolAva.Models;
using System.IO.Ports;

namespace FancyToolAva.Services
{
    public interface ISerialPortService
    {
        bool IsOpen { get; }
        event Action<byte[]>? BytesReceived;
        event Action<string>? DataReceived;
        event Action<byte[]>? DataSent;
        event Action<string>? StatusChanged;
        event EventHandler<ConnectionEventArgs>? ConnectionStateChanged;
        Task OpenAsync(string portName, int baudRate, Parity parity, int dataBits, StopBits stopBits, CancellationToken ct = default);
        void Close();
        /// <summary>停止会话，等待仍在执行的后台 I/O 清理完毕。</summary>
        Task StopAsync();
        Task SendAsync(string data, bool isHex, string encoding, CancellationToken ct = default);
        string[] GetPortNames();
        void SetFrameBreakInterval(int ms);
        void SetHandshake(bool rts, bool dtr);
    }
}
