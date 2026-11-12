using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using RemoteDesk.App.Sessions;
using RemoteDesk.App.ViewModels;
using RemoteDesk.App.Views;
using RemoteDesk.Core.Models;
using RemoteDesk.Core.Proxy;
using RemoteDesk.Core.Rdp;
using RemoteDesk.Core.Security;
using RemoteDesk.Core.Tunnel;

namespace RemoteDesk.App;

public partial class MainWindow : Window
{
    private static readonly object ConfigTabKey = new();

    private readonly MainViewModel _vm = new();
    private readonly Dictionary<ConnectionProfile, SessionTabView> _sessionViews = new();
    private readonly Dictionary<object, TabHeader> _tabHeaders = new();

    private ProfileEditor _editor = null!;
    private object _activeKey = ConfigTabKey;
    private readonly UiState _uiState = UiState.Load();

    public MainWindow()
    {
        InitializeComponent();

        DataContext = _vm;
        _vm.Load();

        BuildConfigTab();
        _vm.Log(TunnelLogLevel.Info, "就绪。左侧选会话，点「连接」即可在右侧标签页里打开桌面。");
        UpdateShellState();

        // 恢复上次拖出来的侧栏宽度
        SidebarColumn.Width = new GridLength(
            Math.Clamp(_uiState.SidebarWidth, SidebarColumn.MinWidth, SidebarColumn.MaxWidth));
    }

    private void OnSidebarSplitterDragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        // GridSplitter 拖过之后会把两列都写成固定像素宽，内容列就失去弹性了
        // （窗口再放大时右侧会空出来）。这里把内容列复位成星号宽度，只留侧栏固定。
        SidebarColumn.Width = new GridLength(SidebarColumn.ActualWidth);
        ContentColumn.Width = new GridLength(1, GridUnitType.Star);

        _uiState.SidebarWidth = SidebarColumn.ActualWidth;

        if (!SuppressConfigSave)
        {
            _uiState.Save();
        }
    }

    // ================= 最大化布局 / 全屏 =================
    // 最大化布局：只藏侧栏和状态栏，窗口边框、标题栏、标签栏都留着（否则没有地方点回来）。
    // 全屏：连标题栏一起藏掉铺满整块屏幕，退出靠系统级热键 Ctrl+Alt+Break——
    //       全屏时键盘被远端 RDP 控件接管，WPF 这边收不到 Esc。

    private bool _layoutMaximized;
    private bool _fullscreen;
    private WindowStyle _savedWindowStyle;
    private WindowState _savedWindowState;
    private ResizeMode _savedResizeMode;
    private bool _savedTopmost;
    private IntPtr _hwnd;
    private HwndSource? _hwndSource;

    private const int HotkeyFullscreen = 0x9001;
    private const uint ModAlt = 0x0001;
    private const uint ModControl = 0x0002;
    private const uint VkCancelOrBreak = 0x03;
    private const int WmHotkey = 0x0312;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _hwnd = new WindowInteropHelper(this).Handle;
        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        // 注册失败（被别的程序占用）不影响其余功能，只是全屏时少一条退路
        if (!RegisterHotKey(_hwnd, HotkeyFullscreen, ModControl | ModAlt, VkCancelOrBreak))
        {
            _vm.Log(TunnelLogLevel.Warning,
                "无法注册退出全屏热键 Ctrl+Alt+Break（可能被其他程序占用），全屏时请用 Esc 退出。");
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyFullscreen && _fullscreen)
        {
            ExitFullscreen();
            handled = true;
        }

        return IntPtr.Zero;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        // 焦点在 WPF 这边时（还没连上/PDA 面板），Esc 也能退出全屏
        if (_fullscreen && e.Key == Key.Escape)
        {
            ExitFullscreen();
            e.Handled = true;
            return;
        }

        base.OnPreviewKeyDown(e);
    }

    private void OnToggleMaximizeLayoutClick(object sender, RoutedEventArgs e)
    {
        if (_fullscreen)
        {
            ExitFullscreen();
            return;
        }

        SetLayoutMaximized(!_layoutMaximized);
    }

    private void OnToggleFullscreenClick(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void SetLayoutMaximized(bool on)
    {
        _layoutMaximized = on;
        ApplyChrome();
    }

    private void ToggleFullscreen()
    {
        if (_fullscreen)
        {
            ExitFullscreen();
        }
        else
        {
            EnterFullscreen();
        }
    }

    private void EnterFullscreen()
    {
        if (_fullscreen)
        {
            return;
        }

        _savedWindowStyle = WindowStyle;
        _savedWindowState = WindowState;
        _savedResizeMode = ResizeMode;
        _savedTopmost = Topmost;
        _fullscreen = true;

        // 先去边框、回到 Normal 再 Maximized：已经最大化时直接改 WindowStyle，
        // 会沿用按「带边框」算出的工作区尺寸，铺不满屏幕也盖不住任务栏。
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;

        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
        }

        WindowState = WindowState.Maximized;
        Topmost = true;

        ApplyChrome();
    }

    private void ExitFullscreen()
    {
        if (!_fullscreen)
        {
            return;
        }

        _fullscreen = false;
        Topmost = _savedTopmost;
        WindowState = WindowState.Normal;
        WindowStyle = _savedWindowStyle;
        ResizeMode = _savedResizeMode;
        WindowState = _savedWindowState;

        ApplyChrome();
    }

    /// <summary>按当前模式显示/隐藏侧栏、状态栏、标签栏。</summary>
    private void ApplyChrome()
    {
        var hideSidebar = _layoutMaximized || _fullscreen;
        var hideStatusBar = _layoutMaximized || _fullscreen;
        var hideTabBar = _fullscreen;

        var sidebarVisibility = hideSidebar ? Visibility.Collapsed : Visibility.Visible;
        SidebarPanel.Visibility = sidebarVisibility;
        SidebarDividerBg.Visibility = sidebarVisibility;
        SidebarDividerLine.Visibility = sidebarVisibility;
        SidebarSplitter.Visibility = sidebarVisibility;

        // MinWidth 不放开的话，宽度设成 0 也会被撑在 180
        SidebarColumn.MinWidth = hideSidebar ? 0 : 180;
        SidebarColumn.Width = hideSidebar
            ? new GridLength(0)
            : new GridLength(Math.Clamp(
                _uiState.SidebarWidth, SidebarColumn.MinWidth, SidebarColumn.MaxWidth));
        SplitterColumn.Width = hideSidebar ? new GridLength(0) : new GridLength(4);

        ContentColumn.Width = new GridLength(1, GridUnitType.Star);
        StatusBarHost.Visibility = hideStatusBar ? Visibility.Collapsed : Visibility.Visible;
        TabBarHost.Visibility = hideTabBar ? Visibility.Collapsed : Visibility.Visible;

        MaximizeLayoutButton.Content = _layoutMaximized ? "还原" : "最大化";
        FullscreenButton.Content = _fullscreen ? "退出全屏" : "全屏";
    }

    // ---- 自检入口 ----

    internal void SetLayoutMaximizedForTest(bool on) => SetLayoutMaximized(on);

    internal void SetFullscreenForTest(bool on)
    {
        if (on)
        {
            EnterFullscreen();
        }
        else
        {
            ExitFullscreen();
        }
    }

    internal string ModeSnapshot(string tag) =>
        $"{tag}: sidebar={SidebarPanel.Visibility} status={StatusBarHost.Visibility}"
        + $" tab={TabBarHost.Visibility} sideW={SidebarColumn.ActualWidth:F0}"
        + $" contentW={ContentColumn.ActualWidth:F0} style={WindowStyle} state={WindowState}";

    internal bool SidebarVisible => SidebarPanel.Visibility == Visibility.Visible;

    internal bool StatusBarVisible => StatusBarHost.Visibility == Visibility.Visible;

    internal bool TabBarVisible => TabBarHost.Visibility == Visibility.Visible;

    internal double ContentWidth => ContentColumn.ActualWidth;

    // ================= 自检：真实鼠标拖动分隔条 =================
    // GridSplitter 没有可编程的拖动 API，只能靠 Win32 打真实鼠标事件来验证链路。

    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    /// <summary>
    /// 自检用：把分隔条拖 <paramref name="deltaX"/> 像素，返回拖动前后侧栏的实际宽度。
    /// 两个值相等就说明拖动根本没生效。
    /// </summary>
    internal async Task<(double Before, double After)> DragSidebarForTestAsync(int deltaX)
    {
        var before = SidebarColumn.ActualWidth;

        var local = new Point(
            Math.Max(1, SidebarSplitter.ActualWidth / 2),
            Math.Max(80, SidebarSplitter.ActualHeight / 2));
        var screen = SidebarSplitter.PointToScreen(local);

        var x0 = (int)Math.Round(screen.X);
        var y0 = (int)Math.Round(screen.Y);

        // 自检会挪动真实鼠标，结束后放回原处
        GetCursorPos(out var origin);

        SetCursorPos(x0, y0);
        await Task.Delay(120);

        mouse_event(MouseLeftDown, 0, 0, 0, UIntPtr.Zero);
        await Task.Delay(120);

        const int steps = 12;
        for (var i = 1; i <= steps; i++)
        {
            SetCursorPos(x0 + deltaX * i / steps, y0);
            await Task.Delay(25);
        }

        mouse_event(MouseLeftUp, 0, 0, 0, UIntPtr.Zero);
        await Task.Delay(250);

        SetCursorPos(origin.X, origin.Y);

        return (before, SidebarColumn.ActualWidth);
    }

    // ================= 标签页骨架 =================

    private sealed record TabHeader(Border Container, TextBlock Label, Ellipse Dot, Button Close);

    private void BuildConfigTab()
    {
        _editor = new ProfileEditor();
        _editor.OpenExternalRequested += OnOpenExternalRequested;
        ContentHost.Children.Add(_editor);

        var header = CreateTabHeader("配置", closable: false,
            onActivate: () => Activate(ConfigTabKey),
            onClose: null);

        _tabHeaders[ConfigTabKey] = header;
        TabStrip.Children.Add(header.Container);

        Activate(ConfigTabKey);
    }

    private TabHeader CreateTabHeader(string title, bool closable, Action onActivate, Action? onClose)
    {
        var dot = new Ellipse
        {
            Width = 7,
            Height = 7,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Fill = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF)),
            Visibility = closable ? Visibility.Visible : Visibility.Collapsed
        };

        var label = new TextBlock
        {
            Text = title,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource("SidebarSubTextBrush")
        };

        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(dot);
        panel.Children.Add(label);

        Button? close = null;
        if (closable && onClose is not null)
        {
            close = new Button
            {
                Content = "✕",
                FontSize = 10,
                Padding = new Thickness(4, 0, 4, 0),
                Margin = new Thickness(8, 0, 0, 0),
                Style = (Style)FindResource("LinkButton"),
                Foreground = (Brush)FindResource("SidebarSubTextBrush"),
                ToolTip = "关闭此会话"
            };
            close.Click += (_, _) => onClose();
            panel.Children.Add(close);
        }

        var container = new Border
        {
            Padding = new Thickness(14, 7, 12, 7),
            Margin = new Thickness(0, 3, 2, 0),
            CornerRadius = new CornerRadius(6, 6, 0, 0),
            BorderThickness = new Thickness(0, 0, 0, 2),
            BorderBrush = Brushes.Transparent,
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = panel
        };

        container.MouseLeftButtonUp += (_, _) => onActivate();

        return new TabHeader(container, label, dot, close ?? new Button());
    }

    private void Activate(object key)
    {
        _activeKey = key;

        foreach (var (headerKey, header) in _tabHeaders)
        {
            var active = Equals(headerKey, key);
            header.Container.Background = active
                ? (Brush)FindResource("SidebarActiveBrush")
                : Brushes.Transparent;
            header.Container.BorderBrush = active
                ? (Brush)FindResource("AccentBrush")
                : Brushes.Transparent;
            header.Label.Foreground = (Brush)FindResource(active ? "SidebarTextBrush" : "SidebarSubTextBrush");
            header.Label.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        _editor.Visibility = key == ConfigTabKey ? Visibility.Visible : Visibility.Collapsed;

        foreach (var (profile, view) in _sessionViews)
        {
            view.Visibility = Equals(profile, key) ? Visibility.Visible : Visibility.Collapsed;
        }

        UpdateShellState();
    }

    private void CloseTabHeader(object key)
    {
        if (_tabHeaders.Remove(key, out var header))
        {
            TabStrip.Children.Remove(header.Container);
        }
    }

    private void UpdateShellState()
    {
        SessionCountLabel.Text = _sessionViews.Count == 0 ? string.Empty : $"{_sessionViews.Count} 个活动";

        if (_activeKey is ConnectionProfile active
            && _sessionViews.TryGetValue(active, out var view)
            && view.Session is { } session)
        {
            // 状态栏接管原来会话页工具条的职责：状态词 + 灯色 + 端点 + 重连/断开
            DisconnectButton.IsEnabled = true;
            ReconnectButton.IsEnabled = true;
            SessionStatusText.Text = view.StatusText;
            StatusDot.Fill = view.StatusBrush;
            SessionInfo.Text = string.IsNullOrEmpty(view.EndpointText)
                ? $"{session.Profile.TargetEndpoint} · 隧道 {session.LocalEndpoint}"
                : view.EndpointText;
        }
        else
        {
            DisconnectButton.IsEnabled = false;
            ReconnectButton.IsEnabled = false;
            SessionStatusText.Text = _sessionViews.Count > 0
                ? $"{_sessionViews.Count} 个会话运行中"
                : "未连接";
            StatusDot.Fill = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF));
            SessionInfo.Text = string.Empty;
        }
    }

    // ================= 侧栏右键菜单 =================

    /// <summary>右键落在哪一项上。null 表示点在空白处，不该弹菜单。</summary>
    private ConnectionProfile? _contextMenuTarget;

    private void OnSessionListRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        _contextMenuTarget = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)
            ?.DataContext as ConnectionProfile;

        if (_contextMenuTarget is { } profile)
        {
            SessionList.SelectedItem = profile;
        }
    }

    private void OnSessionListContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_contextMenuTarget is not { } profile)
        {
            e.Handled = true;
            return;
        }

        // 断开 / 重连只对有活动会话的主机有意义
        var running = _sessionViews.ContainsKey(profile);
        MenuDisconnect.IsEnabled = running;
        MenuReconnect.IsEnabled = running;
    }

    private async void OnSessionMenuConnect(object sender, RoutedEventArgs e)
    {
        if (_contextMenuTarget is not { } profile)
        {
            return;
        }

        _vm.SelectedProfile = profile;

        if (_sessionViews.ContainsKey(profile))
        {
            Activate(profile);
            return;
        }

        await StartSessionAsync(profile);
    }

    private async void OnSessionMenuDisconnect(object sender, RoutedEventArgs e)
    {
        if (_contextMenuTarget is not { } profile)
        {
            return;
        }

        await CloseSessionAsync(profile);
    }

    private async void OnSessionMenuReconnect(object sender, RoutedEventArgs e)
    {
        if (_contextMenuTarget is not { } profile)
        {
            return;
        }

        _vm.SelectedProfile = profile;

        if (!_sessionViews.ContainsKey(profile))
        {
            await StartSessionAsync(profile);
            return;
        }

        await ReconnectAsync(profile);
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T match)
            {
                return match;
            }

            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }

        return null;
    }

    private const uint MouseRightDown = 0x0008;
    private const uint MouseRightUp = 0x0010;

    /// <summary>在侧栏第 <paramref name="index"/> 项上打一次真实右键，返回菜单是否弹出。</summary>
    private async Task<bool> OpenContextMenuAsync(int index)
    {
        if (SessionList.ItemContainerGenerator.ContainerFromIndex(index) is not ListBoxItem item)
        {
            return false;
        }

        var screen = item.PointToScreen(new Point(90, Math.Max(6, item.ActualHeight / 2)));
        GetCursorPos(out var origin);

        SetCursorPos((int)Math.Round(screen.X), (int)Math.Round(screen.Y));
        await Task.Delay(150);

        mouse_event(MouseRightDown, 0, 0, 0, UIntPtr.Zero);
        await Task.Delay(60);
        mouse_event(MouseRightUp, 0, 0, 0, UIntPtr.Zero);
        await Task.Delay(450);

        SetCursorPos(origin.X, origin.Y);
        return SessionList.ContextMenu?.IsOpen == true;
    }

    /// <summary>
    /// 自检用：在侧栏第一项上打一次真实右键，回报菜单状态。
    /// <paramref name="keepOpen"/> 为 true 时菜单保持打开，便于调用方截图。
    /// </summary>
    internal async Task<string> TestSessionMenuAsync(bool keepOpen = true)
    {
        var opened = await OpenContextMenuAsync(0);
        if (!opened)
        {
            return "MENU_OPEN=false\nREASON=右键未弹出菜单（可能没有会话项）";
        }

        var menu = SessionList.ContextMenu;
        var running = _contextMenuTarget is { } p && _sessionViews.ContainsKey(p);

        var report = string.Join('\n',
            "MENU_OPEN=True",
            $"TARGET={_contextMenuTarget?.DisplayTitle ?? "(null)"}",
            $"ITEM_COUNT={menu?.Items.Count ?? 0}",
            $"TARGET_HAS_SESSION={running}",
            $"CONNECT_ENABLED={MenuConnect.IsEnabled}",
            $"DISCONNECT_ENABLED={MenuDisconnect.IsEnabled}",
            $"RECONNECT_ENABLED={MenuReconnect.IsEnabled}");

        if (!keepOpen && menu is not null)
        {
            menu.IsOpen = false;
        }

        return report;
    }

    /// <summary>
    /// 自检用：走一次「右键 → 点『断开』」，确认菜单命令真的作用到了会话上。
    /// </summary>
    internal async Task<string> TestMenuDisconnectAsync()
    {
        var before = _sessionViews.Count;

        var opened = await OpenContextMenuAsync(0);
        var enabled = MenuDisconnect.IsEnabled;

        if (SessionList.ContextMenu is { } menu)
        {
            menu.IsOpen = false;
        }

        if (!opened || !enabled)
        {
            return string.Join('\n',
                "MENU_DISCONNECT=skipped",
                $"MENU_OPEN={opened}",
                $"DISCONNECT_ENABLED={enabled}",
                $"SESSIONS_BEFORE={before}");
        }

        // 等价于用户点了这一项（走的是同一个 Click 处理器，不强求鼠标落点）
        MenuDisconnect.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Task.Delay(2500);

        return string.Join('\n',
            "MENU_DISCONNECT=ok",
            $"DISCONNECT_ENABLED={enabled}",
            $"SESSIONS_BEFORE={before}",
            $"SESSIONS_AFTER={_sessionViews.Count}");
    }

    // ================= 连接 / 断开 =================

    private async void OnConnectClick(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedProfile is not { } profile)
        {
            return;
        }

        if (_sessionViews.ContainsKey(profile))
        {
            Activate(profile);
            return;
        }

        await StartSessionAsync(profile);
    }

    private async Task StartSessionAsync(ConnectionProfile profile)
    {
        var error = ValidateProfile(profile);
        if (error is not null)
        {
            MessageBox.Show(error, "配置不完整", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SetBusy(true);
        SaveQuietly();

        var view = CreateSessionTab(profile);

        // 先切到该标签页：RDP 控件必须有真实窗口和尺寸才会真正发起连接，
        // 在隐藏状态下调 Connect() 会静默无事发生（tunnelConns 一直是 0）。
        Activate(profile);

        try
        {
            var connector = ProxyConnectorFactory.Create(profile.Proxy);
            _vm.Log(TunnelLogLevel.Info,
                $"准备连接 {profile.TargetEndpoint}，代理：{connector.DisplayName}");

            // 先探一次：把「本机→代理」和「代理→目标」分开暴露，
            // 免得 RDP 控件只丢一句笼统的失败。
            var probe = await ConnectivityTester.TestAsync(profile.Proxy, profile.Host, profile.Port);
            foreach (var step in probe.Steps)
            {
                _vm.Log(probe.Success ? TunnelLogLevel.Info : TunnelLogLevel.Warning, $"探测：{step}");
            }

            if (!probe.Success)
            {
                _vm.Log(TunnelLogLevel.Warning, $"通道探测未通过（{probe.ElapsedText}），仍将尝试连接");
            }

            if (!EnsureCredential(profile))
            {
                CloseSession(profile);
                return;
            }

            var session = EmbeddedSession.Create(profile, (level, message) => _vm.Log(level, message));
            view.Attach(session);
            session.StateChanged += (_, _) =>
            {
                UpdateTabDot(profile);
                if (Equals(_activeKey, profile))
                {
                    UpdateShellState();
                }
            };

            // 等一帧，让 WindowsFormsHost 真正建好子窗口，再发起连接
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);

            session.Connect();
            profile.IsRunning = true;

            _vm.Log(TunnelLogLevel.Info,
                $"已将 RDP 引擎指向本地隧道 {session.LocalEndpoint}，画面将显示在当前标签页。");
            _vm.Log(TunnelLogLevel.Info, $"宿主状态：{view.HostState}");
        }
        catch (Exception ex)
        {
            _vm.Log(TunnelLogLevel.Error, $"连接失败：{ex.Message}");
            view.ShowFailure(ex.Message);
            profile.IsRunning = false;
            Activate(profile);
        }
        finally
        {
            SetBusy(false);
            UpdateShellState();
        }
    }

    private SessionTabView CreateSessionTab(ConnectionProfile profile)
    {
        var view = new SessionTabView();
        view.CloseRequested += async (_, _) => await CloseSessionAsync(profile);
        view.ReconnectRequested += async (_, _) => await ReconnectAsync(profile);

        _sessionViews[profile] = view;
        ContentHost.Children.Add(view);
        view.Visibility = Visibility.Collapsed;

        // 会话页不再自己画状态条，状态词/灯色一变就通知主窗口刷新底部状态栏
        view.PresentationChanged += (_, _) =>
        {
            UpdateTabDot(profile);

            if (Equals(_activeKey, profile))
            {
                UpdateShellState();
            }
        };

        var header = CreateTabHeader(profile.DisplayTitle, closable: true,
            onActivate: () => Activate(profile),
            onClose: () => _ = CloseSessionAsync(profile));

        _tabHeaders[profile] = header;
        TabStrip.Children.Add(header.Container);

        profile.PropertyChanged += OnProfilePropertyChanged;

        return view;
    }

    private void OnProfilePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ConnectionProfile profile || e.PropertyName != nameof(ConnectionProfile.Name))
        {
            return;
        }

        if (_tabHeaders.TryGetValue(profile, out var header))
        {
            header.Label.Text = profile.DisplayTitle;
        }
    }

    private void UpdateTabDot(ConnectionProfile profile)
    {
        if (!_tabHeaders.TryGetValue(profile, out var header) ||
            !_sessionViews.TryGetValue(profile, out var view))
        {
            return;
        }

        header.Dot.Fill = view.Session?.State switch
        {
            RemoteSessionState.Connected => new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E)),
            RemoteSessionState.Failed => new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44)),
            RemoteSessionState.Disconnected => new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF)),
            _ => new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B))
        };
    }

    private async void OnDisconnectClick(object sender, RoutedEventArgs e)
    {
        if (_activeKey is not ConnectionProfile profile)
        {
            return;
        }

        await CloseSessionAsync(profile);
    }

    /// <summary>状态栏的「重新连接」：关掉当前会话再重新建一条。</summary>
    private async void OnReconnectClick(object sender, RoutedEventArgs e)
    {
        if (_activeKey is not ConnectionProfile profile || !_sessionViews.ContainsKey(profile))
        {
            return;
        }

        await ReconnectAsync(profile);
    }

    private async Task ReconnectAsync(ConnectionProfile profile)
    {
        await CloseSessionAsync(profile, activateFallback: false);
        await StartSessionAsync(profile);
    }

    private void CloseSession(ConnectionProfile profile) => _ = CloseSessionAsync(profile);

    private async Task CloseSessionAsync(ConnectionProfile profile, bool activateFallback = true)
    {
        if (!_sessionViews.TryGetValue(profile, out var view))
        {
            return;
        }

        _sessionViews.Remove(profile);
        profile.PropertyChanged -= OnProfilePropertyChanged;
        profile.IsRunning = false;

        var session = view.Session;
        ContentHost.Children.Remove(view);
        CloseTabHeader(profile);

        // 先把控件从窗口摘下来（Dispose 会销毁 AxHost 持有的 COM 对象），
        // 否则后面 Disconnect() 就是在已释放的 COM 对象上调用。
        // 顺序：移出可视树 → 让控件自己走 RDP 断开 → 再真正析构。
        view.HideFromHost();

        if (session is not null)
        {
            try
            {
                await session.DisconnectAsync();
                await session.DisposeAsync();
            }
            catch (Exception ex)
            {
                _vm.Log(TunnelLogLevel.Warning, $"关闭会话时出现异常：{ex.Message}");
            }
        }

        view.Detach();

        _vm.Log(TunnelLogLevel.Info, $"会话「{profile.DisplayTitle}」已关闭。");

        if (activateFallback && Equals(_activeKey, profile))
        {
            if (_sessionViews.Keys.FirstOrDefault() is { } next)
            {
                Activate(next);
            }
            else
            {
                Activate(ConfigTabKey);
            }
        }
        else
        {
            UpdateShellState();
        }
    }

    // ================= 连通性测试 =================

    private async void OnTestClick(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedProfile is not { } profile)
        {
            return;
        }

        var error = ValidateProfile(profile);
        if (error is not null)
        {
            MessageBox.Show(error, "配置不完整", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SetBusy(true);
        try
        {
            _vm.Log(TunnelLogLevel.Info, "开始连通性测试…");
            var result = await ConnectivityTester.TestAsync(profile.Proxy, profile.Host, profile.Port);

            foreach (var step in result.Steps)
            {
                _vm.Log(result.Success ? TunnelLogLevel.Info : TunnelLogLevel.Error, $"探测：{step}");
            }

            MessageBox.Show($"{result.Message}\n\n耗时 {result.ElapsedText}",
                result.Success ? "连通性测试通过" : "连通性测试失败",
                MessageBoxButton.OK,
                result.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false);
        }
    }

    // ================= 会话列表操作 =================

    private void OnNewClick(object sender, RoutedEventArgs e)
    {
        var profile = _vm.CreateNewProfile();
        _vm.Profiles.Add(profile);
        _vm.SelectedProfile = profile;
        _vm.Save();
        Activate(ConfigTabKey);
        _vm.Log(TunnelLogLevel.Info, $"已新建连接「{profile.Name}」，请填写目标地址与代理信息。");
    }

    private void OnDuplicateClick(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedProfile is not { } source)
        {
            return;
        }

        var copy = source.CloneAsNew(source.Name + " 副本");
        copy.LoopbackAddress = _vm.AllocateLoopbackAddress();
        var index = _vm.Profiles.IndexOf(source);
        _vm.Profiles.Insert(index + 1, copy);
        _vm.SelectedProfile = copy;
        _vm.Save();
    }

    private async void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedProfile is not { } target)
        {
            return;
        }

        var hasCredential = WindowsCredentialStore.RdpCredentialExists(target.EffectiveLoopbackAddress);

        var message = $"确定删除连接「{target.DisplayTitle}」？";
        if (_sessionViews.ContainsKey(target))
        {
            message += "\n\n该连接正在使用中，将先断开当前会话。";
        }

        if (hasCredential)
        {
            message += $"\n\n该连接在 Windows 凭据管理器中有密码记录（{target.CredentialTarget}），将被一并删除。";
        }

        if (MessageBox.Show(message, "删除确认",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        if (_sessionViews.ContainsKey(target))
        {
            await CloseSessionAsync(target);
        }

        if (hasCredential)
        {
            WindowsCredentialStore.DeleteRdpCredential(target.EffectiveLoopbackAddress);
            _vm.Log(TunnelLogLevel.Info, $"已一并删除 Windows 凭据 {target.CredentialTarget}。");
        }

        var index = _vm.Profiles.IndexOf(target);
        _vm.Profiles.Remove(target);
        _vm.SelectedProfile = _vm.Profiles.Count > 0
            ? _vm.Profiles[Math.Clamp(index, 0, _vm.Profiles.Count - 1)]
            : null;
        _vm.Save();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        var keyword = SearchBox.Text.Trim();
        SearchPlaceholder.Visibility = keyword.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var view = CollectionViewSource.GetDefaultView(_vm.Profiles);

        if (keyword.Length == 0)
        {
            view.Filter = null;
            return;
        }

        view.Filter = item =>
        {
            if (item is not ConnectionProfile p)
            {
                return false;
            }

            return p.DisplayTitle.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                   || p.TargetEndpoint.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                   || p.ProxySummary.Contains(keyword, StringComparison.OrdinalIgnoreCase);
        };
    }

    // ================= 备选：外部 mstsc =================

    private async void OnOpenExternalRequested(object? sender, EventArgs e)
    {
        if (_vm.SelectedProfile is not { } profile)
        {
            return;
        }

        var error = ValidateProfile(profile);
        if (error is not null)
        {
            MessageBox.Show(error, "配置不完整", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SetBusy(true);
        TunnelServer? tunnel = null;
        try
        {
            if (!EnsureCredential(profile))
            {
                return;
            }

            var connector = ProxyConnectorFactory.Create(profile.Proxy);
            tunnel = TunnelServer.Start(connector, profile.Host, profile.Port, 0,
                profile.EffectiveLoopbackAddress);
            tunnel.Log += (_, logEvent) => _vm.Log(logEvent.Level, logEvent.Message);

            var session = RdpLauncher.Start(profile, tunnel);
            _vm.Log(TunnelLogLevel.Info,
                $"已用系统 mstsc 打开（PID {session.ProcessId}），本地入口 {tunnel.BindAddress}:{tunnel.LocalPort}");

            var startedAt = DateTime.UtcNow;
            var captured = tunnel;
            _ = session.WaitForExitAsync().ContinueWith(async _ =>
            {
                if (DateTime.UtcNow - startedAt < TimeSpan.FromSeconds(6))
                {
                    _vm.Log(TunnelLogLevel.Warning,
                        "系统 mstsc 启动后很快退出。常见原因：目标拒绝连接、凭据错误、CredSSP 校验失败。");
                }

                await captured.DisposeAsync();
                await session.DisposeAsync();
            }, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            _vm.Log(TunnelLogLevel.Error, $"外部打开失败：{ex.Message}");
            MessageBox.Show(ex.Message, "打开失败", MessageBoxButton.OK, MessageBoxImage.Error);

            if (tunnel is not null)
            {
                await tunnel.DisposeAsync();
            }
        }
        finally
        {
            SetBusy(false);
        }
    }

    // ================= 日志 / 杂项 =================

    private void OnOpenConfigFolderClick(object sender, RoutedEventArgs e)
    {
        var dir = System.IO.Path.GetDirectoryName(_vm.ConfigFilePath);
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }

        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{dir}\"",
            UseShellExecute = true
        });
    }

    private void SetBusy(bool busy)
    {
        _vm.IsBusy = busy;
        ConnectButton.IsEnabled = !busy;
        DisconnectButton.IsEnabled = !busy && _activeKey is ConnectionProfile;
    }

    /// <summary>
    /// 写入 Windows 凭据管理器——只在「用系统 mstsc 打开」时需要。
    /// 内嵌模式通过 ClearTextPassword 直接把密码交给控件，不产生凭据条目。
    /// </summary>
    private bool EnsureCredential(ConnectionProfile profile)
    {
        if (!profile.SavePasswordToCredentialStore)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(profile.Password) || string.IsNullOrWhiteSpace(profile.UserName))
        {
            _vm.Log(TunnelLogLevel.Warning,
                "已勾选「写入凭据管理器」但用户名或密码为空，本次跳过写入。");
            return true;
        }

        try
        {
            WindowsCredentialStore.SaveRdpCredential(
                profile.EffectiveLoopbackAddress, profile.CredentialUserName, profile.Password);
            _vm.Log(TunnelLogLevel.Info, $"已写入 Windows 凭据 {profile.CredentialTarget}。");
            return true;
        }
        catch (Exception ex)
        {
            _vm.Log(TunnelLogLevel.Error, $"写入 Windows 凭据失败：{ex.Message}");
            return true;
        }
    }

    private static string? ValidateProfile(ConnectionProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.Host))
        {
            return "请填写目标主机地址（内网 IP 或域名）。";
        }

        if (profile.Port is < 1 or > 65535)
        {
            return "目标端口必须在 1~65535 之间。";
        }

        return ProxyConnectorFactory.Validate(profile.Proxy);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        SaveQuietly();

        if (!SuppressConfigSave && SidebarColumn.ActualWidth > 0)
        {
            _uiState.SidebarWidth = SidebarColumn.ActualWidth;
            _uiState.Save();
        }

        if (_hwnd != IntPtr.Zero)
        {
            UnregisterHotKey(_hwnd, HotkeyFullscreen);
        }

        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;

        foreach (var view in _sessionViews.Values.ToList())
        {
            view.Detach();
        }

        _sessionViews.Clear();
        base.OnClosing(e);
    }

    // ================= 诊断钩子（供 --ui-connect 自检使用） =================

    /// <summary>自检模式下不落盘，避免把测试连接写进用户配置。</summary>
    internal bool SuppressConfigSave { get; set; }

    internal async Task<string> TestConnectAsync(ConnectionProfile profile)
    {
        _vm.Profiles.Insert(0, profile);
        _vm.SelectedProfile = profile;
        await StartSessionAsync(profile);

        if (_sessionViews.TryGetValue(profile, out var view) && view.Session is { } session)
        {
            return $"{session.State}|{session.LocalEndpoint}";
        }

        return "no-session";
    }

    /// <summary>自检用：对当前活动会话走一遍「断开 → 重连」，验证释放顺序没把控件弄坏。</summary>
    internal async Task<bool> ReconnectActiveForTestAsync()
    {
        if (_activeKey is not ConnectionProfile profile || !_sessionViews.ContainsKey(profile))
        {
            return false;
        }

        await ReconnectAsync(profile);

        // 重连是异步的：这里等到真正 Connected 再判定，否则拿到的是 Connecting。
        for (var i = 0; i < 60; i++)
        {
            if (_sessionViews.TryGetValue(profile, out var v)
                && v.Session is { State: RemoteSessionState.Connected })
            {
                return true;
            }

            await Task.Delay(500);
        }

        return false;
    }

    /// <summary>自检用：主动断开当前活动会话。</summary>
    internal async Task DisconnectActiveForTestAsync()
    {
        if (_activeKey is ConnectionProfile profile)
        {
            await CloseSessionAsync(profile);
        }
    }

    internal string ActiveSessionState =>        _activeKey is ConnectionProfile p && _sessionViews.TryGetValue(p, out var v) && v.Session is { } s
            ? $"{p.DisplayTitle}|{s.State}|{s.StatusText}|{s.PollDebug}|{s.Diagnostics}"
            : "none";

    internal string DumpLog(int count)
    {
        var items = _vm.Logs.Skip(Math.Max(0, _vm.Logs.Count - count));
        return string.Join(Environment.NewLine, items.Select(l => $"{l.TimeText} {l.LevelText} {l.Message}"));
    }

    private void SaveQuietly()
    {
        if (!SuppressConfigSave)
        {
            _vm.Save();
        }
    }
}
