using FancyToolAva.Models;
using FancyToolAva.Utils;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace FancyToolAva.Services
{
    public class UdpService : IUdpService
    {
        private readonly Lock _gate = new();
        private readonly TerminalOperations _operations = new();
        private readonly ILogger<UdpService> _logger;
        private UdpClient? _udpClient;
        private bool _disposed;
        private long _generation;

        public bool IsRunning { get { lock (_gate) return _udpClient is not null; } }

        public event Action<byte[]>? BytesReceived;
        public event Action<byte[]>? DataSent;
        public event Action<string>? StatusChanged;
        public event EventHandler<ConnectionEventArgs>? ConnectionStateChanged;

        public UdpService(ILogger<UdpService> logger) => _logger = logger;

        public async Task StartAsync(string localAddress, int localPort, string? multicastAddress = null,
            int? multicastPort = null, CancellationToken ct = default)
        {
            long generation;
            UdpClient? previous;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                generation = ++_generation;
                previous = _udpClient;
                _udpClient = null;
            }
            previous?.Dispose();

            try
            {
                var ip = BindEndpoint.RequireAddress(localAddress);
                if (multicastAddress is not null && (!BindEndpoint.IsMulticastAddress(multicastAddress)
                    || IPAddress.Parse(multicastAddress).AddressFamily != ip.AddressFamily))
                    throw new ArgumentException(LocalizationRegistry.Get("Udp.Msg_InvalidMulticast"), nameof(multicastAddress));

                var client = await Task.Run(() =>
                {
                    lock (_gate)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (_generation != generation) throw new OperationCanceledException();
                        var candidate = new UdpClient(ip.AddressFamily);
                        try
                        {
                            candidate.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                            candidate.Client.Bind(new IPEndPoint(ip, localPort));
                            if (multicastAddress is not null)
                                JoinGroup(candidate, ip, IPAddress.Parse(multicastAddress));
                            ct.ThrowIfCancellationRequested();
                            _udpClient = candidate;
                            return candidate;
                        }
                        catch
                        {
                            candidate.Dispose();
                            throw;
                        }
                    }
                }, ct).ConfigureAwait(false);
                lock (_gate)
                {
                    if (_generation != generation) throw new OperationCanceledException();
                }
                if (multicastAddress is not null)
                    // 组播端口是发送目标。接收组实际加入本地绑定端口。
                    StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Udp_MulticastJoined", multicastAddress, localPort));

                string started = LocalizationRegistry.Get("ServiceStatus.Udp_Started", localAddress, localPort);
                StatusChanged?.Invoke(started);
                ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(ConnectionEventType.Connected, started));
                _ = _operations.Track(ReceiveLoopAsync(client));
            }
            catch (Exception ex)
            {
                UdpClient? active;
                lock (_gate)
                {
                    if (_generation != generation) throw new OperationCanceledException(null, ex);
                    active = _udpClient;
                    _udpClient = null;
                }
                active?.Dispose();
                if (ex is OperationCanceledException) throw;
                _logger.LogWarning(ex, "UDP start failed: {Address}:{Port}", localAddress, localPort);
                string message = LocalizationRegistry.Get("ServiceStatus.Udp_StartFail", ex.Message);
                StatusChanged?.Invoke(message);
                ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(ConnectionEventType.Error, message, ex));
                throw;
            }
        }

        private static void JoinGroup(UdpClient client, IPAddress local, IPAddress group)
        {
            var level = local.AddressFamily == AddressFamily.InterNetworkV6 ? SocketOptionLevel.IPv6 : SocketOptionLevel.IP;
            client.Client.SetSocketOption(level, SocketOptionName.MulticastTimeToLive, 32);
            client.MulticastLoopback = false;
            if (local.AddressFamily == AddressFamily.InterNetwork && !local.Equals(IPAddress.Any))
                client.JoinMulticastGroup(group, local);
            else
                client.JoinMulticastGroup(group);
        }

        public void Stop() => Stop(dispose: false);

        private void Stop(bool dispose)
        {
            UdpClient? previous;
            lock (_gate)
            {
                if (dispose) _disposed = true;
                ++_generation;
                previous = _udpClient;
                _udpClient = null;
            }
            if (previous is null) return;
            previous.Dispose();
            string stopped = LocalizationRegistry.Get("ServiceStatus.Udp_Stopped");
            StatusChanged?.Invoke(stopped);
            ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(ConnectionEventType.Disconnected, stopped));
        }

        public async Task SendAsync(string data, bool isHex, string remoteAddress, int remotePort, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            UdpClient client;
            lock (_gate)
            {
                client = _udpClient ?? throw new InvalidOperationException(LocalizationRegistry.Get("ServiceStatus.Udp_NotReady"));
            }
            var ip = BindEndpoint.RequireAddress(remoteAddress);
            if (remotePort is < 1 or > 65535)
                throw new ArgumentOutOfRangeException(nameof(remotePort), LocalizationRegistry.Get("Udp.Msg_InvalidRemotePort"));

            byte[] bytes;
            if (isHex)
            {
                if (!ToolMethod.TryHexStringToBytes(data, out bytes) || bytes.Length == 0)
                    throw new FormatException(LocalizationRegistry.Get("ServiceStatus.Udp_HexInvalid"));
            }
            else bytes = Encoding.UTF8.GetBytes(data);

            await client.SendAsync(bytes, new IPEndPoint(ip, remotePort), ct).ConfigureAwait(false);
            lock (_gate)
            {
                if (_udpClient != client) return;
            }
            DataSent?.Invoke(bytes);
            StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Udp_Sent", bytes.Length));
        }

        public void SetFrameBreakInterval(int ms)
        {
            // UDP 保留报文边界，无需帧间隔。
        }

        private async Task ReceiveLoopAsync(UdpClient client)
        {
            try
            {
                while (true)
                {
                    UdpReceiveResult result;
                    try
                    {
                        result = await client.ReceiveAsync().ConfigureAwait(false);
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
                    {
                        // Windows 会把上次发送的 ICMP 端口不可达报告到下一次接收。仍应继续接收后续报文。
                        StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Udp_ReceiveLoopError", ex.Message));
                        continue;
                    }
                    lock (_gate)
                    {
                        if (_udpClient != client) return;
                    }
                    BytesReceived?.Invoke(result.Buffer);
                    StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Udp_Received", result.Buffer.Length));
                }
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    if (_udpClient != client) return;
                    _udpClient = null;
                }
                client.Dispose();
                _logger.LogError(ex, "UDP receive failed");
                string message = LocalizationRegistry.Get("ServiceStatus.Udp_ReceiveLoopError", ex.Message);
                StatusChanged?.Invoke(message);
                ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(ConnectionEventType.Lost, message, ex));
            }
        }

        public Task StopAsync()
        {
            Stop(dispose: false);
            return _operations.DrainAsync();
        }

        public void Dispose()
        {
            Stop(dispose: true);
            GC.SuppressFinalize(this);
        }
    }
}
