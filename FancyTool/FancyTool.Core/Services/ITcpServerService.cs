using FancyToolAva.Models;
using System.Collections.ObjectModel;

namespace FancyToolAva.Services
{
    public interface ITcpServerService : IDisposable
    {
        bool IsRunning { get; }
        bool HasClients { get; }
        ObservableCollection<string> ConnectedClients { get; }
        event Action<byte[]>? BytesReceived;
        event Action<byte[]>? DataSent;
        event Action<string>? DataReceived;
        event Action<string>? StatusChanged;
        event EventHandler<ConnectionEventArgs>? ConnectionStateChanged;
        Task StartServerAsync(string address, int port, CancellationToken ct);
        void StopServer();
        Task ConnectClientAsync(string address, int port, CancellationToken ct);
        void DisconnectClient();
        void DisconnectClient(string endpoint);
        /// <summary>停止会话，等待仍在执行的后台 I/O 清理完毕。</summary>
        Task StopAsync();
        Task SendAsync(string data, bool isHex, string? targetClient = null, CancellationToken ct = default);
        bool EnableFrameBreak { get; set; }
        void SetFrameBreakInterval(int ms);
    }
}
