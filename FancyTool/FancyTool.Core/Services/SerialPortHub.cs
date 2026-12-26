using Microsoft.Extensions.Logging;

namespace FancyToolAva.Services
{
    /// <summary>
    /// 单例 Hub：所有串口会话都由它创建与释放，页面关闭会话时端口句柄立即归还。
    /// </summary>
    public sealed class SerialPortHub : ISerialPortHub
    {
        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger<SerialPortHub> _logger;
        private readonly List<ISerialPortService> _sessions = [];
        private readonly object _gate = new();
        private bool _disposed;

        public SerialPortHub(ILoggerFactory loggerFactory, ILogger<SerialPortHub> logger)
        {
            _loggerFactory = loggerFactory;
            _logger = logger;
        }

        public IReadOnlyList<ISerialPortService> Sessions
        {
            get
            {
                lock (_gate)
                {
                    return _sessions.ToArray();
                }
            }
        }

        public string[] GetAvailablePorts() => SerialPortCatalog.GetPortNames();

        public ISerialPortService CreateSession()
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var session = new SerialPortSession(_loggerFactory.CreateLogger<SerialPortSession>());
                _sessions.Add(session);
                return session;
            }
        }

        public void ReleaseSession(ISerialPortService session)
        {
            lock (_gate)
            {
                if (!_sessions.Remove(session)) return;
            }
            DisposeSession(session);
        }

        private void DisposeSession(ISerialPortService session)
        {
            try
            {
                if (session is IDisposable disposable) disposable.Dispose();
                else session.Close();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Release serial session failed");
            }
        }

        public async Task DisconnectAllAsync()
        {
            ISerialPortService[] snapshot;
            lock (_gate)
            {
                snapshot = _sessions.ToArray();
            }
            await Task.WhenAll(snapshot.Select(DisconnectOneAsync)).ConfigureAwait(false);
        }

        private async Task DisconnectOneAsync(ISerialPortService session)
        {
            try { await session.StopAsync().ConfigureAwait(false); }
            catch (Exception ex) { _logger.LogWarning(ex, "Disconnect serial session failed"); }
        }

        public void RaiseStatus(string message)
        {
            _logger.LogDebug("Serial hub status: {Message}", message);
        }

        public void Dispose()
        {
            ISerialPortService[] snapshot;
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                snapshot = _sessions.ToArray();
                _sessions.Clear();
            }
            foreach (var session in snapshot)
            {
                DisposeSession(session);
            }
            _logger.LogInformation("SerialPortHub disposed ({Count} sessions)", snapshot.Length);
        }
    }
}
