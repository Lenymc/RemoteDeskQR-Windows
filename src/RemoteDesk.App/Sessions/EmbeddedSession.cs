using System.Text;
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
    private DateTime _connectStartedAt;
    private int _progressTicks;
    private bool _slowHintShown;
    private int _resizeFailures;
    private bool _resizeWarned;
    private int _displayWidth;
    private int _displayHeight;
    private string? _portPath;

    /// <summary>连接期间自动填写「输入你的凭据」对话框；连上或失败后释放。</summary>
    private RdpCredentialDialogFiller? _credFiller;

    /// <summary>
    /// 拨号后等待远端响应的上限。控件版本过旧 / 端口没设对 / 链路不通时，
    /// Connected 会一直是 false；没有这个上限就会永远停在「正在连接…」白屏。
    /// </summary>
    internal static int ConnectTimeoutSeconds { get; set; } = 30;

    /// <summary>自检开关：跳过真正的 Connect()，模拟控件激活成功但拨号毫无反应。</summary>
    internal static bool SimulateNoDial { get; set; }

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

    /// <summary>失败时的完整诊断（控件版本、COM 状态、隧道计数、探测报告），挂在提示文字 ToolTip 上。</summary>
    public string? FailureDiagnostics { get; private set; }

    /// <summary>实际生效的端口属性路径，用于超时诊断。</summary>
    public string PortPath => _portPath ?? "(未设置)";

    public event EventHandler? StateChanged;

    /// <summary>
    /// 建好「隧道 + 控件」但先不发起连接。
    /// 必须等控件真正挂进窗口（有了 HWND）之后再 Connect，否则部分系统上会静默失败。
    /// <paramref name="proxyOverride"/>：主机勾了「使用全局代理」时由调用方传入全局代理，
    /// 不传则用主机自己的配置。
    /// </summary>
    public static EmbeddedSession Create(ConnectionProfile profile,
        Action<TunnelLogLevel, string> log, ProxySettings? proxyOverride = null)
    {
        // 先确认本机有可用的内嵌控件，再启动隧道。
        // AxHost 是在挂进窗口、创建句柄时才真正 CoCreateInstance，等那时候失败就来不及
        // 回退到旧版本了；而且探测失败时也不该留下一个已经监听的本地隧道。
        var host = RdpActiveXHost.Create();
        log(TunnelLogLevel.Info,
            $"内嵌 RDP 控件：{RdpControlProbe.SelectedClsid} {RdpControlProbe.SelectedLabel}"
            + "（已通过实际激活探测）");

        TunnelServer tunnel;
        try
        {
            var connector = ProxyConnectorFactory.Create(proxyOverride ?? profile.Proxy);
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

    /// <summary>
    /// 掉线后原地重试：复用同一个控件和同一条隧道，既不新建标签页，也不切到前台。
    /// 隧道对每条本地连接都会重新经代理拨号，所以原地 Connect() 在资源层面
    /// 就是「重开一条通道」，与重建会话等价，但用户什么都不会看到。
    /// 返回 false 表示没法原地重试（控件/隧道已失效），由调用方决定是否重建会话。
    /// </summary>
    public bool RetryConnect()
    {
        if (_tunnel is null || Host.Ocx is null || !Host.IsReady)
        {
            return false;
        }

        if (State is RemoteSessionState.Connected or RemoteSessionState.Connecting)
        {
            return false;
        }

        // 复位上一轮连接留下的状态：超时计时、进度日志、凭据框填充器
        _watch.Stop();
        StopCredentialFiller();
        _connectIssued = false;
        _wasConnected = false;
        _progressTicks = 0;
        _slowHintShown = false;
        FailureDiagnostics = null;

        State = RemoteSessionState.Connecting;
        StatusText = "正在连接…";
        StateChanged?.Invoke(this, EventArgs.Empty);

        _ = ConfigureAndConnectSafelyAsync();
        return true;
    }

    private async Task ConfigureAndConnectSafelyAsync()
    {
        try
        {
            await ConfigureAndConnectAsync();
        }
        catch (Exception ex)
        {
            Fail($"发起连接失败：{ex.Message}");
        }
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
                 + $"控件对象={(Host.Ocx is null ? "null" : "ok")}），无法发起连接。\n"
                 + "请点「用系统远程桌面打开」改用系统自带 mstsc。",
                 RdpControlProbe.Report);
            return;
        }

        if (State != RemoteSessionState.Connecting || _connectIssued)
        {
            return;
        }

        try
        {
            await ConfigureAndConnectAsync();
        }
        catch (Exception ex)
        {
            Fail($"发起连接失败：{ex.Message}");
        }
    }

    private async Task ConfigureAndConnectAsync()
    {
        if (_connectIssued)
        {
            return;
        }

        var ocx = Host.Ocx ?? throw new InvalidOperationException("远程桌面控件尚未创建完成。");
        var tunnel = _tunnel ?? throw new InvalidOperationException("隧道未就绪。");

        // 探测目标支持哪种安全层。必须放到线程池上跑：隧道自己的日志上报要回 UI 线程，
        // 一旦 UI 线程被同步阻塞，隧道连通道都建不起来，探测必然超时（实测卡 3.5 秒）。
        bool? serverSupportsTls = null;
        var probeDetail = string.Empty;
        if (Profile.Options.EnableNla)
        {
            var bindAddress = tunnel.BindAddress;
            var localPort = tunnel.LocalPort;
            (serverSupportsTls, probeDetail) = await Task.Run(() =>
            {
                var result = RdpSecurityNegotiation.ServerSupportsTls(
                    bindAddress, localPort, 5000, out var detail);
                return (result, detail);
            }).ConfigureAwait(true);
        }

        Configure(Profile, tunnel, serverSupportsTls, probeDetail);

        if (SimulateNoDial)
        {
            _log(TunnelLogLevel.Warning, "自检：跳过 Connect()，模拟控件拨号后毫无反应。");
        }
        else
        {
            // 有些服务器（自签证书 + 协商 HYBRID_EX）会让控件在 NLA 阶段
            // 弹出「Windows 安全中心 / 输入你的凭据」：用户名照填、密码框留空。
            // 控件不认 put_ClearTextPassword 交过去的密码，凭据管理器里的条目它也不读。
            // 所以这里挂一个进程内填充器，检测到该对话框就把密码写进去并点确定。
            _credFiller = RdpCredentialDialogFiller.Install(
                Profile.Password,
                msg => _log(TunnelLogLevel.Warning, msg));

            // Connect() 会先弹「网站正在尝试启动远程连接」确认框并阻塞，直到有人点「连接」。
            // 这里挂进程内钩子自动确认，等价于替用户点了那一下。
            using var guard = ConnectionWarningDialogGuard.Install();
            if (!ComDyn.TryInvoke(ocx, "Connect"))
            {
                throw new InvalidOperationException("调用远程桌面控件的 Connect() 失败。");
            }
        }

        _connectIssued = true;
        _connectStartedAt = DateTime.UtcNow;
        _watch.Start();
        _log(TunnelLogLevel.Info,
            $"已调用控件 Connect()，等待远端响应（最多 {ConnectTimeoutSeconds} 秒）；{Diagnostics}");
    }

    /// <summary>连接阶段就失败了：只改状态，供标签页显示错误。</summary>
    public void Fail(string message, string? diagnostics = null)
    {
        _watch.Stop();
        StopCredentialFiller();
        State = RemoteSessionState.Failed;
        StatusText = message;
        FailureDiagnostics = diagnostics;

        if (!string.IsNullOrWhiteSpace(diagnostics))
        {
            _log(TunnelLogLevel.Error, $"连接诊断：{diagnostics}");
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 按控件当前的像素尺寸决定远端分辨率；控件还没布局好时退回配置里的值。
    /// </summary>
    private (int Width, int Height) ResolveDisplaySize()
    {
        var o = Profile.Options;

        // 远程缩放不再靠「缩小请求的桌面尺寸」实现（控件只会把缩小后的画面
        // 原尺寸摆在中间，反而更小），改由 Configure 里的 desktopScaleFactor
        // 交给服务端按 DPI 放大；这里始终跟随控件实际像素尺寸。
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
    private void Configure(ConnectionProfile profile, TunnelServer tunnel,
        bool? serverSupportsTls, string tlsProbeDetail)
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

        // 核心连接参数：指向本地隧道，而不是真实主机。
        // 这两项写不进去时控件会去连「空地址 / 默认 3389」，表现就是白屏 + 永远
        // 「正在连接…」；旧实现只把失败丢进内存日志，用户完全看不到。这里必须回读校验。
        if (!ComDyn.TrySet(ocx, "Server", tunnel.BindAddress))
        {
            throw new InvalidOperationException(
                "当前系统的远程桌面控件不支持设置 Server，无法指向目标主机。"
                + "请点「用系统远程桌面打开」改用系统自带 mstsc。");
        }

        var serverBack = ComDyn.TryGet(ocx, "Server")?.ToString();
        if (serverBack is not null
            && !serverBack.Equals(tunnel.BindAddress, StringComparison.OrdinalIgnoreCase))
        {
            _log(TunnelLogLevel.Warning,
                $"控件 Server 回读为 {serverBack}（期望 {tunnel.BindAddress}），可能连错目标。");
        }

        // RDPPort 在不同版本的控件上挂在不同的 AdvancedSettings 层，逐层试并回读。
        var (portPath, portVerified) = SetRdpPort(ocx, tunnel.LocalPort);
        _portPath = portPath;

        if (portPath is null)
        {
            throw new InvalidOperationException(
                "当前系统的远程桌面控件不支持设置端口（RDPPort），无法指向目标主机。"
                + "请点「用系统远程桌面打开」改用系统自带 mstsc。");
        }

        _log(TunnelLogLevel.Info,
            $"控件已指向 {tunnel.BindAddress}:{tunnel.LocalPort}（{portPath}，"
            + $"回读{(portVerified ? "一致" : "不一致/不可读")}）");

        if (!portVerified)
        {
            _log(TunnelLogLevel.Warning,
                "端口属性写入后无法回读确认；若连接长时间无响应，请用「用系统远程桌面打开」降级。");
        }

        ComDyn.TrySet(ocx, "UserName", profile.UserName);
        // 用户名里自带域（CORP\user 或 UPN）时不要再传 Domain，否则引擎会拼成两段域。
        ComDyn.TrySet(ocx, "Domain", profile.EffectiveDomain);
        ComDyn.TrySet(ocx, "ColorDepth", o.ColorDepth);

        // 分辨率：默认跟随控件实际像素尺寸，而不是用配置里的固定值。
        // 否则远端 1280×800 的画布被塞进竖长的标签页里，SmartSizing 会把它拉伸变形。
        // 关掉「动态分辨率」时按配置值连，接受按比例缩放。
        var (displayWidth, displayHeight) = ResolveDisplaySize();
        _displayWidth = displayWidth;
        _displayHeight = displayHeight;
        ComDyn.TrySet(ocx, "DesktopWidth", displayWidth);
        ComDyn.TrySet(ocx, "DesktopHeight", displayHeight);

        // 远程缩放（真·缩放）：把档位写进 TS_UD_CS_CORE 的 desktopScaleFactor，
        // 由服务端按该 DPI 渲染会话（等价 mstsc「更改文本、应用等项目的大小」）。
        // 这是建链期参数，必须在 Connect() 之前写；写不进去说明本机控件不支持。
        if (o.ScalePercent > 100)
        {
            var scalePath = TrySetScaleFactor(ocx, o.ScalePercent);
            RemoteScaleSupported = scalePath is not null;
            _log(scalePath is null ? TunnelLogLevel.Warning : TunnelLogLevel.Info,
                scalePath is null
                    ? $"本机远程桌面控件不支持远端显示缩放（desktopScaleFactor 写入失败），"
                      + $"缩放 {o.ScalePercent}% 无法生效；如果只是想看清远端内容，"
                      + "请在远端系统里调「设置 → 系统 → 显示 → 缩放」。"
                    : $"已请求远端显示缩放 {o.ScalePercent}%（{scalePath}，建链期参数）");
        }

        ComDyn.TrySet(ocx, "FullScreen", false); // 内嵌在标签页里，全屏交给窗口最大化
        // SmartSizing 在 v1 / v2 两套接口里各有一份同名字段，个别控件版本只认其中一个，
        // 两个都写一遍（写不进去的那个不影响另一个）。
        ComDyn.TrySetPath(ocx, "AdvancedSettings.SmartSizing", true);
        Set("自适应缩放", "AdvancedSettings2.SmartSizing", true);

        // 安全
        Set("忽略证书", "AdvancedSettings2.AuthenticationLevel", o.IgnoreServerCertificate ? 0 : 2);

        // NLA 要按服务器实际能力决定：开着 NLA 去连一台不支持 TLS 的服务器时，
        // 控件会静默降级，并且不再把明文密码发出去——远端就停在登录界面等输密码。
        // 这里先探一次（走同一条本地隧道，代理场景一样有效）。
        var effectiveNla = o.EnableNla;
        if (o.EnableNla)
        {
            if (serverSupportsTls == false)
            {
                effectiveNla = false;
                _log(TunnelLogLevel.Warning,
                    "目标只支持传统 RDP 安全层（不接受 TLS/CredSSP），已自动关闭 NLA；"
                    + "否则控件不会把密码发给远端，登录界面仍会要求输入密码。"
                    + $"（探测结果：{tlsProbeDetail}）");
            }
            else if (serverSupportsTls is null)
            {
                _log(TunnelLogLevel.Info,
                    $"未能探测目标的安全层能力（{tlsProbeDetail}），沿用配置中的 NLA 设置。");
            }
            else
            {
                _log(TunnelLogLevel.Info, $"目标支持 TLS/CredSSP（{tlsProbeDetail}），按配置启用 NLA。");
            }
        }

        Set("NLA", "AdvancedSettings2.EnableCredSspSupport", effectiveNla);
        Set("自动重连", "AdvancedSettings2.EnableAutoReconnect", o.AutoReconnect);

        // 关掉「网站正在尝试启动远程连接」这个重定向确认框。
        // 控件默认每次 Connect() 都弹一次，要人工点「连接」并勾选剪贴板等资源，
        // 而本程序是把自己的机器连自己的机器，这个确认纯属噪音。
        // 两个属性分管不同判定：ShowRedirectionWarningDialog 是总开关，
        // TrustedZoneSite 让控件认为发起方处于受信任区域（老版本只认这个）。
        // 不同控件版本支持情况不同，两个都写，有一个成功就能压住。
        var warningOff = ComDyn.TrySet(ocx, "ShowRedirectionWarningDialog", false);
        var trusted = ComDyn.TrySet(ocx, "TrustedZoneSite", true);

        if (warningOff || trusted)
        {
            _log(TunnelLogLevel.Info,
                "已关闭连接前的重定向安全确认框"
                + $"（ShowRedirectionWarningDialog={(warningOff ? "已设置" : "不支持")}，"
                + $"TrustedZoneSite={(trusted ? "已设置" : "不支持")}）");
        }
        else
        {
            // 压不住时给出可操作结论，避免用户以为程序坏了。
            _log(TunnelLogLevel.Warning,
                "当前控件不支持关闭重定向确认框的属性，已改为进程内自动确认"
                + "（等价于替你点「连接」）；若仍看到该提示框一闪而过，属正常。");
        }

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

    private static readonly string[] RdpPortPaths =
    {
        "AdvancedSettings2.RDPPort",
        "AdvancedSettings.RDPPort",
        "AdvancedSettings3.RDPPort",
        "AdvancedSettings4.RDPPort",
        "AdvancedSettings5.RDPPort",
        "AdvancedSettings6.RDPPort",
        "AdvancedSettings7.RDPPort",
        "AdvancedSettings8.RDPPort",
        "AdvancedSettings9.RDPPort",
        "AdvancedSettings10.RDPPort",
        "RDPPort"
    };

    /// <summary>
    /// 把本地隧道端口写进控件并回读确认。返回（生效路径, 回读是否一致）。
    /// 回读不可用的老控件只记警告、不阻断——它往往写进去了但 IDispatch 读不出来。
    /// </summary>
    private static (string? Path, bool Verified) SetRdpPort(object ocx, int port)
    {
        string? written = null;

        foreach (var path in RdpPortPaths)
        {
            if (!ComDyn.TrySetPath(ocx, path, port))
            {
                continue;
            }

            written ??= path;
            var read = ComDyn.TryGetPath(ocx, path);

            try
            {
                if (read is not null && Convert.ToInt32(read) == port)
                {
                    return (path, true);
                }
            }
            catch (Exception)
            {
                // 读回的类型不是整数，继续试下一条路径
            }
        }

        return (written, false);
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

        // 首选强类型接口：ClearTextPassword 是 non-scriptable 成员，后期绑定够不到它。
        if (RdpNonScriptableSettings.TrySetClearTextPassword(ocx, profile.Password))
        {
            _log(TunnelLogLevel.Info,
                "已通过 IMsTscNonScriptable 把密码交给控件，连接时将自动登录。");
            return;
        }

        // 回退：老版本控件把 ClearTextPassword 摊在 AdvancedSettings 上。
        // 注意这条路在本机实测「不报错但不生效」，所以降级为 Warning，
        // 免得再出现「日志说交了密码、远端仍停在登录界面」的假象。
        var ok = ComDyn.TrySetFirst(ocx, profile.Password,
            "AdvancedSettings9.ClearTextPassword",
            "AdvancedSettings8.ClearTextPassword",
            "AdvancedSettings7.ClearTextPassword",
            "AdvancedSettings5.ClearTextPassword",
            "AdvancedSettings2.ClearTextPassword");

        if (ok)
        {
            _log(TunnelLogLevel.Warning,
                "强类型接口不可用，已改用 AdvancedSettings.ClearTextPassword 后期绑定；"
                + "该路径在部分控件版本上不生效，若远端仍要求输密码请改用「记住密码到凭据管理器」。");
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
            return;
        }

        if (State != RemoteSessionState.Connecting || !_connectIssued)
        {
            return;
        }

        var elapsed = (DateTime.UtcNow - _connectStartedAt).TotalSeconds;

        // 每约 5 秒留一条进度，日志落盘后另一台电脑卡住时可直接取证，不必靠截图猜。
        if (++_progressTicks % 7 == 0)
        {
            _log(TunnelLogLevel.Info, $"等待远端响应 {elapsed:F0}s：{PollDebug}，{Diagnostics}");
        }

        if (!_slowHintShown && elapsed >= 8)
        {
            _slowHintShown = true;
            StatusText = "正在连接…（等待远端响应）";
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        if (elapsed >= ConnectTimeoutSeconds)
        {
            Fail(BuildTimeoutMessage(), BuildTimeoutDiagnostics(elapsed));
        }
    }

    /// <summary>超时后给用户的可操作结论：先用隧道计数区分「没拨号」和「握手卡住」。</summary>
    private string BuildTimeoutMessage()
    {
        var conns = _tunnel?.TotalConnections ?? 0;
        var to = _tunnel?.BytesToTarget ?? 0;
        var from = _tunnel?.BytesFromTarget ?? 0;

        var detail = conns <= 0
            ? "远程桌面控件根本没有拨号（或拨到了默认 3389）。"
              + "常见原因是该系统的 RDP 控件版本过旧、端口属性不受支持。"
            : to <= 0
                ? $"控件已发出连接（{conns} 个）但没有发出数据，RDP 引擎没有启动握手。"
                : $"控件已发出 {to} 字节，{ConnectTimeoutSeconds} 秒内只收到 {from} 字节，远端未完成握手。";

        return detail + "\n\n请点「用系统远程桌面打开」改用系统自带 mstsc 连接同一台主机；"
               + "也可把配置目录 logs 文件夹里的日志发回进一步排查。";
    }

    private string BuildTimeoutDiagnostics(double elapsed)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"=== 连接超时诊断（已等待 {elapsed:F0}s / 上限 {ConnectTimeoutSeconds}s）===");
        sb.AppendLine($"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"目标：{Profile.TargetEndpoint}，本地隧道：{LocalEndpoint}");
        sb.AppendLine($"控件：{RdpControlProbe.SelectedClsid} {RdpControlProbe.SelectedLabel}");
        sb.AppendLine($"端口属性：{PortPath}");
        sb.AppendLine($"句柄：{Host.IsHandleCreated}，COM 对象：{(Host.Ocx is null ? "null" : "ok")}，"
                      + $"尺寸：{Host.ClientSize.Width}x{Host.ClientSize.Height}");
        sb.AppendLine(PollDebug);
        sb.AppendLine(Diagnostics);
        sb.AppendLine($"Connect 已调用：{_connectIssued}");
        sb.AppendLine();
        sb.AppendLine(RdpControlProbe.Report);
        return sb.ToString();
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
            var portPath = _portPath ?? "AdvancedSettings2.RDPPort";
            var port = ComDyn.TryGetPath(ocx, portPath);
            var ctrlW = ComDyn.TryGet(ocx, "DesktopWidth");
            var ctrlH = ComDyn.TryGet(ocx, "DesktopHeight");
            return $"clsid={RdpControlProbe.SelectedClsid}, server={server}, port={port}({portPath}),"
                   + $" tunnelConns={_tunnel?.TotalConnections ?? -1},"
                   + $" bytesTo={_tunnel?.BytesToTarget ?? -1}, bytesFrom={_tunnel?.BytesFromTarget ?? -1},"
                   + $" display={_displayWidth}x{_displayHeight}, ctrl={ctrlW}x{ctrlH},"
                   + $" axHandle={Host.IsHandleCreated},"
                   + $" axSize={Host.ClientSize.Width}x{Host.ClientSize.Height}";
        }
    }

    /// <summary>
    /// 诊断用：把「请求的远端分辨率」与「控件/服务端实际接受的分辨率」并排吐出来。
    /// 缩放不生效时要分清是「请求没变」还是「服务端没接受」，两者的修法完全不同。
    /// </summary>
    public string ScaleProbe()
    {
        var o = Profile.Options;
        var sb = new StringBuilder();
        sb.Append($"state={State} client={Host.ClientSize.Width}x{Host.ClientSize.Height}")
          .Append($" requested={_displayWidth}x{_displayHeight}")
          .Append($" opt.scale={o.ScalePercent} opt.dyn={o.DynamicResolution}")
          .Append($" opt.size={o.DesktopWidth}x{o.DesktopHeight}");

        if (Host.Ocx is not { } ocx)
        {
            return sb.Append(" ocx=null").ToString();
        }

        sb.Append($" ax.desktop={ComDyn.TryGet(ocx, "DesktopWidth")}x{ComDyn.TryGet(ocx, "DesktopHeight")}");
        sb.Append($" ax.smart={ComDyn.TryGetPath(ocx, "AdvancedSettings2.SmartSizing")}");
        sb.Append($" ax.connected={ComDyn.TryGet(ocx, "Connected")}");

        // 真·缩放（mstsc「更改文本、应用等项目的大小」）挂在哪个 AdvancedSettings 层
        // 各版本控件不一致，这里把所有候选路径探一遍，只报告真的能读到值的。
        var hits = new List<string>();
        foreach (var path in ScalePropertyPaths)
        {
            var value = ComDyn.TryGetPath(ocx, path);
            if (value is not null)
            {
                hits.Add($"{path}={value}");
            }
        }

        sb.Append(" ax.scaleProps=[").Append(string.Join(", ", hits)).Append(']');

        // 到底哪几层 AdvancedSettings 存在：区分「属性不存在」和「父接口都不存在」
        var layers = new List<string>();
        for (var i = 1; i <= 9; i++)
        {
            var name = i == 1 ? "AdvancedSettings" : $"AdvancedSettings{i}";
            if (ComDyn.TryGet(ocx, name) is not null)
            {
                layers.Add(name);
            }
        }

        sb.Append(" ax.layers=[").Append(string.Join(",", layers)).Append(']');
        return sb.ToString();
    }

    /// <summary>真·缩放的候选属性路径（按已知控件版本从新到旧）。</summary>
    private static readonly string[] ScalePropertyPaths =
    {
        "AdvancedSettings9.DesktopScaleFactor",
        "AdvancedSettings8.DesktopScaleFactor",
        "AdvancedSettings7.DesktopScaleFactor",
        "AdvancedSettings6.DesktopScaleFactor",
        "AdvancedSettings5.DesktopScaleFactor",
        "AdvancedSettings4.DesktopScaleFactor",
        "AdvancedSettings3.DesktopScaleFactor",
        "AdvancedSettings2.DesktopScaleFactor",
        "AdvancedSettings.DesktopScaleFactor",
        "AdvancedSettings9.DeviceScaleFactor",
        "AdvancedSettings8.DeviceScaleFactor",
        "AdvancedSettings7.DeviceScaleFactor",
        "DesktopScaleFactor",
    };

    /// <summary>
    /// 上次建链时 remote desktopScaleFactor 是否写入成功。
    /// null = 还没试过；false = 本机控件不支持远端显示缩放（缩放档位不会有效果）。
    /// </summary>
    public bool? RemoteScaleSupported { get; private set; }

    /// <summary>
    /// 把远端显示缩放（desktopScaleFactor）写进控件，返回写入成功的属性路径；
    /// 一层都写不进去说明本机控件不支持这个建链期参数，返回 null。
    /// </summary>
    private static string? TrySetScaleFactor(object ocx, int percent)
    {
        foreach (var path in ScalePropertyPaths)
        {
            if (ComDyn.TrySetPath(ocx, path, percent))
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>收掉凭据框填充器（幂等）。</summary>
    private void StopCredentialFiller()
    {
        var filler = Interlocked.Exchange(ref _credFiller, null);
        if (filler is null)
        {
            return;
        }

        if (filler.FilledCount > 0)
        {
            _log(TunnelLogLevel.Info,
                $"连接过程中自动填写凭据框 {filler.FilledCount} 次。");
        }

        filler.Dispose();
    }

    private void Transition(RemoteSessionState state, string text)
    {
        if (state is RemoteSessionState.Connected or RemoteSessionState.Disconnected
            or RemoteSessionState.Failed)
        {
            // 连接要么成功要么失败，凭据框不会再出现，收掉填充器。
            StopCredentialFiller();
        }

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
        StopCredentialFiller();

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
        StopCredentialFiller();

        if (_tunnel is not null)
        {
            await _tunnel.DisposeAsync().ConfigureAwait(false);
            _tunnel = null;
        }
    }
}
