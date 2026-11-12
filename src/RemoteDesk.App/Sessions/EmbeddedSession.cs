using System.Windows.Threading;
using RemoteDesk.App.Interop;
using RemoteDesk.Core.Models;
using RemoteDesk.Core.Proxy;
using RemoteDesk.Core.Tunnel;

namespace RemoteDesk.App.Sessions;

public enum RemoteSessionState
{
    Connecting,
    Connected,
    Disconnected,
    Failed
}

/// <summary>
/// 一条内嵌的远程桌面会话：本地隧道 + mstscax.dll 的 RDP 控件。
///
/// 数据流与之前完全一致 —— 控件连 127.0.0.x 上的本地隧道，隧道再经
/// HTTP CONNECT / SOCKS 代理转发到目标 3389。区别只是「画面往哪儿画」：
/// 以前交给独立进程的 mstsc 窗口，现在画在自己的标签页里。
///
/// 顺带解决了一个老问题：内嵌模式下密码可以直接通过 ClearTextPassword 交给控件，
/// 不必再写进 Windows 凭据管理器（也就没有 TERMSRV 条目被覆盖的顾虑）。
/// </summary>
public sealed class EmbeddedSession : IAsyncDisposable
{
    private readonly Action<TunnelLogLevel, string> _log;
    private readonly DispatcherTimer _watch;
    private TunnelServer? _tunnel;
    private bool _wasConnected;
    private bool _connectIssued;
    private int _resizeFailures;
    private bool _resizeWarned;
    private int _displayWidth;
    private int _displayHeight;

    private EmbeddedSession(ConnectionProfile profile, RdpActiveXHost host, TunnelServer tunnel,
        Action<TunnelLogLevel, string> log)
    {
        Profile = profile;
        Host = host;
        _tunnel = tunnel;
        _log = log;
        LocalEndpoint = $"{tunnel.BindAddress}:{tunnel.LocalPort}";

        _watch = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(700)
        };
        _watch.Tick += OnWatchTick;
    }

    public ConnectionProfile Profile { get; }

    public RdpActiveXHost Host { get; }

    public string LocalEndpoint { get; }

    public RemoteSessionState State { get; private set; } = RemoteSessionState.Connecting;

    public string StatusText { get; private set; } = "正在连接…";

    public event EventHandler? StateChanged;

    /// <summary>
    /// 建好「隧道 + 控件」但先不发起连接。
    /// 必须等控件真正挂进窗口（有了 HWND）之后再 Connect，否则部分系统上会静默失败。
    /// </summary>
    public static EmbeddedSession Create(ConnectionProfile profile, Action<TunnelLogLevel, string> log)
    {
        // 先确认本机有可用的内嵌控件，再启动隧道。
        // AxHost 是在挂进窗口、创建句柄时才真正 CoCreateInstance，等那时候失败就来不及
        // 回退到旧版本了；而且探测失败时也不该留下一个已经监听的本地隧道。
        var host = RdpActiveXHost.Create();
        log(TunnelLogLevel.Info,
            $"内嵌 RDP 控件：{RdpControlProbe.SelectedClsid}（已通过实际激活探测）");

        TunnelServer tunnel;
        try
        {
            var connector = ProxyConnectorFactory.Create(profile.Proxy);
            tunnel = TunnelServer.Start(connector, profile.Host, profile.Port, 0,
                profile.EffectiveLoopbackAddress);
        }
        catch
        {
            host.Dispose();
            throw;
        }

        tunnel.Log += (_, e) => log(e.Level, e.Message);
        return new EmbeddedSession(profile, host, tunnel, log);
    }

    public void Connect()
    {
        // 关键：AxHost 必须真的建出窗口并完成 OLE 激活之后，Connect() 才会拨号。
        // 在 WPF 的 WindowsFormsHost 里，子窗口要到「挂进可见的布局」之后才创建，
        // 比纯 WinForms 晚得多，所以这里等它就绪，而不是假定调用时已经好了。
        _connectGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Host.HandleCreated += OnHostHandleCreated;
        _ = WaitForControlAsync();
    }

    private TaskCompletionSource<bool>? _connectGate;

    private void OnHostHandleCreated(object? sender, EventArgs e)
    {
        // 句柄有了，但 COM 对象可能还差一点点（OLE 激活在同一轮消息里完成）。
        if (Host.IsReady)
        {
            _connectGate?.TrySetResult(true);
        }
    }

    /// <summary>
    /// 等控件就绪。句柄事件 + 轮询双保险：句柄事件偶尔会因为订阅时机而错过，
    /// 轮询兜住这种竞态；超过 8 秒仍不成就报明确的失败，而不是静默黑屏。
    /// </summary>
    private async Task WaitForControlAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);

        while (DateTime.UtcNow < deadline)
        {
            if (Host.IsReady)
            {
                break;
            }

            await Task.Delay(100).ConfigureAwait(true);
        }

        Host.HandleCreated -= OnHostHandleCreated;

        if (!Host.IsReady)
        {
            Fail($"远程桌面控件无法创建窗口（句柄={Host.IsHandleCreated}，"
                 + $"控件对象={(Host.Ocx is null ? "null" : "ok")}），无法发起连接。");
            return;
        }

        if (State != RemoteSessionState.Connecting || _connectIssued)
        {
            return;
        }

        try
        {
            ConfigureAndConnect();
        }
        catch (Exception ex)
        {
            Fail($"发起连接失败：{ex.Message}");
        }
    }

    private void ConfigureAndConnect()
    {
        if (_connectIssued)
        {
            return;
        }

        var ocx = Host.Ocx ?? throw new InvalidOperationException("远程桌面控件尚未创建完成。");
        Configure(Profile, _tunnel ?? throw new InvalidOperationException("隧道未就绪。"));

        if (!ComDyn.TryInvoke(ocx, "Connect"))
        {
            throw new InvalidOperationException("调用远程桌面控件的 Connect() 失败。");
        }

        _connectIssued = true;
        _watch.Start();
    }

    /// <summary>连接阶段就失败了：只改状态，供标签页显示错误。</summary>
    public void Fail(string message)
    {
        _watch.Stop();
        State = RemoteSessionState.Failed;
        StatusText = message;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 按控件当前的像素尺寸决定远端分辨率；控件还没布局好时退回配置里的值。
    /// </summary>
    private (int Width, int Height) ResolveDisplaySize()
    {
        var o = Profile.Options;

        if (!o.DynamicResolution)
        {
            return (ClampDimension(o.DesktopWidth), ClampDimension(o.DesktopHeight));
        }

        var size = Host.ClientSize;

        if (size.Width >= MinDimension && size.Height >= MinDimension)
        {
            return (ClampDimension(size.Width), ClampDimension(size.Height));
        }

        return (ClampDimension(o.DesktopWidth), ClampDimension(o.DesktopHeight));
    }

    private const int MinDimension = 200;
    private const int MaxDimension = 8192;

    private static int ClampDimension(int value) => Math.Clamp(value, MinDimension, MaxDimension);

    /// <summary>
    /// 窗口/标签页尺寸变化后，把远端分辨率改成新的控件尺寸。
    ///
    /// 走控件的 UpdateSessionDisplaySettings —— 它能在**不断开连接**的前提下让远端
    /// 重新协商分辨率（mstsc 拖动窗口边框时的效果）。注意这个方法在 IDispatch 上是
    /// 7 个参数（文档只写了 6 个），第 7 个传 0 即可。
    ///
    /// 老系统上该接口可能不存在或失败，此时退回「按比例拉伸」（SmartSizing 已开启），
    /// 只是画面会有轻微变形，不会黑屏。
    /// </summary>
    public void UpdateDisplaySize(int width, int height)
    {
        var w = ClampDimension(width);
        var h = ClampDimension(height);

        if (w == _displayWidth && h == _displayHeight)
        {
            return;
        }

        _displayWidth = w;
        _displayHeight = h;

        // 未开启「动态分辨率」时保持配置里写死的分辨率，画面按比例缩放。
        if (!Profile.Options.DynamicResolution)
        {
            return;
        }

        // 还没连上：值先记着，Connect 时会用新值发起会话。
        if (State != RemoteSessionState.Connected)
        {
            return;
        }

        if (Host.Ocx is not { } ocx)
        {
            return;
        }

        if (ComDyn.TryInvoke7(ocx, "UpdateSessionDisplaySettings", w, h, w, h, 100, 100, 0))
        {
            _resizeFailures = 0;
            return;
        }

        // 失败不能一票否决：连接刚建立、远端正在切换桌面时这一下经常打不进去。
        // 早期实现第一次失败就永久关掉动态分辨率，于是整场会话都退化成「缩放 + 留黑边」，
        // 远端任务栏被压到画面底边，看着就像本地状态栏花了。
        _resizeFailures++;

        if (_resizeFailures >= 3 && !_resizeWarned)
        {
            _resizeWarned = true;
            _log(TunnelLogLevel.Warning,
                "远端连续拒绝动态改分辨率，窗口缩放后画面将按比例缩放显示（不再黑边裁切）。");
        }
    }

    /// <summary>
    /// 连接刚建立时补一次分辨率同步：Connect 之前设在控件上的 DesktopWidth/Height
    /// 有时不会真正下发到远端，这里在 Connected 之后强推一次，保证远端画布与控件一致。
    /// </summary>
    private void ReapplyDisplaySize()
    {
        if (State != RemoteSessionState.Connected
            || !Profile.Options.DynamicResolution
            || Host.Ocx is not { } ocx
            || _displayWidth < MinDimension
            || _displayHeight < MinDimension)
        {
            return;
        }

        if (ComDyn.TryInvoke7(ocx, "UpdateSessionDisplaySettings",
                _displayWidth, _displayHeight, _displayWidth, _displayHeight, 100, 100, 0))
        {
            _resizeFailures = 0;
        }
    }

    /// <summary>
    /// 全屏气泡里手动选定的固定分辨率：直接把远端画布改成指定像素，不受「动态分辨率」
    /// 开关约束。返回 false 表示当前没有活动连接（新值会在下次 Connect 时生效）。
    /// </summary>
    public bool ForceDisplaySize(int width, int height)
    {
        var w = ClampDimension(width);
        var h = ClampDimension(height);

        _displayWidth = w;
        _displayHeight = h;

        if (State != RemoteSessionState.Connected || Host.Ocx is not { } ocx)
        {
            return false;
        }

        return ComDyn.TryInvoke7(ocx, "UpdateSessionDisplaySettings", w, h, w, h, 100, 100, 0);
    }

    /// <summary>回到「跟随窗口尺寸」的自适应分辨率。</summary>
    public void FollowHostSize()
    {
        Profile.Options.DynamicResolution = true;

        var size = Host.ClientSize;
        if (size.Width >= MinDimension && size.Height >= MinDimension)
        {
            UpdateDisplaySize(size.Width, size.Height);
        }
    }

    /// <summary>把界面上的选项逐条映射到控件属性。</summary>
    private void Configure(ConnectionProfile profile, TunnelServer tunnel)
    {
        if (Host.Ocx is not { } ocx)
        {
            throw new InvalidOperationException("远程桌面控件尚未创建完成，无法配置。");
        }

        var o = profile.Options;
        var missing = new List<string>();

        void Set(string label, string path, object? value)
        {
            if (!ComDyn.TrySetPath(ocx, path, value))
            {
                missing.Add($"{label}({path})");
            }
        }

        void SetFirst(string label, object? value, params string[] paths)
        {
            if (!ComDyn.TrySetFirst(ocx, value, paths))
            {
                missing.Add($"{label}({paths[0]})");
            }
        }

        // 核心连接参数：指向本地隧道，而不是真实主机
        ComDyn.TrySet(ocx, "Server", tunnel.BindAddress);
        Set("端口", "AdvancedSettings2.RDPPort", tunnel.LocalPort);

        ComDyn.TrySet(ocx, "UserName", profile.UserName);
        ComDyn.TrySet(ocx, "Domain", profile.Domain);
        ComDyn.TrySet(ocx, "ColorDepth", o.ColorDepth);

        // 分辨率：默认跟随控件实际像素尺寸，而不是用配置里的固定值。
        // 否则远端 1280×800 的画布被塞进竖长的标签页里，SmartSizing 会把它拉伸变形。
        // 关掉「动态分辨率」时按配置值连，接受按比例缩放。
        var (displayWidth, displayHeight) = ResolveDisplaySize();
        _displayWidth = displayWidth;
        _displayHeight = displayHeight;
        ComDyn.TrySet(ocx, "DesktopWidth", displayWidth);
        ComDyn.TrySet(ocx, "DesktopHeight", displayHeight);

        ComDyn.TrySet(ocx, "FullScreen", false); // 内嵌在标签页里，全屏交给窗口最大化
        Set("自适应缩放", "AdvancedSettings2.SmartSizing", true);

        // 安全
        Set("忽略证书", "AdvancedSettings2.AuthenticationLevel", o.IgnoreServerCertificate ? 0 : 2);
        Set("NLA", "AdvancedSettings2.EnableCredSspSupport", o.EnableNla);
        Set("自动重连", "AdvancedSettings2.EnableAutoReconnect", o.AutoReconnect);

        // 重定向
        Set("剪贴板", "AdvancedSettings2.RedirectClipboard", o.RedirectClipboard);
        Set("打印机", "AdvancedSettings2.RedirectPrinters", o.RedirectPrinters);
        Set("智能卡", "AdvancedSettings2.RedirectSmartCards", o.RedirectSmartCards);
        Set("串口", "AdvancedSettings2.RedirectPorts", o.RedirectComPorts);
        Set("POS 设备", "AdvancedSettings2.RedirectPOSDevices", o.RedirectPosDevices);
        Set("驱动器", "AdvancedSettings2.RedirectDrives", o.RedirectDrives);

        SetFirst("音频方向", (int)o.Audio,
            "AdvancedSettings3.AudioRedirectionMode", "AdvancedSettings2.AudioRedirectionMode");
        SetFirst("麦克风", o.AudioCapture,
            "AdvancedSettings3.AudioCaptureRedirectionMode", "AdvancedSettings2.AudioCaptureRedirectionMode");

        // 桌面体验：新版控件把「壁纸/拖动/动画/主题/字体平滑/桌面组合」
        // 统一收进一个位掩码 PerformanceFlags，不再有独立的 DisableWallpaper 之类的属性。
        // 逐层试，是因为不同 Windows 版本把 PerformanceFlags 放在不同的 AdvancedSettings 层。
        var perfOk = ComDyn.TrySetFirst(ocx, o.PerformanceFlags,
            "AdvancedSettings.PerformanceFlags",
            "AdvancedSettings2.PerformanceFlags",
            "AdvancedSettings3.PerformanceFlags",
            "AdvancedSettings9.PerformanceFlags");

        if (!perfOk)
        {
            missing.Add("桌面体验(PerformanceFlags)");
        }

        // 连接类型影响压缩与体验策略
        SetFirst("连接类型", o.ConnectionType,
            "AdvancedSettings2.NetworkConnectionType", "AdvancedSettings3.NetworkConnectionType");

        // RemoteApp
        if (!string.IsNullOrWhiteSpace(o.AlternateShell))
        {
            Set("启动程序", "AdvancedSettings2.AlternateShell", o.AlternateShell);
            if (!string.IsNullOrWhiteSpace(o.ShellWorkingDirectory))
            {
                Set("程序工作目录", "AdvancedSettings2.ShellWorkingDirectory", o.ShellWorkingDirectory);
            }
        }

        ApplyPassword(ocx, profile, missing);

        if (missing.Count > 0)
        {
            _log(TunnelLogLevel.Warning,
                $"当前系统的远程桌面控件不支持以下选项，已跳过：{string.Join('、', missing)}");
        }

        _log(TunnelLogLevel.Info,
            $"内嵌会话配置已完成：{profile.TargetEndpoint} → 本地入口 {LocalEndpoint}，"
            + $"远端分辨率 {displayWidth}×{displayHeight}（跟随控件尺寸）");
    }

    /// <summary>
    /// 内嵌模式直接把握手用的明文密码交给控件（进程内参数，不进命令行也不落磁盘）。
    /// ClearTextPassword 在不同版本挂在不同的 AdvancedSettings 层上，逐层尝试。
    /// </summary>
    private void ApplyPassword(object ocx, ConnectionProfile profile, List<string> missing)
    {
        if (string.IsNullOrEmpty(profile.Password))
        {
            return;
        }

        var ok = ComDyn.TrySetFirst(ocx, profile.Password,
            "AdvancedSettings9.ClearTextPassword",
            "AdvancedSettings8.ClearTextPassword",
            "AdvancedSettings7.ClearTextPassword",
            "AdvancedSettings5.ClearTextPassword",
            "AdvancedSettings2.ClearTextPassword");

        if (ok)
        {
            _log(TunnelLogLevel.Info, "已把密码交给远程桌面控件，连接时将自动登录。");
        }
        else
        {
            missing.Add("自动填密码(ClearTextPassword)");
        }
    }

    private void OnWatchTick(object? sender, EventArgs e)
    {
        if (Host.Ocx is not { } ocx)
        {
            return;
        }

        var connected = ReadConnected(ocx);

        if (connected && State != RemoteSessionState.Connected)
        {
            _wasConnected = true;
            Transition(RemoteSessionState.Connected, "已连接");

            // 连上之后马上对齐一次远端画布，避免远端还停在连接时的旧分辨率、
            // 控件只能按比例缩放 + 留边显示（远端任务栏会贴着画面底边）。
            ReapplyDisplaySize();
            return;
        }

        if (!connected && _wasConnected && State == RemoteSessionState.Connected)
        {
            // 控件的 Connected 掉回 0：会话被断开（对端注销、网络中断、主动 disconnect）
            Transition(RemoteSessionState.Disconnected, "会话已断开");
        }
    }

    private bool ReadConnected(object ocx)
    {
        var value = ComDyn.TryGet(ocx, "Connected");
        PollDebug = value is null
            ? "Connected=<读取失败>"
            : $"Connected={value}({value.GetType().Name})";

        return value switch
        {
            null => false,
            bool b => b,
            _ => Convert.ToInt32(value) != 0
        };
    }

    /// <summary>诊断用：最近一次读取 Connected 的原始结果。</summary>
    public string PollDebug { get; private set; } = "尚未轮询";

    /// <summary>诊断用：控件实际指向的地址 + 隧道连接数与字节数。</summary>
    public string Diagnostics
    {
        get
        {
            if (Host.Ocx is not { } ocx)
            {
                return "ocx=null";
            }

            var server = ComDyn.TryGet(ocx, "Server");
            var port = ComDyn.TryGetPath(ocx, "AdvancedSettings2.RDPPort");
            var ctrlW = ComDyn.TryGet(ocx, "DesktopWidth");
            var ctrlH = ComDyn.TryGet(ocx, "DesktopHeight");
            return $"server={server}, port={port}, tunnelConns={_tunnel?.TotalConnections ?? -1},"
                   + $" bytesTo={_tunnel?.BytesToTarget ?? -1}, bytesFrom={_tunnel?.BytesFromTarget ?? -1},"
                   + $" display={_displayWidth}x{_displayHeight}, ctrl={ctrlW}x{ctrlH}";
        }
    }

    private void Transition(RemoteSessionState state, string text)
    {
        State = state;
        StatusText = text;
        _log(state == RemoteSessionState.Disconnected ? TunnelLogLevel.Warning : TunnelLogLevel.Info,
            $"{Profile.DisplayTitle}：{text}");
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>主动断开：先让控件自己走 RDP 断开流程，再收掉隧道。</summary>
    public async Task DisconnectAsync()
    {
        _watch.Stop();

        if (Host.Ocx is { } ocx)
        {
            ComDyn.TryInvoke(ocx, "Disconnect");
        }

        if (_tunnel is not null)
        {
            await _tunnel.DisposeAsync().ConfigureAwait(false);
            _tunnel = null;
        }

        State = RemoteSessionState.Disconnected;
        StatusText = "已断开";
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async ValueTask DisposeAsync()
    {
        _watch.Stop();
        _watch.Tick -= OnWatchTick;

        if (_tunnel is not null)
        {
            await _tunnel.DisposeAsync().ConfigureAwait(false);
            _tunnel = null;
        }
    }
}
