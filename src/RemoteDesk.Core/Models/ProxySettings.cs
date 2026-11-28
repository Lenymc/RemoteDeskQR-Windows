using System.Text.Json.Serialization;
using RemoteDesk.Core.Security;

namespace RemoteDesk.Core.Models;

/// <summary>HTTP / SOCKS 代理配置。密码以 DPAPI 密文落盘，内存中保留明文供连接时使用。</summary>
public sealed class ProxySettings : ObservableObject
{
    /// <summary>
    /// 全局代理列表（UiState.GlobalProxies）的应用级引用，供「使用全局代理」的主机在
    /// ProxySummary 等只读展示里按 Id 取值。Core 层不依赖 App 层的 UiState，只能这样倒挂。
    /// </summary>
    public static IReadOnlyList<ProxySettings> GlobalProxies { get; set; } = Array.Empty<ProxySettings>();

    /// <summary>
    /// 按 Id 找全局代理；Id 为空（老配置只记了「用全局」没记用哪个）时退回列表第一个，
    /// 保持改造前的行为。找不到返回 null，由调用方决定回退策略。
    /// </summary>
    public static ProxySettings? FindGlobal(string? id)
    {
        var list = GlobalProxies;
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

    /// <summary>全局代理在列表里的序号（1 起），用于「全局代理 1 / 2」这种显示名。找不到返回 0。</summary>
    public int GlobalIndexOf()
    {
        var list = GlobalProxies;
        for (var i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], this))
            {
                return i + 1;
            }
        }

        return 0;
    }

    private string _id = Guid.NewGuid().ToString("N");

    /// <summary>稳定标识：主机「使用全局代理」时记的是这个 Id，删掉/重排代理都不会串。</summary>
    public string Id
    {
        get => _id;
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            Set(ref _id, value);
        }
    }

    private string? _name;

    /// <summary>
    /// 自定义名称（可空）。留空时显示名按列表序号生成「全局代理 N」；
    /// 填了就一律用填的，列表、标签、主机卡片都跟着走。
    /// </summary>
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

    /// <summary>显示名：填了自定义名称就用它，否则「全局代理 N」，序号取自当前列表位置。</summary>
    [JsonIgnore]
    public string DisplayName =>
        !string.IsNullOrWhiteSpace(_name)
            ? _name!
            : GlobalIndexOf() is var index and > 0 ? $"全局代理 {index}" : "全局代理";

    private ProxyType _type = ProxyType.None;
    private string _host = string.Empty;
    private int _port = 1080;
    private string _userName = string.Empty;
    private string _password = string.Empty;
    private int _connectTimeoutSeconds = 15;

    public ProxyType Type
    {
        get => _type;
        set
        {
            if (Set(ref _type, value))
            {
                // 只在端口还是「未改过的默认值」时才自动纠正，避免覆盖用户手填的端口
                var defaultish = Port is 0 or 1080 or 8080 or 3128 or 10800;
                if (defaultish)
                {
                    if (value is ProxyType.Socks5 or ProxyType.Socks4)
                    {
                        Port = 1080;
                    }
                    else if (value == ProxyType.HttpConnect)
                    {
                        Port = 8080;
                    }
                }

                Raise(nameof(IsProxyEnabled));
                Raise(nameof(RequiresPassword));
            }
        }
    }

    [JsonIgnore]
    public bool IsProxyEnabled => Type != ProxyType.None;

    /// <summary>SOCKS4 只用 USERID，不需要密码；HTTP/SOCKS5 支持密码认证。</summary>
    [JsonIgnore]
    public bool RequiresPassword => Type is ProxyType.HttpConnect or ProxyType.Socks5;

    public string Host
    {
        get => _host;
        set => Set(ref _host, value ?? string.Empty);
    }

    public int Port
    {
        get => _port;
        set => Set(ref _port, value);
    }

    public string UserName
    {
        get => _userName;
        set => Set(ref _userName, value ?? string.Empty);
    }

    /// <summary>明文密码，仅存在于内存，不序列化。</summary>
    [JsonIgnore]
    public string Password
    {
        get => _password;
        set => Set(ref _password, value ?? string.Empty);
    }

    /// <summary>DPAPI 密文，仅用于落盘。</summary>
    public string ProtectedPassword
    {
        get => DpapiProtector.Protect(_password);
        set => _password = DpapiProtector.Unprotect(value);
    }

    /// <summary>
    /// 连接与握手超时（秒）。界面不再暴露：目标域名一律交给代理解析，超时按固定 15 秒走，
    /// 字段保留只是为了老 ui.json / profiles.json 里已有的值能被读出来，别再改回去。
    /// </summary>
    public int ConnectTimeoutSeconds
    {
        get => _connectTimeoutSeconds;
        set => Set(ref _connectTimeoutSeconds, Math.Clamp(value, 3, 120));
    }

    public ProxySettings Clone() => new()
    {
        _id = Guid.NewGuid().ToString("N"),
        _name = _name,
        _type = _type,
        _host = _host,
        _port = _port,
        _userName = _userName,
        _password = _password,
        _connectTimeoutSeconds = _connectTimeoutSeconds
    };

    /// <summary>一行式摘要（「直连」「SOCKS5 host:port」），列表与卡片展示用。</summary>
    [JsonIgnore]
    public string Summary => Type switch
    {
        ProxyType.None => "直连",
        ProxyType.HttpConnect => $"HTTP {Host}:{Port}",
        ProxyType.Socks5 => $"SOCKS5 {Host}:{Port}",
        ProxyType.Socks4 => $"SOCKS4 {Host}:{Port}",
        _ => "直连"
    };
}
