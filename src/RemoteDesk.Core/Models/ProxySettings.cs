using System.Text.Json.Serialization;
using RemoteDesk.Core.Security;

namespace RemoteDesk.Core.Models;

/// <summary>HTTP / SOCKS 代理配置。密码以 DPAPI 密文落盘，内存中保留明文供连接时使用。</summary>
public sealed class ProxySettings : ObservableObject
{
    /// <summary>
    /// 全局代理（UiState.GlobalProxy）的应用级引用，供「使用全局代理」的主机在
    /// ProxySummary 等只读展示里取值。Core 层不依赖 App 层的 UiState，只能这样倒挂。
    /// </summary>
    public static ProxySettings? GlobalFallback { get; set; }

    private ProxyType _type = ProxyType.None;
    private string _host = string.Empty;
    private int _port = 1080;
    private string _userName = string.Empty;
    private string _password = string.Empty;
    private bool _remoteDns = true;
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
    /// true = 由代理解析目标域名（把域名交给代理，适合目标在内网、本地 DNS 解析不到的场景）。
    /// false = 本地先解析成 IP 再连（HTTP 代理不支持域名时用，且需要本地能解析）。
    /// </summary>
    public bool RemoteDns
    {
        get => _remoteDns;
        set => Set(ref _remoteDns, value);
    }

    public int ConnectTimeoutSeconds
    {
        get => _connectTimeoutSeconds;
        set => Set(ref _connectTimeoutSeconds, Math.Clamp(value, 3, 120));
    }

    public ProxySettings Clone() => new()
    {
        _type = _type,
        _host = _host,
        _port = _port,
        _userName = _userName,
        _password = _password,
        _remoteDns = _remoteDns,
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
