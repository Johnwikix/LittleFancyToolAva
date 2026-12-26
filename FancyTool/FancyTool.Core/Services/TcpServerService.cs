using FancyToolAva.Models;
using FancyToolAva.Utils;
using Microsoft.Extensions.Logging;
using System.Buffers;
using System.Collections.ObjectModel;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace FancyToolAva.Services
{
    public class TcpServerService : ITcpServerService
    {
        // 每次启动有独立的连接集合。旧读取循环和 UI 队列只能清理自己的连接。
        private sealed class Run(bool isServer)
        {
            public bool IsServer { get; } = isServer;
            public bool Running { get; set; }
            public TcpListener? Listener { get; set; }
            public TcpClient? ConnectingClient { get; set; }
            public Dictionary<string, Peer> Peers { get; } = new(StringComparer.Ordinal);
        }

        private sealed class Peer(TcpClient client, string endpoint, TerminalFrameBuffer frames) : IDisposable
        {
            public TcpClient Client { get; } = client;
            public string Endpoint { get; } = endpoint;
            public TerminalFrameBuffer Frames { get; } = frames;

            // 手动与定时发送可以同时触发，同一字节流的两次写入必须串行。
            public SemaphoreSlim Writer { get; } = new(1, 1);
            private TerminalTextDecoder? _decoder;

            public void PublishText(byte[] bytes, Action<string>? receiver, bool flush = false)
            {
                if (receiver is null)
                {
                    _decoder = null;
                    return;
                }
                if (flush && _decoder is null) return;
                _decoder ??= new TerminalTextDecoder(Encoding.UTF8, $"[{Endpoint}] ");
                string message = _decoder.Decode(bytes, flush);
                if (message.Length > 0) receiver(message);
            }

            public void Dispose()
            {
                Client.Dispose();
                Frames.Dispose();
                // 在途的 WriteAsync 仍需 Release。Writer 不创建 WaitHandle，随连接回收。
            }
        }

        private readonly Lock _gate = new();
        private readonly TerminalOperations _operations = new();
        private readonly ILogger<TcpServerService> _logger;
        private readonly IUiDispatcher _dispatcher;
        private Run? _current;
        private bool _disposed;
        private volatile int _frameBreakInterval = 20;
        private volatile bool _enableFrameBreak;

        public bool IsRunning { get { lock (_gate) return _current is { Running: true }; } }
        public bool HasClients { get { lock (_gate) return _current is { IsServer: true, Peers.Count: > 0 }; } }
        public bool IsConnected { get { lock (_gate) return _current is { IsServer: false, Running: true }; } }
        public ObservableCollection<string> ConnectedClients { get; } = [];

        public event Action<byte[]>? BytesReceived;
        public event Action<byte[]>? DataSent;
        public event Action<string>? DataReceived;
        public event Action<string>? StatusChanged;
        public event EventHandler<ConnectionEventArgs>? ConnectionStateChanged;

        public TcpServerService(ILogger<TcpServerService> logger, IUiDispatcher? dispatcher = null)
        {
            _logger = logger;
            _dispatcher = dispatcher ?? ImmediateUiDispatcher.Instance;
        }

        public bool EnableFrameBreak
        {
            get => _enableFrameBreak;
            set
            {
                if (_enableFrameBreak == value) return;
                _enableFrameBreak = value;
                if (value) return;
                Peer[] peers;
                lock (_gate) peers = _current is null ? [] : [.. _current.Peers.Values];
                foreach (var peer in peers) peer.Frames.Flush();
            }
        }

        public void SetFrameBreakInterval(int ms) => _frameBreakInterval = Math.Max(10, ms);

        public async Task StartServerAsync(string address, int port, CancellationToken ct)
        {
            var run = BeginRun(isServer: true);
            try
            {
                var ip = BindEndpoint.RequireAddress(address);
                var listener = await Task.Run(() =>
                {
                    // 校验、绑定与登记不可分开。旧启动若在 Stop 后才获得调度，绝不能临时抢占新监听端口。
                    lock (_gate)
                    {
                        CheckStartup(run, ct);
                        var candidate = new TcpListener(ip, port);
                        try
                        {
                            candidate.Start();
                            ct.ThrowIfCancellationRequested();
                            run.Listener = candidate;
                            run.Running = true;
                            return candidate;
                        }
                        catch
                        {
                            candidate.Dispose();
                            throw;
                        }
                    }
                }, ct).ConfigureAwait(false);

                string message = LocalizationRegistry.Get("ServiceStatus.Tcp_Started", ip, port);
                Publish(run, ConnectionEventType.Connected, message, endpoint: new IPEndPoint(ip, port).ToString());
                _ = _operations.Track(AcceptClientsAsync(run, listener));
            }
            catch (Exception ex)
            {
                FailStartup(run, ex, server: true);
                throw;
            }
        }

        public async Task ConnectClientAsync(string address, int port, CancellationToken ct)
        {
            var run = BeginRun(isServer: false);
            try
            {
                TcpClient client;
                lock (_gate)
                {
                    CheckStartup(run, ct);
                    run.ConnectingClient = client = new TcpClient { NoDelay = true };
                }
                await client.ConnectAsync(address, port, ct).ConfigureAwait(false);
                var peer = CreatePeer(run, client);
                lock (_gate)
                {
                    CheckStartup(run, ct);
                    run.Peers.Add(peer.Endpoint, peer);
                    run.ConnectingClient = null;
                    run.Running = true;
                }

                string message = LocalizationRegistry.Get("ServiceStatus.Tcp_Connected", address, port);
                Publish(run, ConnectionEventType.Connected, message, endpoint: peer.Endpoint);
                _ = _operations.Track(ReceiveLoopAsync(run, peer));
            }
            catch (Exception ex)
            {
                FailStartup(run, ex, server: false);
                throw;
            }
        }

        public void StopServer() => Stop();

        public void DisconnectClient() => Stop();

        public void DisconnectClient(string endpoint)
        {
            Run? run;
            Peer? peer;
            lock (_gate)
            {
                run = _current;
                if (run is not { IsServer: true } || !run.Peers.TryGetValue(endpoint, out peer)) return;
            }
            RemovePeer(run, peer, ConnectionEventType.ClientDisconnected,
                LocalizationRegistry.Get("ServiceStatus.Tcp_ClientDisconnected", endpoint));
        }

        public async Task SendAsync(string data, bool isHex, string? targetClient = null, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Run run;
            Peer[] targets;
            lock (_gate)
            {
                if (_current is not { Running: true })
                    throw new InvalidOperationException(LocalizationRegistry.Get("ServiceStatus.Tcp_NotConnected"));
                run = _current;
                if (run.IsServer && targetClient is not null)
                    targets = run.Peers.TryGetValue(targetClient, out var peer) ? [peer] : [];
                else
                    targets = [.. run.Peers.Values];
            }
            if (targets.Length == 0)
                throw new InvalidOperationException(LocalizationRegistry.Get("ServiceStatus.Tcp_NoClients"));

            byte[] bytes;
            if (isHex)
            {
                if (!ToolMethod.TryHexStringToBytes(data, out bytes) || bytes.Length == 0)
                    throw new FormatException(LocalizationRegistry.Get("ServiceStatus.Tcp_HexInvalid"));
            }
            else bytes = Encoding.UTF8.GetBytes(data);

            if (targets.Length == 1)
            {
                await WritePeerAsync(run, targets[0], bytes, throwOnFailure: true, ct).ConfigureAwait(false);
            }
            else
            {
                // 同一帧由所有目标共享，各连接独立排队。慢客户端不能阻塞其它连接收到广播。
                // 仍要等待全部写入结束才能返回，定时发送不会按慢端积压后续帧。
                var writes = new Task<bool>[targets.Length];
                for (int i = 0; i < targets.Length; i++)
                    writes[i] = WritePeerAsync(run, targets[i], bytes, throwOnFailure: false, ct).AsTask();
                var delivered = await Task.WhenAll(writes).ConfigureAwait(false);
                if (!delivered.Contains(true)) throw new IOException(LocalizationRegistry.Get("ServiceStatus.Tcp_SendLost"));
            }
            if (!IsCurrent(run)) return;
            DataSent?.Invoke(bytes);
            StatusChanged?.Invoke(LocalizationRegistry.Get(run.IsServer
                ? "ServiceStatus.Tcp_ServerSent" : "ServiceStatus.Tcp_Sent", bytes.Length));
        }

        private async ValueTask<bool> WritePeerAsync(Run run, Peer peer, byte[] bytes, bool throwOnFailure, CancellationToken ct)
        {
            await peer.Writer.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await peer.Client.GetStream().WriteAsync(bytes, ct).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException)
            {
                ct.ThrowIfCancellationRequested();
                var message = run.IsServer
                    ? LocalizationRegistry.Get("ServiceStatus.Tcp_ClientLost", peer.Endpoint)
                    : LocalizationRegistry.Get("ServiceStatus.Tcp_SendLost");
                RemovePeer(run, peer, ConnectionEventType.Lost, message, ex);
                if (throwOnFailure) throw;
                return false;
            }
            finally
            {
                peer.Writer.Release();
            }
        }

        private Run BeginRun(bool isServer)
        {
            var run = new Run(isServer);
            Run? previous;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                previous = _current;
                _current = run;
            }
            if (previous is not null) Release(previous);
            return run;
        }

        private void CheckStartup(Run run, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (_current != run) throw new OperationCanceledException();
        }

        private void FailStartup(Run run, Exception ex, bool server)
        {
            lock (_gate)
            {
                if (_current != run) throw new OperationCanceledException(null, ex);
                _current = null;
            }
            Release(run);
            if (ex is OperationCanceledException) return;
            _logger.LogWarning(ex, "TCP startup failed");
            string message = LocalizationRegistry.Get(server
                ? "ServiceStatus.Tcp_StartFail" : "ServiceStatus.Tcp_ConnectFail", ex.Message);
            Publish(null, ConnectionEventType.Error, message, ex);
        }

        private void Stop(bool dispose = false)
        {
            Run? run;
            lock (_gate)
            {
                if (dispose) _disposed = true;
                run = _current;
                _current = null;
            }
            if (run is null) return;
            Release(run);
            if (!run.Running) return;
            var message = LocalizationRegistry.Get(run.IsServer ? "ServiceStatus.Tcp_Stopped" : "ServiceStatus.Tcp_Disconnected");
            Publish(null, ConnectionEventType.Disconnected, message);
        }

        private void Release(Run run)
        {
            // 仅取走 _current 的线程可以进入这里。此后其它回调不能再修改 run.Peers。
            try { run.Listener?.Stop(); }
            catch (Exception ex) { _logger.LogWarning(ex, "TCP listener close failed"); }
            try { run.ConnectingClient?.Dispose(); }
            catch (Exception ex) { _logger.LogWarning(ex, "TCP pending connection close failed"); }
            foreach (var peer in run.Peers.Values)
            {
                try { peer.Dispose(); }
                catch (Exception ex) { _logger.LogWarning(ex, "TCP peer close failed: {Endpoint}", peer.Endpoint); }
            }
            if (run.IsServer)
            {
                // 清理投递也可能晚于重启。只移除已不属于当前连接的端点。
                DispatchClients(() =>
                {
                    for (int i = ConnectedClients.Count - 1; i >= 0; i--)
                    {
                        if (_current is not { IsServer: true } || !_current.Peers.ContainsKey(ConnectedClients[i]))
                            ConnectedClients.RemoveAt(i);
                    }
                });
            }
        }

        private bool IsCurrent(Run run)
        {
            lock (_gate) return _current == run;
        }

        private void Publish(Run? owner, ConnectionEventType type, string message, Exception? error = null, string? endpoint = null)
        {
            lock (_gate)
            {
                if (_current != owner) return;
            }
            StatusChanged?.Invoke(message);
            ConnectionStateChanged?.Invoke(this, new ConnectionEventArgs(type, message, error, endpoint));
        }

        private void DispatchClients(Action change)
        {
            void Apply()
            {
                lock (_gate) change();
            }
            if (_dispatcher.CheckAccess()) Apply();
            else _dispatcher.Post(Apply);
        }

        private Peer CreatePeer(Run run, TcpClient client)
        {
            var socket = client.Client;
            var endpoint = socket.RemoteEndPoint?.ToString() ?? LocalizationRegistry.Get("ServiceStatus.Tcp_Unknown");
            try
            {
                client.NoDelay = true;
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                if (OperatingSystem.IsWindows())
                {
                    socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
                    socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 3);
                }
            }
            catch (SocketException ex)
            {
                _logger.LogWarning(ex, "Failed to configure TCP KeepAlive");
            }
            return new Peer(client, endpoint, new TerminalFrameBuffer(
                bytes => OnFrame(run, client, endpoint, bytes),
                ex => _logger.LogError(ex, "TCP frame timer failed: {Endpoint}", endpoint)));
        }

        private async Task AcceptClientsAsync(Run run, TcpListener listener)
        {
            try
            {
                while (IsCurrent(run))
                {
                    var client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    Peer peer;
                    try
                    {
                        peer = CreatePeer(run, client);
                    }
                    catch (Exception ex)
                    {
                        client.Dispose();
                        _logger.LogWarning(ex, "TCP incoming connection closed during setup");
                        continue;
                    }
                    bool accepted;
                    lock (_gate) accepted = _current == run && run.Peers.TryAdd(peer.Endpoint, peer);
                    if (!accepted)
                    {
                        peer.Dispose();
                        continue;
                    }
                    await _dispatcher.InvokeAsync(() =>
                    {
                        lock (_gate)
                        {
                            if (_current != run || run.Peers.GetValueOrDefault(peer.Endpoint) != peer) return;
                            if (!ConnectedClients.Contains(peer.Endpoint)) ConnectedClients.Add(peer.Endpoint);
                        }
                    }).ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (_current != run || run.Peers.GetValueOrDefault(peer.Endpoint) != peer) continue;
                    }
                    Publish(run, ConnectionEventType.ClientConnected,
                        LocalizationRegistry.Get("ServiceStatus.Tcp_ClientConnected", peer.Endpoint), endpoint: peer.Endpoint);
                    _ = _operations.Track(ReceiveLoopAsync(run, peer));
                }
            }
            catch (Exception ex)
            {
                lock (_gate)
                {
                    if (_current != run) return;
                    _current = null;
                }
                Release(run);
                _logger.LogError(ex, "TCP accept failed");
                Publish(null, ConnectionEventType.Lost, LocalizationRegistry.Get("ServiceStatus.Tcp_AcceptError", ex.Message), ex);
            }
        }

        private async Task ReceiveLoopAsync(Run run, Peer peer)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(4096);
            try
            {
                var stream = peer.Client.GetStream();
                while (true)
                {
                    int count = await stream.ReadAsync(buffer.AsMemory(0, 4096)).ConfigureAwait(false);
                    if (count == 0) break;
                    peer.Frames.Append(buffer.AsSpan(0, count), _enableFrameBreak ? _frameBreakInterval : 0);
                }
            }
            catch (Exception ex)
            {
                if (IsCurrent(run) && ex is not ObjectDisposedException)
                    _logger.LogDebug(ex, "TCP receive ended: {Endpoint}", peer.Endpoint);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
                try
                {
                    peer.Frames.Flush();
                    if (IsCurrent(run)) peer.PublishText([], DataReceived, flush: true);
                }
                catch (Exception ex) { _logger.LogWarning(ex, "TCP final frame callback failed"); }
                RemovePeer(run, peer,
                    run.IsServer ? ConnectionEventType.ClientDisconnected : ConnectionEventType.Lost,
                    run.IsServer ? LocalizationRegistry.Get("ServiceStatus.Tcp_ClientDisconnectedEvt", peer.Endpoint)
                        : LocalizationRegistry.Get("ServiceStatus.Tcp_Disconnected"));
            }
        }

        private void RemovePeer(Run run, Peer peer, ConnectionEventType type, string message, Exception? error = null)
        {
            lock (_gate)
            {
                if (_current != run || run.Peers.GetValueOrDefault(peer.Endpoint) != peer) return;
                run.Peers.Remove(peer.Endpoint);
                if (!run.IsServer) _current = null;
            }
            peer.Dispose();
            if (run.IsServer)
            {
                DispatchClients(() =>
                {
                    if (_current is not { IsServer: true } || !_current.Peers.ContainsKey(peer.Endpoint))
                        ConnectedClients.Remove(peer.Endpoint);
                });
            }
            Publish(run.IsServer ? run : null, type, message, error, peer.Endpoint);
        }

        private void OnFrame(Run run, TcpClient client, string endpoint, byte[] bytes)
        {
            Peer? peer;
            lock (_gate)
            {
                if (_current != run || !run.Peers.TryGetValue(endpoint, out peer) || peer.Client != client) return;
            }
            BytesReceived?.Invoke(bytes);
            StatusChanged?.Invoke(LocalizationRegistry.Get("ServiceStatus.Tcp_ClientReceived", endpoint, bytes.Length));
            peer.PublishText(bytes, DataReceived);
        }

        public Task StopAsync()
        {
            Stop();
            return _operations.DrainAsync();
        }

        public void Dispose()
        {
            Stop(dispose: true);
            GC.SuppressFinalize(this);
        }
    }
}
