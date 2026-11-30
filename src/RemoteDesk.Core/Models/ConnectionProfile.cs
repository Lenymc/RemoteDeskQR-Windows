using System.Text.Json.Serialization;
using RemoteDesk.Core.Security;

namespace RemoteDesk.Core.Models;

/// <summary>
/// 一个远程桌面连接配置：目标主机、凭据、代理、显示与重定向选项。
/// </summary>
public sealed class ConnectionProfile : ObservableObject
{
    private string _id = Guid.NewGuid().ToString("N");
    private string _name = "新建连接";
    private string _host = string.Empty;
    private int _port = 3389;
    private string _userName = string.Empty;
    private string _domain = string.Empty;
    private string _password = string.Empty;
    private string _note = string.Empty;
    private string _loopbackAddress = string.Empty;
    private bool _savePasswordToCredentialStore;
    private bool _isRunning;
    private string _cardColor = string.Empty;
    private ProxySettings _proxy = new();
    private RdpOptions _options = new();
    private bool _useGlobalProxy;
    private string _globalProxyId = string.Empty;
    private WakeOnLanSettings _wakeOnLan = new();

    /// <summary>本连接是否有活动会话。仅用于界面状态点，不参与序列化。</summary>
    [JsonIgnore]
    public bool IsRunning
    {
        get => _isRunning;
        set => Set(ref _isRunning, value);
    }

    public string Id
    {
        get => _id;
        set
        {
            if (Set(ref _id, value ?? string.Empty))
            {
                Raise(nameof(CardColorHex));
            }
        }
    }

    /// <summary>
    /// 首页九宫格卡片的背景色（#RRGGBB）。留空表示「自动」：按主机 Id 取一个稳定颜色。
    /// </summary>
    public string CardColor
    {
        get => _cardColor;
        set
        {
            if (Set(ref _cardColor, value ?? string.Empty))
            {
                Raise(nameof(CardColorHex));
            }
        }
    }

    /// <summary>卡片实际用的背景色，直接绑到 Border.Background（WPF 会把 #RRGGBB 转成画刷）。</summary>
    [JsonIgnore]
    public string CardColorHex => CardColors.Resolve(_cardColor, _id);

    public string Name
    {
        get => _name;
        set
        {
            if (Set(ref _name, value ?? string.Empty))
            {
                Raise(nameof(DisplayTitle));
            }
        }
    }

    /// <summary>目标主机 IP 或域名（可以是内网地址，由代理去解析）。</summary>
    public string Host
    {
        get => _host;
        set
        {
            if (Set(ref _host, value ?? string.Empty))
            {
                Raise(nameof(TargetEndpoint));
                Raise(nameof(DisplayTitle));
                Raise(nameof(IsConfigured));
            }
        }
    }

    public int Port
    {
        get => _port;
        set
        {
            if (Set(ref _port, Math.Clamp(value, 1, 65535)))
            {
                Raise(nameof(TargetEndpoint));
                Raise(nameof(DisplayTitle));
            }
        }
    }

    public string UserName
    {
        get => _userName;
        set
        {
            if (Set(ref _userName, value ?? string.Empty))
            {
                Raise(nameof(CredentialUserName));
                Raise(nameof(EffectiveDomain));
            }
        }
    }

    public string Domain
    {
        get => _domain;
        set
        {
            if (Set(ref _domain, value ?? string.Empty))
            {
                Raise(nameof(CredentialUserName));
                Raise(nameof(EffectiveDomain));
            }
        }
    }

    /// <summary>明文密码，仅存在于内存。</summary>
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

    public string Note
    {
        get => _note;
        set => Set(ref _note, value ?? string.Empty);
    }

    /// <summary>
    /// 本连接专用的回环入口地址（127.0.0.2 ~ 127.0.0.254）。
    /// 每个连接用不同地址，Windows 凭据管理器里的 TERMSRV/&lt;地址&gt; 条目才能互不覆盖。
    /// </summary>
    public string LoopbackAddress
    {
        get => _loopbackAddress;
        set
        {
            if (Set(ref _loopbackAddress, value ?? string.Empty))
            {
                Raise(nameof(EffectiveLoopbackAddress));
                Raise(nameof(CredentialTarget));
            }
        }
    }

    /// <summary>实际用于监听与连接的回环地址；未分配时退回 127.0.0.1。</summary>
    [JsonIgnore]
    public string EffectiveLoopbackAddress =>
        string.IsNullOrWhiteSpace(_loopbackAddress) ? "127.0.0.1" : _loopbackAddress;

    /// <summary>该连接在 Windows 凭据管理器中的目标名，例如 TERMSRV/127.0.0.5。</summary>
    [JsonIgnore]
    public string CredentialTarget => WindowsCredentialStore.RdpTarget(EffectiveLoopbackAddress);

    /// <summary>
    /// 是否把密码写入 Windows 凭据管理器，使 mstsc 连接时免去手输密码。
    /// 注意：凭据一旦写入，任何以当前 Windows 用户身份运行的程序都能读回明文。
    /// </summary>
    public bool SavePasswordToCredentialStore
    {
        get => _savePasswordToCredentialStore;
        set
        {
            if (Set(ref _savePasswordToCredentialStore, value))
            {
                Raise(nameof(CredentialUserName));
            }
        }
    }

    /// <summary>写入凭据时使用的用户名，域账户组合成 DOMAIN\user 形式。</summary>
    [JsonIgnore]
    public string CredentialUserName
    {
        get
        {
            var user = UserName?.Trim() ?? string.Empty;
            if (user.Length == 0 || user.Contains('\\') || user.Contains('@'))
            {
                return user;
            }

            var domain = Domain?.Trim() ?? string.Empty;
            return domain.Length == 0 ? user : $"{domain}\\{user}";
        }
    }

    /// <summary>
    /// 传给 RDP 引擎的域。用户名本身已带域（<c>CORP\user</c> 或 UPN）时返回空，
    /// 否则引擎会把两处域拼在一起，登录必然失败。
    /// </summary>
    [JsonIgnore]
    public string EffectiveDomain
    {
        get
        {
            var user = UserName?.Trim() ?? string.Empty;
            if (user.Length == 0 || user.Contains('\\') || user.Contains('@'))
            {
                return string.Empty;
            }

            return Domain?.Trim() ?? string.Empty;
        }
    }

    public ProxySettings Proxy
    {
        get => _proxy;
        set
        {
            if (Set(ref _proxy, value))
            {
                Raise(nameof(DisplayTitle));
                Raise(nameof(ProxySummary));
            }
        }
    }

    /// <summary>
    /// true = 本机连接走「全局设置」里配的全局代理，本条 Proxy 配置只作备份；
    /// false = 用本条自己的代理配置（旧行为，老配置反序列化后就是 false）。
    /// </summary>
    public bool UseGlobalProxy
    {
        get => _useGlobalProxy;
        set
        {
            if (Set(ref _useGlobalProxy, value))
            {
                Raise(nameof(ProxySummary));
            }
        }
    }

    /// <summary>
    /// 用哪一条全局代理（ProxySettings.Id）。空串 = 老配置或没选过，按「全局代理列表的第一个」走。
    /// </summary>
    public string GlobalProxyId
    {
        get => _globalProxyId;
        set
        {
            if (Set(ref _globalProxyId, value ?? string.Empty))
            {
                Raise(nameof(ProxySummary));
            }
        }
    }

    /// <summary>实际用于建链的代理：勾了「使用全局代理」就按 Id 取全局列表里的那条，否则取本条的。</summary>
    [JsonIgnore]
    public ProxySettings EffectiveProxy => UseGlobalProxy
        ? ProxySettings.FindGlobal(_globalProxyId) ?? _proxy
        : _proxy;

    public RdpOptions Options
    {
        get => _options;
        set => Set(ref _options, value);
    }

    /// <summary>连接前唤醒主机的配置（默认关；老配置反序列化后由 AfterLoad 补默认值）。</summary>
    public WakeOnLanSettings WakeOnLan
    {
        get => _wakeOnLan;
        set
        {
            if (Set(ref _wakeOnLan, value))
            {
                Raise(nameof(WakeSummary));
            }
        }
    }

    [JsonIgnore]
    public string WakeSummary => _wakeOnLan?.Summary ?? "未启用";

    [JsonIgnore]
    public string TargetEndpoint => string.IsNullOrWhiteSpace(Host) ? "未设置目标" : $"{Host}:{Port}";

    [JsonIgnore]
    public string DisplayTitle => string.IsNullOrWhiteSpace(Name) ? TargetEndpoint : Name;

    [JsonIgnore]
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Host);

    [JsonIgnore]
    public string ProxySummary => UseGlobalProxy
        ? ProxySettings.FindGlobal(_globalProxyId) is { } g
            ? g.IsProxyEnabled
                ? $"{g.DisplayName}（{g.Summary}）"
                : $"{g.DisplayName}（未启用，直连）"
            : "全局代理（未配置）"
        : Proxy.Summary;

    /// <summary>反序列化后调用，补全集合内的默认值并刷新派生属性。</summary>
    public void AfterLoad()
    {
        Proxy ??= new ProxySettings();
        Options ??= new RdpOptions();
        WakeOnLan ??= new WakeOnLanSettings();
        Raise(nameof(DisplayTitle));
        Raise(nameof(TargetEndpoint));
        Raise(nameof(ProxySummary));
        Raise(nameof(IsConfigured));
        Raise(nameof(EffectiveLoopbackAddress));
        Raise(nameof(CredentialTarget));
        Raise(nameof(CredentialUserName));
        Raise(nameof(CardColorHex));
        Raise(nameof(WakeSummary));
    }

    /// <summary>全局代理配置变了：走全局代理的主机摘要要跟着刷新。</summary>
    public void RefreshProxySummary() => Raise(nameof(ProxySummary));

    /// <summary>
    /// 值快照：进配置页时留一份，点「取消」时用它把表单恢复原样。
    /// Id 与回环地址照样复制 —— 恢复时不能换身份，否则会话、凭据都对不上。
    /// </summary>
    public ConnectionProfile Snapshot() => new()
    {
        Id = Id,
        Name = Name,
        Host = Host,
        Port = Port,
        UserName = UserName,
        Domain = Domain,
        Password = Password,
        Note = Note,
        LoopbackAddress = LoopbackAddress,
        SavePasswordToCredentialStore = SavePasswordToCredentialStore,
        CardColor = CardColor,
        Proxy = Proxy.Clone(),
        Options = Options.Clone(),
        UseGlobalProxy = UseGlobalProxy,
        GlobalProxyId = GlobalProxyId,
        WakeOnLan = WakeOnLan.Clone()
    };

    /// <summary>用快照覆盖自身的可编辑字段（Id 与回环地址保持当前值），供「取消」丢弃未保存的修改。</summary>
    public void RestoreFrom(ConnectionProfile snapshot)
    {
        if (ReferenceEquals(this, snapshot))
        {
            return;
        }

        Name = snapshot.Name;
        Host = snapshot.Host;
        Port = snapshot.Port;
        UserName = snapshot.UserName;
        Domain = snapshot.Domain;
        Password = snapshot.Password;
        Note = snapshot.Note;
        LoopbackAddress = snapshot.LoopbackAddress;
        SavePasswordToCredentialStore = snapshot.SavePasswordToCredentialStore;
        CardColor = snapshot.CardColor;
        Proxy = snapshot.Proxy.Clone();
        Options = snapshot.Options.Clone();
        UseGlobalProxy = snapshot.UseGlobalProxy;
        GlobalProxyId = snapshot.GlobalProxyId;
        WakeOnLan = snapshot.WakeOnLan.Clone();
    }

    public ConnectionProfile CloneAsNew(string newName)
    {
        var copy = new ConnectionProfile
        {
            Name = newName,
            Host = Host,
            Port = Port,
            UserName = UserName,
            Domain = Domain,
            Password = Password,
            Note = Note,
            // 回环地址刻意不复制：副本要拿一个自己的地址，否则两条配置会争用同一份凭据
            SavePasswordToCredentialStore = SavePasswordToCredentialStore,
            CardColor = CardColor,
            Proxy = Proxy.Clone(),
            UseGlobalProxy = UseGlobalProxy,
            GlobalProxyId = GlobalProxyId,
            Options = Options.Clone(),
            WakeOnLan = WakeOnLan.Clone()
        };
        return copy;
    }
}
