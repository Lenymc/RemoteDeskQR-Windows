using System.Text.Json.Serialization;

namespace RemoteDesk.Core.Models;

/// <summary>
/// 唤醒中继：一台能发开机魔包的 Debian 服务器（本方案跑 daltonbr/wol-server）。
/// 客户端不直连它，而是经主机正在用的那条代理（SOCKS5）打通到 服务地址:端口。
/// 存进 %APPDATA%\RemoteDesk\ui.json，全局共享，主机只记 Id。
/// </summary>
public sealed class WakeRelaySettings : ObservableObject
{
    /// <summary>应用级引用：供「使用唤醒」的主机在只读展示里按 Id 取值。Core 层不依赖 App 层，只能倒挂。</summary>
    public static IReadOnlyList<WakeRelaySettings> GlobalRelays { get; set; } = Array.Empty<WakeRelaySettings>();

    /// <summary>按 Id 找中继；空 Id（老配置或没选过）退回第一条，找不到也退回第一条。</summary>
    public static WakeRelaySettings? FindRelay(string? id)
    {
        var list = GlobalRelays;
        if (list.Count == 0)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            return list[0];
        }

        foreach (var item in list)
        {
            if (string.Equals(item.Id, id, StringComparison.Ordinal))
            {
                return item;
            }
        }

        return list[0];
    }

    private string _id = Guid.NewGuid().ToString("N");
    private string? _name;
    private string _host = string.Empty;
    private int _port = 17880;
    // 默认有限广播；实际使用时按目标网段的广播地址填（如 /24 的 x.x.x.255）
    private string _broadcastAddress = "255.255.255.255";
    private string _servicePath = "/wake";
    private int _httpTimeoutSeconds = 15;

    /// <summary>稳定标识：主机记的是这个 Id，删掉/重排中继都不会串。</summary>
    public string Id
    {
        get => _id;
        set
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                Set(ref _id, value);
            }
        }
    }

    /// <summary>自定义名称；留空显示「唤醒中继 N」。</summary>
    public string? Name
    {
        get => _name;
        set
        {
            if (Set(ref _name, string.IsNullOrWhiteSpace(value) ? null : value.Trim()))
            {
                Raise(nameof(DisplayName));
            }
        }
    }

    [JsonIgnore]
    public string DisplayName =>
        !string.IsNullOrWhiteSpace(_name)
            ? _name!
            : GlobalIndexOf() is var index and > 0 ? $"唤醒中继 {index}" : "唤醒中继";

    /// <summary>中继在列表里的序号（1 起），用于生成默认显示名。</summary>
    public int GlobalIndexOf()
    {
        var list = GlobalRelays;
        for (var i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], this))
            {
                return i + 1;
            }
        }

        return 0;
    }

    /// <summary>Debian 服务器地址。可填内网 IP 或域名——SOCKS5 会把域名交给代理端解析，本机 DNS 不必认识它。</summary>
    public string Host
    {
        get => _host;
        set
        {
            if (Set(ref _host, value ?? string.Empty))
            {
                Raise(nameof(Summary));
            }
        }
    }

    /// <summary>中继 HTTP 端口。daltonbr/wol-server 默认 5000，本方案部署为 17880。</summary>
    public int Port
    {
        get => _port;
        set
        {
            if (Set(ref _port, Math.Clamp(value, 1, 65535)))
            {
                Raise(nameof(Summary));
            }
        }
    }

    /// <summary>
    /// 开机魔包的目标广播地址（如 192.168.1.255）。daltonbr/wol-server 的 /wake 必须带 ip 参数，
    /// 只给 MAC 不够。留 255.255.255.255 时由服务器按默认路由发。
    /// </summary>
    public string BroadcastAddress
    {
        get => _broadcastAddress;
        set => Set(ref _broadcastAddress, value ?? string.Empty);
    }

    /// <summary>唤醒接口路径，默认 /wake。</summary>
    public string ServicePath
    {
        get => _servicePath;
        set => Set(ref _servicePath, string.IsNullOrWhiteSpace(value) ? "/wake" : value.Trim());
    }

    /// <summary>HTTP 读取超时（秒）；只算打通后的请求/响应，不含代理建链。</summary>
    public int HttpTimeoutSeconds
    {
        get => _httpTimeoutSeconds;
        set => Set(ref _httpTimeoutSeconds, Math.Clamp(value, 3, 120));
    }

    [JsonIgnore]
    public string Summary => string.IsNullOrWhiteSpace(_host)
        ? "未设置地址"
        : $"{_host}:{_port} · 广播 {_broadcastAddress}";

    /// <summary>配置校验，返回 null 表示可用。</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(_host))
        {
            return "请填写唤醒中继地址";
        }

        if (_port is < 1 or > 65535)
        {
            return "唤醒中继端口必须在 1~65535 之间";
        }

        if (!System.Net.IPAddress.TryParse(_broadcastAddress?.Trim(), out var ip)
            || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return "广播地址必须是 IPv4 地址（如 192.168.1.255）";
        }

        return null;
    }

    public WakeRelaySettings Clone() => new()
    {
        Id = Id,
        Name = Name,
        Host = Host,
        Port = Port,
        BroadcastAddress = BroadcastAddress,
        ServicePath = ServicePath,
        HttpTimeoutSeconds = HttpTimeoutSeconds
    };
}
