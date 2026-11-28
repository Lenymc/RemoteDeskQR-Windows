using RemoteDesk.Core.Tunnel;

namespace RemoteDesk.App.ViewModels;

public sealed class LogEntry
{
    public DateTime Timestamp { get; init; } = DateTime.Now;

    public TunnelLogLevel Level { get; init; }

    public string Message { get; init; } = string.Empty;

    public string TimeText => Timestamp.ToString("HH:mm:ss");

    public string LevelText => Level switch
    {
        TunnelLogLevel.Warning => "警告",
        TunnelLogLevel.Error => "错误",
        _ => "信息"
    };

    public string LevelColor => Level switch
    {
        TunnelLogLevel.Warning => "#B45309",
        TunnelLogLevel.Error => "#DC2626",
        _ => "#4B5563"
    };
}
