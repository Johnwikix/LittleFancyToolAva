using FancyToolAva.Models;

namespace FancyToolAva.Services
{
    public interface IUdpService : IDisposable
    {
        bool IsRunning { get; }
        event Action<byte[]>? BytesReceived;
        event Action<byte[]>? DataSent;
        event Action<string>? StatusChanged;
        event EventHandler<ConnectionEventArgs>? ConnectionStateChanged;
        Task StartAsync(string localAddress, int localPort, string? multicastAddress = null, int? multicastPort = null, CancellationToken ct = default);
        void Stop();
        /// <summary>停止会话，等待仍在执行的后台 I/O 清理完毕。</summary>
        Task StopAsync();
        Task SendAsync(string data, bool isHex, string remoteAddress, int remotePort, CancellationToken ct = default);
        void SetFrameBreakInterval(int ms);
    }
}
