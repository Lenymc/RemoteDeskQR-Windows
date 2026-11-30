using System.Text.Json.Serialization;

namespace RemoteDesk.Core.Models;

/// <summary>
/// 每台主机的开机唤醒配置。走哪条中继是全局的（按 Id），这里只存这台主机的开关、MAC 与等待时长。
/// 老配置反序列化后 WakeOnLan 可能为 null，由 ConnectionProfile.AfterLoad 补一个默认值。
/// </summary>
public sealed class WakeOnLanSettings : ObservableObject
{
    private bool _enabled;
    private string _relayId = string.Empty;
    private string _macAddress = string.Empty;
    private int _waitSeconds = 180;

    /// <summary>连接前若探测不到 RDP，是否自动唤醒。默认关，避免老配置突然去开机。</summary>
    public bool Enabled
    {
        get => _enabled;
        set => Set(ref _enabled, value);
    }

    /// <summary>用哪条唤醒中继（WakeRelaySettings.Id）。空串 = 第一条。</summary>
    public string RelayId
    {
        get => _relayId;
        set => Set(ref _relayId, value ?? string.Empty);
    }

    /// <summary>目标网卡 MAC。接受 AA:BB:CC:DD:EE:FF / AA-BB-… / AABBCCDDEEFF 三种写法。</summary>
    public string MacAddress
    {
        get => _macAddress;
        set => Set(ref _macAddress, value ?? string.Empty);
    }

    /// <summary>唤醒后最多等多久（秒）RDP 上线。默认 180，上限 600。</summary>
    public int WaitSeconds
    {
        get => _waitSeconds;
        set => Set(ref _waitSeconds, Math.Clamp(value, 10, 600));
    }

    [JsonIgnore]
    public WakeRelaySettings? EffectiveRelay => WakeRelaySettings.FindRelay(_relayId);

    /// <summary>供界面显示的一行摘要。</summary>
    public string Summary => !_enabled
        ? "未启用"
        : string.IsNullOrWhiteSpace(_macAddress)
            ? "已启用 · 未填 MAC"
            : $"已启用 · {NormalizeMac(_macAddress) ?? _macAddress}";

    /// <summary>MAC 规范化为 AA:BB:CC:DD:EE:FF；非法返回 null。</summary>
    public static string? NormalizeMac(string? raw)
    {
        var text = (raw ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return null;
        }

        // 统一去掉分隔符，只留 12 个十六进制字符
        var hex = text.Replace(":", string.Empty).Replace("-", string.Empty).Replace(" ", string.Empty);
        if (hex.Length != 12)
        {
            return null;
        }

        foreach (var c in hex)
        {
            if (!Uri.IsHexDigit(c))
            {
                return null;
            }
        }

        return string.Join(':', Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2).ToUpperInvariant()));
    }

    /// <summary>配置校验，返回 null 表示可用。</summary>
    public string? Validate()
    {
        if (!_enabled)
        {
            return null;
        }

        if (NormalizeMac(_macAddress) is null)
        {
            return "MAC 地址格式不对，应形如 AA:BB:CC:DD:EE:FF";
        }

        if (WakeRelaySettings.FindRelay(_relayId) is null)
        {
            return "请先在「全局设置」里配置唤醒中继";
        }

        return null;
    }

    public WakeOnLanSettings Clone() => new()
    {
        Enabled = Enabled,
        RelayId = RelayId,
        MacAddress = MacAddress,
        WaitSeconds = WaitSeconds
    };
}
