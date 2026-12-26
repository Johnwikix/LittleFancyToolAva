namespace FancyToolAva.Models
{
    /// <summary>不可变日志项可同时供界面显示和后台快照导出。按需格式化，跳过未显示即被淘汰的行。</summary>
    public sealed class LogEntry(LogKind kind, string text)
    {
        private string? _timestampText;

        public LogKind Kind { get; } = kind;
        public string Text { get; } = text;
        public DateTime Timestamp { get; } = DateTime.Now;
        public string TimestampText => _timestampText ??= Timestamp.ToString("HH:mm:ss.fff");

        public string Tag => Kind switch
        {
            LogKind.Tx => "TX",
            LogKind.Rx => "RX",
            LogKind.Error => "ERR",
            LogKind.Warn => "WARN",
            LogKind.System => "SYS",
            _ => "INFO"
        };
    }
}
