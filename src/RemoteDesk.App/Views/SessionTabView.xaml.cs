using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using RemoteDesk.App.Sessions;

namespace RemoteDesk.App.Views;

/// <summary>
/// 一个会话标签页的内容：内嵌的 RDP 控件 + 连接异常时的覆盖层。
/// 连接状态不在这里显示，由主窗口底部状态栏统一呈现（见 <see cref="StatusText"/>）。
///
/// 注意 airspace：WindowsFormsHost 承载的是原生窗口，永远盖在 WPF 内容之上，
/// 所以「连接中/已断开」的提示层不能和它同时显示——两者用 Visibility 互斥切换。
/// </summary>
public partial class SessionTabView : UserControl
{
    private EmbeddedSession? _session;
    private System.Windows.Forms.Panel? _panel;
    private DispatcherTimer? _resizeTimer;

    public SessionTabView()
    {
        InitializeComponent();
    }

    public EmbeddedSession? Session => _session;

    /// <summary>状态栏要显示的状态词（已连接 / 正在连接… / 已断开 / 连接失败）。</summary>
    public string StatusText { get; private set; } = "正在连接…";

    /// <summary>状态灯颜色。</summary>
    public Brush StatusBrush { get; private set; } = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));

    /// <summary>状态栏要显示的端点信息（目标 · 隧道）。</summary>
    public string EndpointText { get; private set; } = string.Empty;

    /// <summary>状态词/灯色变化，供主窗口刷新状态栏。</summary>
    public event EventHandler? PresentationChanged;

    /// <summary>自检用：失败覆盖层是否显示了降级到系统 mstsc 的按钮。</summary>
    internal bool FailureFallbackVisible =>
        OverlayExternalButton.Visibility == Visibility.Visible
        && Overlay.Visibility == Visibility.Visible;

    /// <summary>自检用：失败覆盖层当前显示的提示文字。</summary>
    internal string FailureText => OverlayDetail.Text;

    /// <summary>诊断用：控件与 WindowsFormsHost 的句柄/尺寸状态。</summary>
    internal string HostState =>
        $"axHandle={_session?.Host.IsHandleCreated}, axSize={_session?.Host.Width}x{_session?.Host.Height},"
        + $" axVisible={_session?.Host.Visible}, panelHandle={_panel?.IsHandleCreated},"
        + $" wfh={FormsHost.ActualWidth:F0}x{FormsHost.ActualHeight:F0},"
        + $" wfhChildNull={FormsHost.Child is null}, viewVis={Visibility}";

    /// <summary>诊断用：承载控件的 WinForms 面板句柄与 RDP 控件句柄，用来量它们的真实屏幕矩形。</summary>
    internal (IntPtr Panel, IntPtr Ax) NativeHandles =>
        (_panel is { IsHandleCreated: true } p ? p.Handle : IntPtr.Zero,
         _session?.Host is { IsHandleCreated: true } h ? h.Handle : IntPtr.Zero);

    /// <summary>请求关闭标签页（工具条的「断开」或提示层的「关闭」）。</summary>
    public event EventHandler? CloseRequested;

    /// <summary>请求重新连接。</summary>
    public event EventHandler? ReconnectRequested;

    /// <summary>内嵌控件不可用时，请求改用系统自带 mstsc 打开同一条连接。</summary>
    public event EventHandler? OpenExternalRequested;

    public void Attach(EmbeddedSession session)
    {
        _session = session;
        EndpointText = session.Profile.TargetEndpoint;

        _panel = new System.Windows.Forms.Panel
        {
            Dock = System.Windows.Forms.DockStyle.Fill,
            BackColor = System.Drawing.Color.Black
        };

        session.Host.Dock = System.Windows.Forms.DockStyle.Fill;
        _panel.Controls.Add(session.Host);
        FormsHost.Child = _panel;

        // 这里不要手动 CreateControl()。
        // 句柄必须由「已经挂在可见父窗口上」的容器去创建，控件才能完成 OLE 就地激活；
        // 提前强建会得到一个不会拨号的空壳。会话侧会等 HandleCreated 再发起连接。

        session.StateChanged += OnStateChanged;

        // 窗口/标签尺寸变化 → 让远端分辨率跟着变（防抖，避免拖动过程中疯狂协商）
        FormsHost.SizeChanged += OnFormsHostSizeChanged;

        // 先切到「连接中」外观（同时把 WindowsFormsHost 显示出来），
        // 有真实尺寸之后 WPF 才会走到布局、WindowsFormsHost 才会创建子窗口。
        UpdateState();
        UpdateLayout();
    }

    private void OnFormsHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_session is not { } session || Visibility != Visibility.Visible)
        {
            return;
        }

        // 标签页被切走时 WPF 会把尺寸算成 0，这种变化要忽略
        if (FormsHost.ActualWidth < 200 || FormsHost.ActualHeight < 200)
        {
            return;
        }

        _resizeTimer ??= CreateResizeTimer();
        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    private DispatcherTimer CreateResizeTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(350)
        };

        timer.Tick += (_, _) =>
        {
            timer.Stop();

            if (_session is not { } session || _panel is null)
            {
                return;
            }

            var size = _panel.ClientSize;
            if (size.Width >= 200 && size.Height >= 200)
            {
                session.UpdateDisplaySize(size.Width, size.Height);
            }
        };

        return timer;
    }

    /// <summary>
    /// 连接阶段抛出的异常（隧道打不通、控件不可用等）。
    /// <paramref name="diagnostics"/> 是完整错误/探测报告，放在提示文字的 ToolTip 里，
    /// 避免把 COM HRESULT 或几十行诊断直接糊在界面上。
    /// </summary>
    public void ShowFailure(string message, string? diagnostics = null)
    {
        OverlayTitle.Text = "连接失败";
        OverlayDetail.Text = message;
        OverlayDetail.ToolTip = string.IsNullOrWhiteSpace(diagnostics) ? null : diagnostics;
        OverlayReconnectButton.Visibility = Visibility.Visible;
        OverlayExternalButton.Visibility = Visibility.Visible;
        StatusText = "连接失败";
        StatusBrush = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
        FormsHost.Visibility = Visibility.Collapsed;
        Overlay.Visibility = Visibility.Visible;
        PresentationChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 把承载控件的原生窗口从 WindowsFormsHost 上摘下来，但不销毁它。
    /// 关闭会话时要在「RDP 控件自己走完断开流程」之后才能真正 Dispose，
    /// 所以先摘、再断、最后才是 Detach。
    /// </summary>
    public void HideFromHost()
    {
        if (FormsHost.Child is not null)
        {
            FormsHost.Child = null;
        }
    }

    public void Detach()
    {
        if (_session is not null)
        {
            _session.StateChanged -= OnStateChanged;
        }

        FormsHost.SizeChanged -= OnFormsHostSizeChanged;
        _resizeTimer?.Stop();
        _resizeTimer = null;

        FormsHost.Child = null;
        _panel?.Dispose();
        _panel = null;
        _session = null;
    }

    private void OnStateChanged(object? sender, EventArgs e) => UpdateState();

    private void UpdateState()
    {
        if (_session is not { } session)
        {
            return;
        }

        switch (session.State)
        {
            case RemoteSessionState.Connected:
                StatusText = "已连接";
                StatusBrush = new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E));
                FormsHost.Visibility = Visibility.Visible;
                Overlay.Visibility = Visibility.Collapsed;
                break;

            case RemoteSessionState.Disconnected:
                StatusText = "已断开";
                StatusBrush = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF));
                OverlayTitle.Text = "会话已断开";
                OverlayDetail.Text = "远端可能已注销、锁屏超时，或网络/代理链路中断。";
                OverlayReconnectButton.Visibility = Visibility.Visible;
                OverlayExternalButton.Visibility = Visibility.Collapsed;
                FormsHost.Visibility = Visibility.Collapsed;
                Overlay.Visibility = Visibility.Visible;
                break;

            case RemoteSessionState.Failed:
                StatusText = "连接失败";
                StatusBrush = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));
                OverlayTitle.Text = "连接失败";
                OverlayDetail.Text = session.StatusText;
                OverlayDetail.ToolTip = string.IsNullOrWhiteSpace(session.FailureDiagnostics)
                    ? null
                    : session.FailureDiagnostics;
                OverlayReconnectButton.Visibility = Visibility.Visible;
                OverlayExternalButton.Visibility = Visibility.Visible;
                FormsHost.Visibility = Visibility.Collapsed;
                Overlay.Visibility = Visibility.Visible;
                break;

            default:
                // 连接中就让 RDP 控件自己画（它会显示系统原生的进度画面），
                // 覆盖层一旦显示反而会因为 WinForms airspace 把它整个盖住，什么都看不到。
                StatusText = session.StatusText;
                StatusBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
                FormsHost.Visibility = Visibility.Visible;
                Overlay.Visibility = Visibility.Collapsed;
                break;
        }

        PresentationChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnDisconnectClick(object sender, RoutedEventArgs e)
        => CloseRequested?.Invoke(this, EventArgs.Empty);

    private void OnReconnectClick(object sender, RoutedEventArgs e)
        => ReconnectRequested?.Invoke(this, EventArgs.Empty);

    private void OnExternalClick(object sender, RoutedEventArgs e)
        => OpenExternalRequested?.Invoke(this, EventArgs.Empty);
}
