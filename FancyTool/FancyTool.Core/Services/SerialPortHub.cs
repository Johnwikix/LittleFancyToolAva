using FancyToolAva.Models;
using Microsoft.Extensions.Logging;

namespace FancyToolAva.Services
{
    /// <summary>
    /// 单例 Hub，统一创建会话并在关闭完成后释放会话。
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
            ObjectDisposedException.ThrowIf(_disposed, this);
            var session = new SerialPortSession(_loggerFactory.CreateLogger<SerialPortSession>());
            lock (_gate)
            {
                _sessions.Add(session);
            }
            return session;
        }

        public void ReleaseSession(ISerialPortService session)
        {
            try
            {
                session.Close();
                if (session is IDisposable disposable)
                {
                    disposable.Dispose();
                }
                lock (_gate)
                {
                    _sessions.Remove(session);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Release serial session failed");
            }
        }

        public Task DisconnectAllAsync()
        {
            ISerialPortService[] snapshot;
            lock (_gate)
            {
                snapshot = _sessions.ToArray();
            }
            return Task.WhenAll(snapshot.Select(session => session.CloseAsync()));
        }

        public void RaiseStatus(string message)
        {
            foreach (var session in Sessions)
            {
                // 会话自身会通过 StatusChanged 广播，这里仅保持接口可扩展。
                _ = session;
            }
            _logger.LogDebug("Serial hub status: {Message}", message);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            ISerialPortService[] snapshot;
            lock (_gate)
            {
                snapshot = _sessions.ToArray();
                _sessions.Clear();
            }
            foreach (var session in snapshot)
            {
                try
                {
                    session.Close();
                    if (session is IDisposable disposable)
                    {
                        disposable.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Dispose serial session failed");
                }
            }
            _logger.LogInformation("SerialPortHub disposed ({Count} sessions)", snapshot.Length);
        }
    }
}
