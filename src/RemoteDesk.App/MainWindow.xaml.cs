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
using System.Windows.Threading;
using RemoteDesk.App.Interop;
using RemoteDesk.App.Sessions;
using RemoteDesk.App.ViewModels;
using RemoteDesk.App.Views;
using RemoteDesk.Core.Models;
using RemoteDesk.Core.Proxy;
using RemoteDesk.Core.Rdp;
using RemoteDesk.Core.Security;
using RemoteDesk.Core.Tunnel;
using RemoteDesk.Core.Wake;

namespace RemoteDesk.App;

public partial class MainWindow : Window
{
    /// <summary>标题栏显示的版本号，与发布 tag 保持一致。</summary>
    private const string AppVersion = "v1.11.30c";

    private static readonly object ConfigTabKey = new();

    /// <summary>启动首页（九宫格）。不可关闭，永远排在第一个标签。</summary>
    private static readonly object HomeTabKey = new();

    /// <summary>全局设置（快捷键 / 全局代理 / 气泡大小）。以标签页打开，不再弹窗。</summary>
    private static readonly object SettingsTabKey = new();

    private readonly MainViewModel _vm = new();
    private readonly Dictionary<ConnectionProfile, SessionTabView> _sessionViews = new();
    private readonly Dictionary<object, TabHeader> _tabHeaders = new();

    private ProfileEditor _editor = null!;
    private HomeView _home = null!;
    private Views.GlobalSettingsView? _settingsView;
    // 启动就停在首页：不要再把「配置」页摆在最前面（第一台主机的表单）
    private object _activeKey = HomeTabKey;
    private readonly UiState _uiState = UiState.Load();

    /// <summary>进入配置页时留的值快照：「取消」用它把表单恢复原样。</summary>
    private ConnectionProfile? _editSnapshot;

    /// <summary>当前编辑的是刚「新建」出来、还没保存过的主机：取消时直接从列表里移除。</summary>
    private bool _editingIsNew;

    public MainWindow()
    {
        InitializeComponent();

        // 标题栏带上版本号。
        Title = $"{Title} {AppVersion}";

        DataContext = _vm;
        _vm.Load();

        // 「使用全局代理」的主机在列表/卡片上要显示全局代理摘要，把全局代理列表挂上去；
        // 列表里的每一条都要监听（改了即落盘 + 刷新摘要），增删之后重新挂一遍。
        TrackGlobalProxies();
        TrackWakeRelays();

        BuildConfigTab();
        BuildSettingsTab();
        BuildHomeTab();

        // 左栏换一台主机，配置页标题就跟着换成「配置 · 主机名」
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ViewModels.MainViewModel.SelectedProfile))
            {
                UpdateConfigTabTitle();

                // 表单是即时改在对象上的：换主机前先把上一台的改动落盘，
                // 再按新主机重新取快照（「取消」只影响当前这一台）
                if (_editSnapshot is not null)
                {
                    _vm.Save();
                    _editSnapshot = _vm.SelectedProfile?.Snapshot();
                    _editingIsNew = false;
                }
            }
        };

        _vm.Log(TunnelLogLevel.Info, "就绪。左侧选会话，点「连接」即可在右侧标签页里打开桌面。");

        UpdateShellState();

        // 还没连任何主机：最大化/全屏先禁用，连上之后由会话状态变化打开
        TrackSessionAvailability();

        // 恢复上次拖出来的侧栏宽度
        SidebarColumn.Width = new GridLength(
            Math.Clamp(_uiState.SidebarWidth, SidebarColumn.MinWidth, SidebarColumn.MaxWidth));

        // 气泡贴在内容区右缘，内容区尺寸或窗口位置一变就得重新贴；
        // 顺手把新的窗口矩形攒下来，等用户停手 0.8 秒再落盘（拖动过程中会连续触发）。
        ContentHost.SizeChanged += (_, _) => RepositionBubble();
        SizeChanged += (_, _) =>
        {
            RepositionBubble();
            ScheduleGeometrySave();
        };
        LocationChanged += (_, _) =>
        {
            RepositionBubble();
            ScheduleGeometrySave();
        };

        // 最小化时气泡跟窗口一起收起来；从任务栏还原后要按当前模式重新贴回去
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                StopLatencyWatch();
                HideAllBubbles();
            }
            else
            {
                UpdateFloatingBubble();
            }
        };
    }

    /// <summary>
    /// 把全局代理列表整体挂给 Core（ConnectionProfile 按 Id 取值），
    /// 并给每一条挂上「改动即落盘 + 刷新主机摘要」的监听。增删代理之后要再调一次。
    /// </summary>
    private void TrackGlobalProxies()
    {
        if (_uiState.GlobalProxies.Count == 0)
        {
            _uiState.GlobalProxies.Add(new ProxySettings());
        }

        ProxySettings.GlobalProxies = _uiState.GlobalProxies;

        foreach (var proxy in _uiState.GlobalProxies)
        {
            proxy.PropertyChanged -= OnGlobalProxyChanged;
            proxy.PropertyChanged += OnGlobalProxyChanged;
        }

        RefreshGlobalProxySummaries();
    }

    /// <summary>
    /// 把唤醒中继列表整体挂给 Core（主机的 WakeOnLanSettings 按 Id 取值），
    /// 并给每一条挂上「改动即落盘」的监听。增删中继之后要再调一次。
    /// </summary>
    private void TrackWakeRelays()
    {
        if (_uiState.WakeRelays.Count == 0)
        {
            _uiState.WakeRelays.Add(new WakeRelaySettings());
        }

        WakeRelaySettings.GlobalRelays = _uiState.WakeRelays;

        foreach (var relay in _uiState.WakeRelays)
        {
            relay.PropertyChanged -= OnWakeRelayChanged;
            relay.PropertyChanged += OnWakeRelayChanged;
        }
    }

    private void OnWakeRelayChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WakeRelaySettings.Id))
        {
            return;
        }

        if (!SuppressConfigSave)
        {
            _uiState.Save();
        }
    }

    private void OnGlobalProxyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Id 是稳定标识，改它不影响展示，也不必落盘
        if (e.PropertyName == nameof(ProxySettings.Id))
        {
            return;
        }

        // 名称 / 类型 / 地址变了：主机「代理」页的下拉项（名称 + 摘要）和只读展示都要跟着换，
        // 否则会一直挂着建项时的旧文字（「全局代理 1（直连）」这种）。
        if (_editor is not null)
        {
            _editor.RefreshProxySources();
        }

        RefreshGlobalProxySummaries();

        if (!SuppressConfigSave)
        {
            _uiState.Save();
        }
    }

    /// <summary>全局代理改过之后，列表/卡片上「全局代理 N（…）」那行要跟着变。</summary>
    private void RefreshGlobalProxySummaries()
    {
        foreach (var profile in _vm.Profiles)
        {
            profile.RefreshProxySummary();
        }
    }

    /// <summary>
    /// 某条全局代理被删掉后，主机里可能还记着它的 Id：清成空串，
    /// 由 ProxySettings.FindGlobal 回退到列表第一条，不会指向上不存在的代理。
    /// </summary>
    private void ClearDanglingGlobalProxyIds()
    {
        var changed = false;

        foreach (var profile in _vm.Profiles)
        {
            if (!profile.UseGlobalProxy || string.IsNullOrEmpty(profile.GlobalProxyId))
            {
                continue;
            }

            var alive = false;
            foreach (var proxy in _uiState.GlobalProxies)
            {
                if (string.Equals(proxy.Id, profile.GlobalProxyId, StringComparison.Ordinal))
                {
                    alive = true;
                    break;
                }
            }

            if (!alive)
            {
                profile.GlobalProxyId = string.Empty;
                changed = true;
            }
        }

        if (changed)
        {
            _vm.Save();
        }
    }

    /// <summary>
    /// 某条唤醒中继被删掉后，主机里可能还记着它的 Id：清成空串，
    /// 由 FindRelay 回退到列表第一条。
    /// </summary>
    private void ClearDanglingWakeRelayIds()
    {
        var changed = false;
        foreach (var profile in _vm.Profiles)
        {
            var id = profile.WakeOnLan.RelayId;
            if (string.IsNullOrEmpty(id))
            {
                continue;
            }

            var alive = _uiState.WakeRelays.Any(r => string.Equals(r.Id, id, StringComparison.Ordinal));
            if (!alive)
            {
                profile.WakeOnLan.RelayId = string.Empty;
                changed = true;
            }
        }

        if (changed)
        {
            _vm.Save();
        }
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

    // ================= 窗口位置 / 尺寸记忆 =================
    // 记在 ui.json 里，关掉再开回到原来的位置和大小。
    // 只记「还原态」矩形：最大化时 Left/Top/Width/Height 是被撑满后的值，
    // 存 RestoreBounds 才是用户心里那个「原来的窗口」。

    private DispatcherTimer? _geometrySaveTimer;
    private DispatcherTimer? _disconnectExitTimer;

    /// <summary>断开多久之后强制退出最大化/全屏。给重连留一点缓冲，免得刚断就跳回去。</summary>
    private static readonly TimeSpan DisconnectExitDelay = TimeSpan.FromSeconds(15);

    /// <summary>本窗口是否真的连上过。没连过就不该有「断开 15 秒」这套逻辑。</summary>
    private bool _sawConnectedSession;

    /// <summary>正在进行自动重连的会话（key = 配置），用来防止重复起循环。</summary>
    private readonly Dictionary<ConnectionProfile, CancellationTokenSource> _autoReconnects = new();

    /// <summary>自动重连总时长上限。</summary>
    private static readonly TimeSpan AutoReconnectBudget = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 还上次关闭时的窗口矩形。显示器换了、分辨率改了、副屏拔了都可能让旧坐标落在屏幕外，
    /// 所以先夹回当前虚拟屏幕，并保证标题栏留一截能点到——否则窗口看着像没启动。
    /// </summary>
    private void RestoreWindowGeometry()
    {
        if (SuppressConfigSave)
        {
            return;
        }

        if (_uiState.WindowWidth is not > 0 || _uiState.WindowHeight is not > 0)
        {
            return;
        }

        var area = new Rect(
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth,
            SystemParameters.VirtualScreenHeight);

        if (area.Width < 1 || area.Height < 1)
        {
            return;
        }

        var width = Math.Min(Math.Max(_uiState.WindowWidth.Value, MinWidth), area.Width);
        var height = Math.Min(Math.Max(_uiState.WindowHeight.Value, MinHeight), area.Height);
        var left = _uiState.WindowLeft ?? (area.Left + ((area.Width - width) / 2));
        var top = _uiState.WindowTop ?? (area.Top + ((area.Height - height) / 2));

        // 窗口允许伸出屏幕（多屏/半屏幕拖出去很正常），但至少留 160px 宽、80px 高的标题栏在屏幕内
        const double keepWidth = 160;
        const double keepHeight = 80;
        left = Math.Clamp(left, area.Left - width + keepWidth, area.Right - keepWidth);
        top = Math.Clamp(top, area.Top, Math.Max(area.Top, area.Bottom - keepHeight));

        WindowStartupLocation = WindowStartupLocation.Manual;
        Width = width;
        Height = height;
        Left = left;
        Top = top;

        if (_uiState.WindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    /// <summary>停手 0.8 秒后把窗口矩形写进 ui.json，避免拖动/缩放过程中每个像素都落一次盘。</summary>
    private void ScheduleGeometrySave()
    {
        if (SuppressConfigSave || _fullscreen)
        {
            return;
        }

        if (_geometrySaveTimer is null)
        {
            _geometrySaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
            _geometrySaveTimer.Tick += (_, _) =>
            {
                _geometrySaveTimer.Stop();
                CaptureWindowGeometry();
            };
        }

        _geometrySaveTimer.Stop();
        _geometrySaveTimer.Start();
    }

    /// <summary>把当前窗口矩形记到内存状态并落盘。</summary>
    private void CaptureWindowGeometry()
    {
        if (SuppressConfigSave || _fullscreen)
        {
            return;
        }

        var maximized = WindowState == WindowState.Maximized;
        var collapsed = maximized || WindowState == WindowState.Minimized;

        // 最大化/最小化时 Left/Top 是被撑满或 -32000，只有 RestoreBounds 是还原态矩形
        var rect = collapsed ? RestoreBounds : new Rect(Left, Top, Width, Height);

        if (!IsUsableGeometry(rect))
        {
            rect = new Rect(Left, Top, Width, Height);
        }

        if (!IsUsableGeometry(rect))
        {
            return;
        }

        _uiState.WindowLeft = rect.Left;
        _uiState.WindowTop = rect.Top;
        _uiState.WindowWidth = rect.Width;
        _uiState.WindowHeight = rect.Height;
        _uiState.WindowMaximized = maximized;
        _uiState.Save();
    }

    private static bool IsUsableGeometry(Rect rect) =>
        rect.Width > 0 && rect.Height > 0
        && !double.IsNaN(rect.Left) && !double.IsNaN(rect.Top)
        && !double.IsNaN(rect.Width) && !double.IsNaN(rect.Height)
        && !double.IsInfinity(rect.Left) && !double.IsInfinity(rect.Top);

    // ================= 最大化布局 / 全屏 =================
    // 最大化布局：侧栏、状态栏、标签栏统统隐藏，只留窗口标题栏和整块远端画面。
    //             退出靠右上角那颗半透明「还原」胶囊，或 Esc / Ctrl+Alt+Break。
    // 全屏：连标题栏一起藏掉铺满整块屏幕，退出同样靠系统级热键 Ctrl+Alt+Break——
    //       全屏时键盘被远端 RDP 控件接管，WPF 这边收不到 Esc。

    private bool _layoutMaximized;
    private bool _fullscreen;
    private int _hotkeyCount;

    /// <summary>
    /// 一个已连接的会话一颗气泡（key = 配置），竖着排在内容区右缘。
    /// 颜色取自该主机在首页九宫格上的卡片色，双击某颗就切到那台主机的画面。
    /// </summary>
    private readonly Dictionary<ConnectionProfile, FullscreenBubble> _bubbles = new();

    /// <summary>当前显示的那台主机的气泡；没有（首页/配置页）就是 null。</summary>
    private FullscreenBubble? ActiveBubble =>
        _activeKey is ConnectionProfile active && _bubbles.TryGetValue(active, out var bubble)
            ? bubble
            : null;

    /// <summary>气泡圆点的延迟指示灯：每 10 秒静默探一次，只改圆点颜色、不弹任何提示。</summary>
    private DispatcherTimer? _latencyWatch;
    private WindowStyle _savedWindowStyle;
    private WindowState _savedWindowState;
    private ResizeMode _savedResizeMode;
    private bool _savedTopmost;
    private IntPtr _hwnd;
    private HwndSource? _hwndSource;

    private const int HotkeyFullscreen = 0x9001;
    private const int HotkeyMinimize = 0x9002;
    private const int HotkeyCycleHost = 0x9003;
    private const int WmHotkey = 0x0312;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessageW(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _hwnd = new WindowInteropHelper(this).Handle;
        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        // 注册失败（被别的程序占用）不影响其余功能，只是少一条退路
        ApplyHotkeys();

        // 放在这里还原：已经过了 XAML 的 CenterScreen，又还没画出第一帧，不会看到窗口跳一下
        RestoreWindowGeometry();
    }

    // ================= 全局快捷键 =================
    // 三条：最小化/恢复（默认 Ctrl+Alt+M）、退出全屏（默认 Ctrl+Alt+Break，沿用 mstsc 习惯）、
    // 多主机轮询切换（默认 Ctrl+Alt+Right，全屏下依次切到下一台已连接主机）。
    // 都能在「设置」里改，存进 ui.json；空串表示这条功能不设热键。

    private HotkeyBinding? _minimizeHotkey;
    private HotkeyBinding? _escapeHotkey;
    private HotkeyBinding? _cycleHostHotkey;

    /// <summary>轮询切换热键这一轮是否注册成功（被别的程序占用时为 false）。</summary>
    private bool _cycleHotkeyRegistered;

    /// <summary>从最小化还原时回到哪个窗口状态。全屏其实也是 Maximized，所以要记下来。</summary>
    private WindowState _stateBeforeMinimize = WindowState.Normal;

    /// <summary>
    /// 按 ui.json 里的设置（重新）注册三条热键。返回给用户看的提示，
    /// null 表示都注册上了。改完设置立刻调用，不用重启。
    /// </summary>
    internal string? ApplyHotkeys()
    {
        _escapeHotkey = ResolveHotkey(_uiState.EscapeHotkey, UiState.DefaultEscapeHotkey);
        _minimizeHotkey = ResolveHotkey(_uiState.MinimizeHotkey, UiState.DefaultMinimizeHotkey);
        _cycleHostHotkey = ResolveHotkey(_uiState.CycleHostHotkey, UiState.DefaultCycleHostHotkey);

        var conflicts = new List<string>();

        if (TryRegisterHotkey(HotkeyFullscreen, _escapeHotkey))
        {
            // 注册成功，什么都不用做
        }
        else if (_escapeHotkey is not null)
        {
            conflicts.Add($"「{_escapeHotkey}」退出全屏");
        }

        if (TryRegisterHotkey(HotkeyMinimize, _minimizeHotkey))
        {
            // 同上
        }
        else if (_minimizeHotkey is not null)
        {
            conflicts.Add($"「{_minimizeHotkey}」最小化");
        }

        if (TryRegisterHotkey(HotkeyCycleHost, _cycleHostHotkey))
        {
            _cycleHotkeyRegistered = true;
        }
        else
        {
            _cycleHotkeyRegistered = false;

            if (_cycleHostHotkey is not null)
            {
                conflicts.Add($"「{_cycleHostHotkey}」多主机轮询切换");
            }
        }

        if (conflicts.Count == 0)
        {
            return null;
        }

        var message = $"热键被占用，未能注册：{string.Join('、', conflicts)}，请换一个组合";
        _vm.Log(TunnelLogLevel.Warning, message);
        return message;
    }

    /// <summary>
    /// 文本 → 热键。null 视为没配过，用默认值；空串视为用户明确关掉了这条热键。
    /// </summary>
    private static HotkeyBinding? ResolveHotkey(string? text, string fallback)
    {
        if (text is null)
        {
            return HotkeyBinding.Parse(fallback);
        }

        if (text.Trim().Length == 0)
        {
            return null;
        }

        return HotkeyBinding.Parse(text) ?? HotkeyBinding.Parse(fallback);
    }

    private bool TryRegisterHotkey(int id, HotkeyBinding? binding)
    {
        if (_hwnd == IntPtr.Zero)
        {
            return false;
        }

        // 先注销再注册：改键时同一个 id 直接覆盖，免得残留旧组合
        UnregisterHotKey(_hwnd, id);

        if (binding is null || !binding.IsUsable)
        {
            return false;
        }

        return RegisterHotKey(_hwnd, id, binding.ModifierBits, binding.VirtualKey);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            switch (wParam.ToInt32())
            {
                case HotkeyFullscreen:
                    _hotkeyCount++;

                    // 逐级退出：先退全屏（回到最大化布局），再退最大化布局。
                    if (_fullscreen)
                    {
                        ExitFullscreen();
                        handled = true;
                    }
                    else if (_layoutMaximized)
                    {
                        SetLayoutMaximized(false);
                        handled = true;
                    }

                    break;

                case HotkeyMinimize:
                    ToggleMinimizeViaHotkey();
                    handled = true;
                    break;

                case HotkeyCycleHost:
                    CycleHostViaHotkey();
                    handled = true;
                    break;
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// 多主机轮询切换：按侧栏顺序找下一台已经连上的主机切过去，到末尾再回到第一台。
    /// 只认「已连接」的会话 —— 还在拨号 / 已断开的跳过，否则按一下会切到黑屏。
    /// </summary>
    private void CycleHostViaHotkey()
    {
        // 侧栏顺序就是 _vm.Profiles 的顺序，用户拖动排序后轮询顺序也跟着变
        var connected = _vm.Profiles
            .Where(p => _sessionViews.TryGetValue(p, out var view)
                        && view.Session is { State: RemoteSessionState.Connected })
            .ToList();

        if (connected.Count == 0)
        {
            FlashStatus("没有已连接的主机，无法轮询切换", false, null);
            return;
        }

        if (connected.Count == 1)
        {
            FlashStatus($"只有「{connected[0].DisplayTitle}」一台已连接，无需切换", true, null);
            return;
        }

        var current = _activeKey as ConnectionProfile;
        var index = current is null ? -1 : connected.IndexOf(current);
        var next = connected[(index + 1) % connected.Count];

        OnBubbleSwitch(next);
        FlashStatus($"已切换到「{next.DisplayTitle}」", true, null);
    }

    /// <summary>
    /// 热键是最小化 / 恢复的开关：已经最小化了就还原，否则最小化。
    /// 只做「最小化」的话，全屏状态下把窗口收起来之后就只能去摸鼠标了。
    /// </summary>
    private void ToggleMinimizeViaHotkey()
    {
        if (WindowState == WindowState.Minimized)
        {
            RestoreFromMinimize();
            return;
        }

        MinimizeMainWindow();
    }

    private void RestoreFromMinimize()
    {
        WindowState = _stateBeforeMinimize == WindowState.Minimized
            ? WindowState.Normal
            : _stateBeforeMinimize;

        // 从任务栏/热键还原时窗口不一定拿到前台，显式提一下
        Activate();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        // 焦点在 WPF 这边时（还没连上/焦点在配置页），Esc 也能逐级退出
        if (e.Key == Key.Escape)
        {
            if (_fullscreen)
            {
                ExitFullscreen();
                e.Handled = true;
                return;
            }

            if (_layoutMaximized)
            {
                SetLayoutMaximized(false);
                e.Handled = true;
                return;
            }
        }

        base.OnPreviewKeyDown(e);
    }

    /// <summary>当前是否有任何一个会话真的连着。没有的话最大化/全屏毫无意义。</summary>
    private bool HasConnectedSession =>
        _sessionViews.Values.Any(v => v.Session is { State: RemoteSessionState.Connected });

    /// <summary>
    /// 网络抖动 / 远端主动踢人时控件会自己掉成 Disconnected。
    /// 这种「非用户发起」的断开自动重连，总预算 15 秒；到点还没连上就保持断开，
    /// 交给 <see cref="TrackSessionAvailability"/> 把最大化/全屏收回去。
    /// </summary>
    private void WatchForAutoReconnect(ConnectionProfile profile, SessionTabView view)
    {
        if (view.Session is not { } session)
        {
            return;
        }

        if (session.State == RemoteSessionState.Connected)
        {
            CancelAutoReconnect(profile);
            return;
        }

        if (session.State != RemoteSessionState.Disconnected || _autoReconnects.ContainsKey(profile))
        {
            return;
        }

        if (!AutoReconnectEnabled)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _autoReconnects[profile] = cts;
        _ = AutoReconnectLoopAsync(profile, cts);
    }

    private async Task AutoReconnectLoopAsync(ConnectionProfile profile, CancellationTokenSource cts)
    {
        var token = cts.Token;
        var deadline = DateTime.UtcNow + AutoReconnectBudget;
        var attempt = 0;

        _vm.Log(TunnelLogLevel.Info,
            $"「{profile.DisplayTitle}」连接中断，开始自动重连（最多 {AutoReconnectBudget.TotalSeconds:F0} 秒）…");

        try
        {
            // 先给远端一点时间，别一掉线就猛敲
            await Task.Delay(800, token);

            while (!token.IsCancellationRequested && DateTime.UtcNow < deadline)
            {
                if (!_sessionViews.TryGetValue(profile, out var view) || view.Session is null)
                {
                    return;
                }

                if (view.Session.State == RemoteSessionState.Connected)
                {
                    return;
                }

                attempt++;
                _vm.Log(TunnelLogLevel.Info, $"自动重连第 {attempt} 次…");

                var retriedInPlace = false;
                try
                {
                    // 优先原地重试：复用同一个控件 + 同一条隧道，不新建标签页、不切前台。
                    // 多开时掉线的那台就在自己的标签页里安静重连，用户正在看的那台不受影响。
                    if (_sessionViews.TryGetValue(profile, out var live) && live.Session is { } liveSession)
                    {
                        retriedInPlace = liveSession.RetryConnect();
                    }
                }
                catch (Exception ex)
                {
                    _vm.Log(TunnelLogLevel.Warning, $"自动重连出错：{ex.Message}");
                }

                if (!retriedInPlace)
                {
                    // 控件或隧道已经失效，只能重建会话。重建必须先切到该标签页让控件拿到真实窗口，
                    // 所以只在「用户正看着这条会话」时才做；后台会话保持断开，等用户自己点重连。
                    if (Equals(_activeKey, profile))
                    {
                        try
                        {
                            await ReconnectAsync(profile);
                        }
                        catch (Exception ex)
                        {
                            _vm.Log(TunnelLogLevel.Warning, $"自动重连出错：{ex.Message}");
                        }
                    }
                    else
                    {
                        _vm.Log(TunnelLogLevel.Warning,
                            $"「{profile.DisplayTitle}」无法原地重试（控件或隧道已失效），"
                            + "保持断开；切到该标签页后点「重新连接」即可。");
                        return;
                    }
                }

                // 给这次重连留出落地时间，连上就收工
                for (var i = 0; i < 8 && DateTime.UtcNow < deadline; i++)
                {
                    await Task.Delay(400, token);

                    if (_sessionViews.TryGetValue(profile, out var v)
                        && v.Session is { State: RemoteSessionState.Connected })
                    {
                        _vm.Log(TunnelLogLevel.Info, "自动重连成功。");
                        return;
                    }
                }
            }

            if (!token.IsCancellationRequested)
            {
                _vm.Log(TunnelLogLevel.Warning,
                    $"{AutoReconnectBudget.TotalSeconds:F0} 秒内未能重连，「{profile.DisplayTitle}」保持断开。");
            }
        }
        catch (OperationCanceledException)
        {
            // 用户自己断开/重连了，安静退出
        }
        finally
        {
            if (_autoReconnects.TryGetValue(profile, out var current) && current == cts)
            {
                _autoReconnects.Remove(profile);
            }

            cts.Dispose();
        }
    }

    private void CancelAutoReconnect(ConnectionProfile profile)
    {
        if (_autoReconnects.Remove(profile, out var cts))
        {
            cts.Cancel();
        }
    }

    /// <summary>
    /// 会话断开的时长决定要不要退回普通布局：
    /// 断开超过 15 秒还停留在最大化/全屏，画面就是一块静止的残影，直接退回普通布局。
    /// 期间重连上就取消计时。
    /// </summary>
    private void TrackSessionAvailability()
    {
        MaximizeLayoutButton.IsEnabled = HasConnectedSession;
        FullscreenButton.IsEnabled = HasConnectedSession;

        // 会话连上/断开会影响气泡上「全屏」按钮能不能点
        UpdateFloatingBubble();

        if (!_layoutMaximized && !_fullscreen)
        {
            StopDisconnectExitTimer();
            return;
        }

        if (HasConnectedSession)
        {
            _sawConnectedSession = true;
            StopDisconnectExitTimer();
            return;
        }

        // 从头到尾没连上过：不是「断开」，不该被计时器赶出去
        if (!_sawConnectedSession)
        {
            StopDisconnectExitTimer();
            return;
        }

        if (_disconnectExitTimer is null)
        {
            _disconnectExitTimer = new DispatcherTimer { Interval = DisconnectExitDelay };
            _disconnectExitTimer.Tick += (_, _) =>
            {
                StopDisconnectExitTimer();

                if (HasConnectedSession)
                {
                    return;
                }

                // 逐级退出：全屏先回最大化，再回普通布局，和热键的行为保持一致
                if (_fullscreen)
                {
                    ExitFullscreen();
                }

                if (_layoutMaximized)
                {
                    SetLayoutMaximized(false);
                }

                // 远端自己掉线且自动重连没救回来：同样回主页，
                // 别把用户留在一块静止的断开画面上。
                if (_activeKey is ConnectionProfile active
                    && (!_sessionViews.TryGetValue(active, out var view)
                        || view.Session is not { State: RemoteSessionState.Connected }))
                {
                    Activate(HomeTabKey);
                }
            };
        }

        if (!_disconnectExitTimer.IsEnabled)
        {
            _disconnectExitTimer.Start();
        }
    }

    private void StopDisconnectExitTimer() => _disconnectExitTimer?.Stop();

    private void OnToggleMaximizeLayoutClick(object sender, RoutedEventArgs e)
    {
        if (!HasConnectedSession && !_layoutMaximized && !_fullscreen)
        {
            _vm.Log(TunnelLogLevel.Info, "还没有连上的会话，最大化/全屏用不上。");
            return;
        }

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
        TrackSessionAvailability();
    }

    private void ToggleFullscreen()
    {
        // 没有连上的会话时不进全屏：进去只会看到一块空白/残影，还没有退出的入口
        if (!HasConnectedSession && !_fullscreen)
        {
            _vm.Log(TunnelLogLevel.Info, "还没有连上的会话，全屏用不上。");
            return;
        }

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
        TrackSessionAvailability();
        SyncKeyboardWindow();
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
        TrackSessionAvailability();
        SyncKeyboardWindow();
    }

    /// <summary>
    /// 全屏进出后让悬浮键盘重新贴边。窗口状态的改动要等这一轮布局落定，
    /// 所以推到下一帧再量客户区矩形。
    /// </summary>
    private void SyncKeyboardWindow()
    {
        if (_keyboardWindow is not { } window)
        {
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(window.SyncBounds));
    }

    /// <summary>按当前模式显示/隐藏侧栏、状态栏、标签栏。</summary>
    private void ApplyChrome()
    {
        var hideSidebar = _layoutMaximized || _fullscreen;
        var hideStatusBar = _layoutMaximized || _fullscreen;
        var hideTabBar = _layoutMaximized || _fullscreen;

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

        // 标签栏全藏了，退出只能靠悬浮气泡（或 Esc / Ctrl+Alt+Break）
        UpdateFloatingBubble();

        MaximizeLayoutButton.Content = _layoutMaximized ? "还原" : "最大化";
        FullscreenButton.Content = _fullscreen ? "退出全屏" : "全屏";
    }

    // ================= 常态 / 最大化 / 全屏共用的悬浮气泡 =================
    // 每个会话一颗，竖着贴在内容区右缘，形态一致：被边缘裁掉一半的半圆。
    // 颜色 = 这台主机在首页九宫格卡片上的颜色，这样右侧一串和首页贴片对得上。
    // 单击当前这颗开/关设置面板（改分辨率、颜色深度、全屏/恢复/最小化），
    // 双击任意一颗直接切到那台主机的画面。
    // 只有「当前标签就是一个会话」时才露出来：首页、配置页没有远端画面，
    // 气泡上的分辨率、颜色深度没有作用对象。

    private void UpdateFloatingBubble()
    {
        var modeActive = _layoutMaximized || _fullscreen;

        var wanted = modeActive
                     || (_activeKey is ConnectionProfile && WindowState != WindowState.Minimized);

        // 新开的会话配一颗新气泡；关掉的会话，它的气泡也得跟着消失
        EnsureBubbles();
        PruneBubbles();

        if (!wanted)
        {
            HideBubble(save: true);
            LogBubbleDiagnostics();
            return;
        }

        foreach (var (profile, bubble) in _bubbles)
        {
            var isActive = Equals(_activeKey, profile);
            var connected = _sessionViews.TryGetValue(profile, out var view)
                            && view.Session is { State: RemoteSessionState.Connected };

            bubble.SetDiameter(_uiState.BubbleDiameter);
            bubble.SetBorderColor(_uiState.BubbleBorderColorHex);
            bubble.SetOpacity(_uiState.BubbleOpacity);
            bubble.SetHost(profile.DisplayTitle, profile.CardColorHex);
            bubble.SetActive(isActive);
            bubble.SetTopmost(modeActive);
            bubble.SetMode(_fullscreen, _layoutMaximized, canFullscreen: isActive && connected);
            bubble.SyncOptions(profile.Options.DynamicResolution,
                profile.Options.DesktopWidth, profile.Options.DesktopHeight,
                profile.Options.ColorDepth, profile.Options.ScalePercent,
                RemoteScaleSupportedOf(profile));

            // 掉线的那颗先把圆点转灰，别一直挂着上一个绿色
            if (!connected)
            {
                bubble.ApplyLatency(null);
            }

            bubble.ShowBubble();
        }

        LayoutBubbles();

        // 圆点颜色要反映实时延迟：有连上的会话就开始 10 秒一次的静默探测
        if (HasConnectedSession)
        {
            StartLatencyWatch();
        }
        else
        {
            StopLatencyWatch();
        }

        // 模式刚切换完，内容区尺寸还没最终落定，等一帧再校一次位置
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            RepositionBubble();
            LogBubbleDiagnostics();
        }));
    }

    /// <summary>每个已开的会话配一颗气泡；建过就复用，状态（颜色/是否当前）由调用方刷。</summary>
    private void EnsureBubbles()
    {
        foreach (var profile in _sessionViews.Keys)
        {
            if (_bubbles.ContainsKey(profile))
            {
                continue;
            }

            _bubbles[profile] = CreateBubble(profile);
        }
    }

    private FullscreenBubble CreateBubble(ConnectionProfile profile)
    {
        var bubble = new FullscreenBubble { Owner = this };

        // 每颗气泡探自己的主机，圆点颜色才代表自己那条链路
        bubble.LatencyProbe = () => ProbeLatencyAsync(profile);

        bubble.ActionRequested += (_, action) => ExecuteBubbleAction(profile, action);
        bubble.PositionChanged += (_, _) => OnBubbleMoved(profile);
        bubble.RestoreRequested += (_, _) => RestoreToNormal();
        bubble.FullscreenRequested += (_, _) => EnterFullscreen();
        bubble.MinimizeRequested += (_, _) => MinimizeMainWindow();
        bubble.ResolutionChosen += async (_, size) => await ApplyResolutionAsync(size);
        bubble.ColorDepthChosen += async (_, depth) => await ApplyColorDepthAsync(depth);
        bubble.ScaleChosen += async (_, percent) => await ApplyScaleAsync(percent);
        bubble.SessionActionChosen += (_, action) => HandleBubbleSessionAction(profile, action);
        bubble.KeyboardToggleRequested += (_, visible) => ToggleScreenKeyboard(visible);
        bubble.OpacityChosen += (_, value) =>
        {
            _uiState.BubbleOpacity = value;

            // 一条配置调所有气泡，免得一串里深浅不一
            foreach (var other in _bubbles.Values)
            {
                other.SetOpacity(value);
            }

            // 全局设置页的滑杆与气泡菜单共用同一份值，双向同步
            _settingsView?.SyncOpacity(value);

            if (!SuppressConfigSave)
            {
                _uiState.Save();
            }
        };

        bubble.SetDiameter(_uiState.BubbleDiameter);
        bubble.SetBorderColor(_uiState.BubbleBorderColorHex);
        bubble.SetOpacity(_uiState.BubbleOpacity);
        bubble.SetHost(profile.DisplayTitle, profile.CardColorHex);
        bubble.SetGestureHint(_minimizeHotkey?.ToString());
        ApplyGestureSettingsTo(bubble);

        return bubble;
    }

    /// <summary>把 ui.json 里的手势 / 悬停配置灌进一颗气泡。</summary>
    private void ApplyGestureSettingsTo(FullscreenBubble bubble)
    {
        bubble.ClickAction = _uiState.BubbleClickAction;
        bubble.DoubleClickAction = _uiState.BubbleDoubleClickAction;
        bubble.RightClickAction = _uiState.BubbleRightClickAction;
        bubble.HoverDelayMs = _uiState.BubbleHoverDelayMs;
    }

    /// <summary>配置改了：所有气泡一起生效，不用重开标签页。</summary>
    private void ApplyGestureSettingsToAll()
    {
        foreach (var bubble in _bubbles.Values)
        {
            ApplyGestureSettingsTo(bubble);
        }
    }

    /// <summary>气泡手势的统一分派点：与主机相关的动作（切换 / 菜单 / 全屏）要带上这颗气泡的 profile。</summary>
    private void ExecuteBubbleAction(ConnectionProfile profile, BubbleAction action)
    {
        switch (action)
        {
            case BubbleAction.Minimize:
                MinimizeMainWindow();
                break;
            case BubbleAction.Restore:
                RestoreToNormal();
                break;
            case BubbleAction.ToggleMinimize:
                ToggleMinimizeViaHotkey();
                break;
            case BubbleAction.Switch:
                OnBubbleSwitch(profile);
                break;
            case BubbleAction.Menu:
                OnBubbleMenu(profile);
                break;
            case BubbleAction.Fullscreen:
                // 不是当前显示的那台先切过去，否则全屏会落在别的会话上
                if (!Equals(_activeKey, profile) && _sessionViews.ContainsKey(profile))
                {
                    Activate(profile);
                }

                EnterFullscreen();
                break;
            case BubbleAction.Keyboard:
                ToggleScreenKeyboard(!_screenKeyboardVisible);
                break;
        }
    }

    private bool _screenKeyboardVisible;

    /// <summary>悬浮屏幕键盘的宿主窗口，首次展开时创建。</summary>
    private KeyboardWindow? _keyboardWindow;

    /// <summary>
    /// 气泡里的「打开/关闭虚拟键盘」：展开悬浮在画面上的屏幕键盘（移植自 Android 版）。
    ///
    /// 不再拉起系统 osk.exe：那是独立窗口，点它会把焦点从内嵌控件抢走，
    /// 按键也不会进到远端会话里；自带键盘直接把扫描码注入会话，与焦点无关。
    /// </summary>
    private void OnToggleKeyboardClick(object sender, RoutedEventArgs e)
        => ToggleScreenKeyboard(!_screenKeyboardVisible);

    private void ToggleScreenKeyboard(bool visible)
    {
        if (visible && !EnsureSessionForKeyboard())
        {
            HideScreenKeyboard();
            FlashStatus("没有打开的会话，屏幕键盘无处可用", false, null);
            return;
        }

        if (!visible)
        {
            HideScreenKeyboard();
            FlashStatus("屏幕键盘已收起", true, null);
            return;
        }

        _screenKeyboardVisible = true;
        KeyboardButton.Content = "收起键盘";

        foreach (var bubble in _bubbles.Values)
        {
            bubble.SetKeyboardVisible(true);
        }

        EnsureKeyboardWindow().ShowKeyboard();
        FlashStatus("屏幕键盘已展开（顶部把手可移动，左右边缘可调宽，中间细条可调高）", true, null);
    }

    /// <summary>收起键盘，不弹状态提示（切页 / 关会话时用）。</summary>
    private void HideScreenKeyboard()
    {
        _screenKeyboardVisible = false;

        if (KeyboardButton is not null)
        {
            KeyboardButton.Content = "键盘";
        }

        _keyboardWindow?.HideKeyboard();

        foreach (var bubble in _bubbles.Values)
        {
            bubble.SetKeyboardVisible(false);
        }
    }

    /// <summary>键盘只服务「当前正在显示的那个会话」，没有就把第一个会话切过来。</summary>
    private bool EnsureSessionForKeyboard()
    {
        if (TryGetActiveSession(out _))
        {
            return true;
        }

        if (_sessionViews.Keys.FirstOrDefault() is { } profile)
        {
            Activate(profile);
            return TryGetActiveSession(out _);
        }

        return false;
    }

    private bool TryGetActiveSession(out EmbeddedSession session)
    {
        session = null!;

        if (_activeKey is not ConnectionProfile profile
            || !_sessionViews.TryGetValue(profile, out var view)
            || view.Session is not { } current)
        {
            return false;
        }

        session = current;
        return true;
    }

    /// <summary>懒创建悬浮键盘窗口并接线：按键注入当前会话，高度变化写进 ui.json。</summary>
    private KeyboardWindow EnsureKeyboardWindow()
    {
        if (_keyboardWindow is { } existing)
        {
            return existing;
        }

        var window = new KeyboardWindow();
        window.AttachTo(this);
        window.HeightValue = _uiState.KeyboardHeight;
        window.WidthValue = _uiState.KeyboardWidth;
        window.LeftValue = _uiState.KeyboardLeft;
        window.TopValue = _uiState.KeyboardTop;

        window.Tapped = (scan, extended) => SendKeyboardKey(scan, extended, null);
        window.Held = (scan, extended, down) => SendKeyboardKey(scan, extended, down);
        window.HeightChanged += (_, _) =>
        {
            _uiState.KeyboardHeight = window.HeightValue;
            _uiState.Save();
        };

        // 拖过宽度或位置：记下来，下次启动还在原地
        window.LayoutChanged += (_, _) =>
        {
            _uiState.KeyboardWidth = window.WidthValue;
            _uiState.KeyboardLeft = window.LeftValue;
            _uiState.KeyboardTop = window.TopValue;
            _uiState.Save();
        };

        _keyboardWindow = window;
        return window;
    }

    /// <summary>
    /// 把屏幕键盘的扫描码注入当前会话。<paramref name="down"/> 为 null 表示点按（按下+抬起一次发完）。
    /// 注入后把焦点还给内嵌控件，否则本机实体键盘会失效。
    /// </summary>
    private void SendKeyboardKey(int scan, bool extended, bool? down)
    {
        if (!TryGetActiveSession(out var session))
        {
            FlashStatus("当前没有可接收按键的会话", false, null);
            return;
        }

        if (down is { } isDown)
        {
            RdpScancodeSender.SendHold(session.Host.Ocx, session.Host, scan, extended, isDown);
        }
        else
        {
            RdpScancodeSender.SendTap(session.Host.Ocx, session.Host, scan, extended);
        }

        session.Host.Focus();
    }

    /// <summary>气泡「会话」二级菜单：重新连接 / 断开 / 复制隧道地址。</summary>
    private void HandleBubbleSessionAction(ConnectionProfile profile, BubbleSessionAction action)
    {
        switch (action)
        {
            case BubbleSessionAction.Reconnect:
                _ = ReconnectAsync(profile);
                break;
            case BubbleSessionAction.Disconnect:
                _ = CloseSessionAsync(profile);
                break;
            case BubbleSessionAction.CopyEndpoint:
                var endpoint = _sessionViews.TryGetValue(profile, out var view)
                    ? view.Session?.LocalEndpoint ?? view.EndpointText
                    : profile.TargetEndpoint;
                try
                {
                    Clipboard.SetText(endpoint);
                    FlashStatus($"已复制地址：{endpoint}", true, null);
                }
                catch (Exception ex)
                {
                    FlashStatus($"复制失败：{ex.Message}", false, null);
                }

                break;
        }
    }

    /// <summary>
    /// 远程缩放（对齐 Android 版）：把档位写进建链期参数 desktopScaleFactor，由服务端
    /// 按该 DPI 渲染会话（等价 mstsc「更改文本、应用等项目的大小」）。这是协商项，
    /// 连接建立后改不了，因此选中档位后落盘并自动重连。
    ///
    /// 注意：不再用「缩小请求分辨率再让控件拉伸」那条路——实测本机控件不会把
    /// 缩小后的画面放大，只会原尺寸摆在中间（画面反而更小）。
    /// </summary>
    private async Task ApplyScaleAsync(int percent)
    {
        if (_activeKey is not ConnectionProfile profile || ActiveBubble is not { } bubble)
        {
            return;
        }

        var options = profile.Options;
        if (options.ScalePercent == percent)
        {
            bubble.SetScalePercent(percent);
            return;
        }

        options.ScalePercent = percent;

        _vm.Save();
        bubble.SetScalePercent(percent);
        SyncBubbleOptions();

        var session = _sessionViews.TryGetValue(profile, out var view) ? view.Session : null;
        if (session is not { State: RemoteSessionState.Connected })
        {
            FlashStatus($"远程缩放 {percent}% 已记录，下次连接生效", true, null);
            return;
        }

        FlashStatus($"远程缩放 {percent}%：正在重新连接…", true, null);
        await ReconnectAsync(profile);
        SyncBubbleOptions();

        // 重连后才知道这台机器的控件到底吃不吃这个参数，按结果如实反馈。
        var supported = RemoteScaleSupportedOf(profile);
        FlashStatus(
            supported == false
                ? $"缩放 {percent}% 未生效：本机远程桌面控件不支持远端显示缩放"
                : $"远程缩放 {percent}% 已生效",
            supported != false,
            supported == false
                ? "远端内容要变大，请在远端系统里调「设置 → 系统 → 显示 → 缩放」。"
                : null);
    }

    /// <summary>会话已经关掉的气泡：收起来并从字典里摘掉。</summary>
    private void PruneBubbles()
    {
        foreach (var profile in _bubbles.Keys.ToList())
        {
            if (_sessionViews.ContainsKey(profile))
            {
                continue;
            }

            _bubbles[profile].HideBubble();
            _bubbles.Remove(profile);
        }
    }

    /// <summary>右侧那串气泡，顺序跟侧栏 / 首页一致。</summary>
    private List<FullscreenBubble> OrderedBubbles() =>
        OrderedBubblesWithProfiles().Select(p => p.Bubble).ToList();

    /// <summary>同上，但把主机配置一起带上：布局与记忆位置都要按主机 Id 存取。</summary>
    private List<(ConnectionProfile Profile, FullscreenBubble Bubble)> OrderedBubblesWithProfiles()
    {
        var ordered = new List<(ConnectionProfile, FullscreenBubble)>();
        var seen = new HashSet<FullscreenBubble>();

        foreach (var profile in _vm.Profiles)
        {
            if (_bubbles.TryGetValue(profile, out var bubble) && seen.Add(bubble))
            {
                ordered.Add((profile, bubble));
            }
        }

        // 理论上不会有落在 Profiles 之外的，兜一下免得气泡看不见
        foreach (var (profile, bubble) in _bubbles)
        {
            if (seen.Add(bubble))
            {
                ordered.Add((profile, bubble));
            }
        }

        return ordered;
    }

    /// <summary>
    /// 每颗气泡各自贴在自己的记忆位置上：高度、贴边都按主机 Id 独立读写（ui.json），
    /// 拖动其中一颗不会影响别的。没拖过的用全局默认位置兜底。
    /// </summary>
    private void LayoutBubbles()
    {
        var rect = ContentBounds();
        var scale = ContentDpiScale();

        foreach (var (profile, bubble) in OrderedBubblesWithProfiles())
        {
            var onLeft = _uiState.BubbleSides.TryGetValue(profile.Id, out var left)
                ? left
                : _uiState.BubbleOnLeft;
            var ratio = _uiState.BubbleTopRatios.TryGetValue(profile.Id, out var r)
                ? r
                : _uiState.BubbleTopRatio;

            bubble.Place(rect, scale, !onLeft, ratio);
        }
    }

    /// <summary>收起所有气泡（最小化 / 切到首页时用），位置已经记在 ui.json 里了。</summary>
    private void HideAllBubbles()
    {
        foreach (var bubble in _bubbles.Values)
        {
            bubble.HideBubble();
        }
    }

    private void CloseAllBubblePanels()
    {
        foreach (var bubble in _bubbles.Values)
        {
            bubble.ClosePanel();
        }
    }

    /// <summary>
    /// 右键气泡：弹出这颗气泡的功能面板。按的不是当前显示的那台时先切过去，
    /// 否则面板里的分辨率/色深会落到别人身上。
    /// </summary>
    private void OnBubbleMenu(ConnectionProfile profile)
    {
        if (!Equals(_activeKey, profile) && _sessionViews.ContainsKey(profile))
        {
            Activate(profile);
            _bubbles[profile].ShowBubble();
        }

        if (_bubbles.TryGetValue(profile, out var bubble))
        {
            bubble.TogglePanel();
        }
    }

    /// <summary>双击气泡：切到这台主机的画面，并把别处的面板都收起来。</summary>
    private void OnBubbleSwitch(ConnectionProfile profile)
    {
        if (_sessionViews.ContainsKey(profile))
        {
            Activate(profile);
            _bubbles[profile].ShowBubble();
        }

        CloseAllBubblePanels();
        UpdateFloatingBubble();
    }

    /// <summary>某颗气泡被拖动了：只记这一颗自己的位置与贴边，别的气泡不动。</summary>
    private void OnBubbleMoved(ConnectionProfile profile)
    {
        if (!_bubbles.TryGetValue(profile, out var moved))
        {
            return;
        }

        _uiState.BubbleTopRatios[profile.Id] = Math.Clamp(moved.TopRatio, 0.02, 0.98);
        _uiState.BubbleSides[profile.Id] = !moved.OnRight;

        if (!SuppressConfigSave)
        {
            _uiState.Save();
        }

        LayoutBubbles();
    }

    /// <summary>收起气泡，顺手把位置记进 ui.json。</summary>
    private void HideBubble(bool save)
    {
        StopLatencyWatch();
        CloseAllBubblePanels();
        HideAllBubbles();

        if (save && !SuppressConfigSave)
        {
            _uiState.Save();
        }
    }

    private void RepositionBubble() => LayoutBubbles();

    // ================= 气泡诊断 =================
    // 「另一台电脑上气泡不见了」这类问题必须远程取证，靠日志区分三种成因：
    // 活动标签=非会话 → 决策没放行（wanted=false），属预期；
    // visible=True 但用户看不见 → 分层窗口被环境压住（远控软件置顶悬浮条、
    // 桌面合成被禁用的 RDP/Server 会话）或被别的窗口遮挡；
    // at 坐标跑出内容区 → DPI / 多屏换算问题。
    // 节流：同一行内容 5 秒内不重复，避免布局抖动刷屏。

    private string? _lastBubbleDiag;
    private DateTime _lastBubbleDiagAt;

    private void LogBubbleDiagnostics()
    {
        if (SuppressConfigSave)
        {
            return;
        }

        try
        {
            var mode = _fullscreen ? "全屏" : _layoutMaximized ? "最大化" : "常态";
            var bubbles = OrderedBubbles().Count == 0
                ? "(无气泡)"
                : string.Join(" / ", OrderedBubbles().Select(b => $"{b.HostTitle}[{b.StateForDiagnostics}]"));
            var rect = ContentBounds();
            var line = $"气泡诊断 mode={mode} 活动标签={(_activeKey is ConnectionProfile ? "会话" : "非会话")} "
                       + $"颗数={_bubbles.Count} 内容区px=({rect.Left:0},{rect.Top:0})-({rect.Right:0},{rect.Bottom:0}) | {bubbles}";

            if (line == _lastBubbleDiag && DateTime.UtcNow - _lastBubbleDiagAt < TimeSpan.FromSeconds(5))
            {
                return;
            }

            _lastBubbleDiag = line;
            _lastBubbleDiagAt = DateTime.UtcNow;
            _vm.Log(TunnelLogLevel.Info, line);
        }
        catch (Exception)
        {
            // 诊断日志自身绝不能影响气泡
        }
    }

    /// <summary>
    /// 内容区在屏幕坐标系里的矩形（**物理像素**）。气泡贴着它的右缘。
    /// 这里不做 DIP 换算：跨屏不同缩放时，Window.Left/Top 的 DIP 换算依赖窗口当前所在显示器，
    /// 算出来的值再喂回去会差一个系数（笔记本 125% + 外接 100% 时气泡直接被推到屏幕外）。
    /// 气泡统一按物理像素落位（SetWindowPos），所以这里也返回物理像素。
    /// </summary>
    /// <summary>还没布局完时的兜底：整块虚拟桌面（物理像素）。气泡至少落在某一台显示器上，别跑到屏幕外。</summary>
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    /// <summary>按物理像素取整个虚拟桌面矩形；拿不到返回 null。</summary>
    private static Rect? VirtualDesktopPx()
    {
        const int SmXVirtualScreen = 76, SmYVirtualScreen = 77;
        const int SmCxVirtualScreen = 78, SmCyVirtualScreen = 79;

        var width = GetSystemMetrics(SmCxVirtualScreen);
        var height = GetSystemMetrics(SmCyVirtualScreen);
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        return new Rect(
            GetSystemMetrics(SmXVirtualScreen),
            GetSystemMetrics(SmYVirtualScreen),
            width,
            height);
    }

    private Rect ContentBounds()
    {
        if (ContentHost.ActualWidth <= 0 || ContentHost.ActualHeight <= 0)
        {
            // 还没布局完：退回整块虚拟桌面，避免把气泡算到 (0,0) 那种离谱位置
            return VirtualDesktopPx() ?? new Rect(0, 0, 800, 600);
        }

        var p0 = ContentHost.PointToScreen(new Point(0, 0));
        var p1 = ContentHost.PointToScreen(
            new Point(ContentHost.ActualWidth, ContentHost.ActualHeight));

        // PointToScreen 在 PerMonitorV2 下返回设备（物理）像素，直接用
        return new Rect(
            p0.X,
            p0.Y,
            Math.Max(1, p1.X - p0.X),
            Math.Max(1, p1.Y - p0.Y));
    }

    /// <summary>内容区所在显示器的缩放系数（气泡尺寸是 DIP，折成像素时用）。</summary>
    private double ContentDpiScale()
    {
        var scale = VisualTreeHelper.GetDpi(ContentHost).DpiScaleX;
        return scale > 0 ? scale : 1.0;
    }

    /// <summary>
    /// 气泡上的「恢复」：不管是全屏还是最大化，一步回到初始的常态显示
    /// （侧栏、状态栏、标签栏都回来，窗口也不再铺满整块屏幕）。
    /// </summary>
    private void RestoreToNormal()
    {
        if (_fullscreen)
        {
            ExitFullscreen();
        }

        if (_layoutMaximized)
        {
            SetLayoutMaximized(false);
        }

        // 状态栏/标签栏刚回来，内容区尺寸变了，气泡重新贴一次
        UpdateFloatingBubble();
    }

    /// <summary>气泡面板里的「最小化」：主窗口收进任务栏，会话与隧道都保持不动。</summary>
    private void MinimizeMainWindow()
    {
        // 全屏时 WindowState 是 Maximized，还原时要回到它，否则一按热键就从满屏缩成小窗
        if (WindowState != WindowState.Minimized)
        {
            _stateBeforeMinimize = WindowState;
        }

        StopLatencyWatch();
        HideAllBubbles();
        WindowState = WindowState.Minimized;
    }

    /// <summary>沿这台主机自己的路径测一次建链耗时（走同一个代理，不含 RDP 协商）。</summary>
    private async Task<int?> ProbeLatencyAsync(ConnectionProfile profile)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var probe = await ConnectivityTester.TestAsync(
            profile.EffectiveProxy, profile.Host, profile.Port, cts.Token);

        if (!probe.Success)
        {
            return null;
        }

        // 用「一次完整建链」的那一段，而不是总耗时：总耗时里还有阶段一那次单探代理端口的连接，
        // 同一段网络被算了两遍，数字会虚高（远程代理上能差出好几百毫秒）。
        return probe.ConnectMilliseconds
               ?? (int)Math.Round(probe.Elapsed.TotalMilliseconds);
    }

    // ================= 气泡圆点的延迟指示灯 =================
    // 圆点颜色 = 建链耗时分级（<1000ms 浅绿 / 1000~2000ms 橙 / 2000ms+ 红）。
    // 采样节奏：每 10 秒测一次，攒 3 次取平均，也就是每 30 秒才核对一次颜色——
    // 单次抖动不会让圆点乱闪，出现的颜色代表最近半分钟的真实水平。
    // 每颗气泡各测各的主机，样本也按主机分开攒。

    private const int LatencyWatchSeconds = 10;
    private const int LatencySamplesPerColor = 3;

    /// <summary>按主机分开的采样队列：一串气泡各自有自己的三条样本。</summary>
    private readonly Dictionary<object, Queue<int?>> _latencySamples = new();

    private void StartLatencyWatch()
    {
        if (_latencyWatch is null)
        {
            _latencyWatch = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(LatencyWatchSeconds)
            };

            _latencyWatch.Tick += async (_, _) => await RefreshLatencyAsync();
        }

        if (!_latencyWatch.IsEnabled)
        {
            _latencySamples.Clear();
            _latencyWatch.Start();

            // 刚连上 / 刚切标签时先开个头，不用空等一个周期；
            // 已经在跑就不要重复探（UpdateFloatingBubble 会被布局变化频繁调到）
            _ = RefreshLatencyAsync();
        }
    }

    private void StopLatencyWatch()
    {
        if (_latencyWatch is { IsEnabled: true })
        {
            _latencyWatch.Stop();
        }

        _latencySamples.Clear();
    }

    /// <summary>把每颗可见气泡都采一次样；攒够 3 次才取平均刷圆点颜色（30 秒一次）。</summary>
    private async Task RefreshLatencyAsync()
    {
        var probes = new List<Task>();

        foreach (var (profile, bubble) in _bubbles)
        {
            if (bubble.IsVisible)
            {
                probes.Add(RefreshBubbleLatencyAsync(profile, bubble));
            }
        }

        if (probes.Count > 0)
        {
            await Task.WhenAll(probes);
        }
    }

    private async Task RefreshBubbleLatencyAsync(ConnectionProfile profile, FullscreenBubble bubble)
    {
        if (!(_sessionViews.TryGetValue(profile, out var view)
              && view.Session is { State: RemoteSessionState.Connected }))
        {
            // 还在连接中 / 已掉线：不给颜色，保持中性灰
            _latencySamples.Remove(profile);
            bubble.ApplyLatency(null);
            return;
        }

        var ms = await ProbeLatencyAsync(profile);

        if (!TryAverageLatency(profile, ms, out var average))
        {
            return;
        }

        bubble.ApplyLatency(average);
    }

    /// <summary>
    /// 收一个样本；攒够 3 个才算得出平均值（返回 true）。三次都失败才按「未知」处理，
    /// 部分失败就按成功那几次的平均——偶发一次探测超时不该把圆点变灰。
    /// </summary>
    private bool TryAverageLatency(object key, int? sample, out int? average)
    {
        if (!_latencySamples.TryGetValue(key, out var samples))
        {
            samples = new Queue<int?>();
            _latencySamples[key] = samples;
        }

        samples.Enqueue(sample);

        if (samples.Count < LatencySamplesPerColor)
        {
            average = null;
            return false;
        }

        var valid = samples.Where(v => v.HasValue).Select(v => v!.Value).ToList();
        _latencySamples.Remove(key);

        average = valid.Count > 0 ? (int)Math.Round(valid.Average()) : null;
        return true;
    }

    private void SyncBubbleOptions()
    {
        if (_activeKey is not ConnectionProfile profile)
        {
            ActiveBubble?.SyncOptions(true, 0, 0, 0, 100);
            return;
        }

        ActiveBubble?.SyncOptions(profile.Options.DynamicResolution,
            profile.Options.DesktopWidth, profile.Options.DesktopHeight,
            profile.Options.ColorDepth, profile.Options.ScalePercent,
            RemoteScaleSupportedOf(profile));
    }

    /// <summary>
    /// 该主机的会话是否支持远端显示缩放（desktopScaleFactor）。
    /// null = 还没连过、不知道；false = 本机控件不支持，菜单里要说明。
    /// </summary>
    private bool? RemoteScaleSupportedOf(ConnectionProfile profile) =>
        _sessionViews.TryGetValue(profile, out var view) && view.Session is { } session
            ? session.RemoteScaleSupported
            : null;

    /// <summary>气泡里选了分辨率：0×0 表示回到跟随窗口。</summary>
    private async Task ApplyResolutionAsync(Size size)
    {
        if (_activeKey is not ConnectionProfile profile || ActiveBubble is not { } bubble)
        {
            return;
        }

        var options = profile.Options;
        // 手动选分辨率时把缩放档位复位：两者都会改变画面尺寸，一起生效容易互相抵消。
        options.ScalePercent = 100;
        var session = _sessionViews.TryGetValue(profile, out var view) ? view.Session : null;

        if (size.Width <= 0 || size.Height <= 0)
        {
            options.DynamicResolution = true;
            session?.FollowHostSize();
            bubble.Note("已切回自适应（跟随窗口尺寸）");
        }
        else
        {
            var w = (int)size.Width;
            var h = (int)size.Height;

            options.DynamicResolution = false;
            options.DesktopWidth = w;
            options.DesktopHeight = h;

            var applied = session?.ForceDisplaySize(w, h) ?? false;
            bubble.Note(applied
                ? $"已改为 {w}×{h}"
                : $"{w}×{h} 已记录，下次连接生效");
        }

        _vm.Save();
        SyncBubbleOptions();
        await Task.CompletedTask;
    }

    /// <summary>气泡里选了颜色深度：色深不能在会话中改，只能重连一次。</summary>
    private async Task ApplyColorDepthAsync(int depth)
    {
        if (_activeKey is not ConnectionProfile profile || ActiveBubble is not { } bubble)
        {
            return;
        }

        if (profile.Options.ColorDepth == depth)
        {
            return;
        }

        var running = _sessionViews.TryGetValue(profile, out var view)
                      && view.Session?.State == RemoteSessionState.Connected;

        if (running)
        {
            var answer = MessageBox.Show(this,
                $"把颜色深度改成 {depth} 位需要重新连接「{profile.DisplayTitle}」，当前会话会中断。\n\n继续吗？",
                "修改颜色深度", MessageBoxButton.OKCancel, MessageBoxImage.Question);

            if (answer != MessageBoxResult.OK)
            {
                return;
            }
        }

        profile.Options.ColorDepth = depth;
        _vm.Save();
        SyncBubbleOptions();

        if (running)
        {
            bubble.Note($"正在按 {depth} 位重连…");
            await ReconnectAsync(profile);
            bubble.Note($"已按 {depth} 位重新连接");
        }
        else
        {
            bubble.Note($"已记录 {depth} 位，下次连接生效");
        }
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

    /// <summary>自检用：连接失败覆盖层是否给出了「用系统远程桌面打开」降级入口。</summary>
    internal bool FailureFallbackVisibleForTest =>
        _sessionViews.Values.Any(v => v.FailureFallbackVisible);

    /// <summary>自检用：连接失败覆盖层上显示的提示文字。</summary>
    internal string FailureTextForTest =>
        _sessionViews.Values.FirstOrDefault(v => v.FailureFallbackVisible)?.FailureText ?? string.Empty;

    internal string ModeSnapshot(string tag) =>
        $"{tag}: sidebar={SidebarPanel.Visibility} status={StatusBarHost.Visibility}"
        + $" tab={TabBarHost.Visibility} bubble={BubbleVisible} panel={BubblePanelOpen}"
        + $" sideW={SidebarColumn.ActualWidth:F0}"
        + $" contentW={ContentColumn.ActualWidth:F0} style={WindowStyle} state={WindowState}"
        + $" hotkeys={_hotkeyCount}";

    internal bool SidebarVisible => SidebarPanel.Visibility == Visibility.Visible;

    internal bool StatusBarVisible => StatusBarHost.Visibility == Visibility.Visible;

    internal bool TabBarVisible => TabBarHost.Visibility == Visibility.Visible;

    internal bool BubbleVisible => _bubbles.Values.Any(b => b.IsVisible);

    internal bool BubblePanelOpen => _bubbles.Values.Any(b => b.PanelOpen);

    internal double ContentWidth => ContentColumn.ActualWidth;

    // ================= 自检：真实鼠标拖动分隔条 =================
    // GridSplitter 没有可编程的拖动 API，只能靠 Win32 打真实鼠标事件来验证链路。

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder name, int max);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    /// <summary>
    /// 自检用：把活动会话里那几个原生窗口的真实屏幕矩形打出来。
    /// 用来确认「RDP 画面溢出到侧栏/状态栏下面」到底是哪个 HWND 尺寸不对、父窗口挂到了谁身上。
    /// </summary>
    internal string DumpNativeRects()
    {
        var sb = new System.Text.StringBuilder();

        string Describe(string tag, IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                return $"{tag}=0x0";
            }

            var name = new System.Text.StringBuilder(64);
            GetClassName(hwnd, name, name.Capacity);
            var hasRect = GetWindowRect(hwnd, out var r);
            var parent = GetParent(hwnd);

            return hasRect
                ? $"{tag}=({r.Left},{r.Top})-({r.Right},{r.Bottom}) {r.Right - r.Left}x{r.Bottom - r.Top}"
                  + $" class={name} parent=0x{parent.ToInt64():X}"
                : $"{tag}=rect-failed class={name} parent=0x{parent.ToInt64():X}";
        }

        GetWindowRect(_hwnd, out var wr);
        sb.AppendLine($"APP=({wr.Left},{wr.Top})-({wr.Right},{wr.Bottom}) "
                      + $"{wr.Right - wr.Left}x{wr.Bottom - wr.Top}");

        var contentOrigin = ContentHost.PointToScreen(new Point(0, 0));
        sb.AppendLine($"CONTENT_HOST_ELEMENT={contentOrigin.X:F0},{contentOrigin.Y:F0} "
                      + $"{ContentHost.ActualWidth:F0}x{ContentHost.ActualHeight:F0}");

        sb.AppendLine($"STATUSBAR_VIS={StatusBarHost.Visibility} h={StatusBarHost.ActualHeight:F0}");

        if (_activeKey is ConnectionProfile profile && _sessionViews.TryGetValue(profile, out var view))
        {
            var viewOrigin = view.PointToScreen(new Point(0, 0));
            sb.AppendLine($"VIEW_ELEMENT={viewOrigin.X:F0},{viewOrigin.Y:F0} "
                          + $"{view.ActualWidth:F0}x{view.ActualHeight:F0}");

            var (panel, ax) = view.NativeHandles;
            sb.AppendLine(Describe("PANEL_HWND", panel));
            sb.AppendLine(Describe("AX_HWND", ax));
            sb.AppendLine($"HOST_STATE={view.HostState}");
        }
        else
        {
            sb.AppendLine("NO_ACTIVE_SESSION");
        }

        return sb.ToString();
    }

    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;

    [DllImport("user32.dll")]
    private static extern int GetDoubleClickTime();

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

    /// <summary>
    /// 自检用：真在气泡上按一下右键，返回功能面板是否被弹出。
    /// 气泡走的是独立顶层窗口，这条链路同时验证「气泡能收到鼠标，不被 RDP 控件吃掉」。
    /// </summary>
    internal async Task<bool> RightClickBubbleForTestAsync()
    {
        if (ActiveBubble is not { IsVisible: true } bubble)
        {
            return false;
        }

        var screen = bubble.PointToScreen(new Point(bubble.Width / 2, bubble.Height / 2));

        GetCursorPos(out var origin);
        SetCursorPos((int)Math.Round(screen.X), (int)Math.Round(screen.Y));
        await Task.Delay(180);

        mouse_event(MouseRightDown, 0, 0, 0, UIntPtr.Zero);
        await Task.Delay(60);
        mouse_event(MouseRightUp, 0, 0, 0, UIntPtr.Zero);
        await Task.Delay(500);

        SetCursorPos(origin.X, origin.Y);

        return bubble.PanelOpen;
    }

    /// <summary>自检用：真短按一下气泡，等过双击判定时间，看主窗口是否被最小化。</summary>
    internal async Task<bool> ClickBubbleForTestAsync()
    {
        if (ActiveBubble is not { IsVisible: true } bubble)
        {
            return false;
        }

        var local = new Point(bubble.Width / 2, bubble.Height / 2);
        var screen = bubble.PointToScreen(local);

        GetCursorPos(out var origin);
        SetCursorPos((int)Math.Round(screen.X), (int)Math.Round(screen.Y));
        await Task.Delay(180);

        mouse_event(MouseLeftDown, 0, 0, 0, UIntPtr.Zero);
        await Task.Delay(60);
        mouse_event(MouseLeftUp, 0, 0, 0, UIntPtr.Zero);

        // 单击要等一个双击判定时间才动手
        await Task.Delay(Math.Max(700, GetDoubleClickTime() + 300));
        SetCursorPos(origin.X, origin.Y);

        return WindowState == WindowState.Minimized;
    }

    /// <summary>自检用：真双击一颗气泡（模拟用户快速点两下），返回是否切到了那台主机。</summary>
    internal async Task<bool> DoubleClickBubbleForTestAsync()
    {
        if (ActiveBubble is not { IsVisible: true } bubble)
        {
            return false;
        }

        var screen = bubble.PointToScreen(new Point(bubble.Width / 2, bubble.Height / 2));

        GetCursorPos(out var origin);
        SetCursorPos((int)Math.Round(screen.X), (int)Math.Round(screen.Y));
        await Task.Delay(180);

        mouse_event(MouseLeftDown, 0, 0, 0, UIntPtr.Zero);
        await Task.Delay(40);
        mouse_event(MouseLeftUp, 0, 0, 0, UIntPtr.Zero);
        await Task.Delay(80);
        mouse_event(MouseLeftDown, 0, 0, 0, UIntPtr.Zero);
        await Task.Delay(40);
        mouse_event(MouseLeftUp, 0, 0, 0, UIntPtr.Zero);
        await Task.Delay(600);

        SetCursorPos(origin.X, origin.Y);

        return WindowState != WindowState.Minimized;
    }

    /// <summary>自检用：不依赖鼠标，直接触发面板里的「恢复」（退出最大化/全屏）。</summary>
    internal void InvokeBubbleExitForTest() => ActiveBubble?.InvokeRestore();

    /// <summary>自检用：依次灌入几档延迟，回报圆点变成什么颜色（验证分级阈值）。</summary>
    internal string LatencyDotColorsForTest()
    {
        if (ActiveBubble is not { } bubble)
        {
            return "DOT_COLORS=no-bubble";
        }

        var parts = new List<string>();

        foreach (var ms in new int?[] { 100, 999, 1000, 2000, 2001, 3500, null })
        {
            bubble.ApplyLatency(ms);
            parts.Add($"{(ms?.ToString() ?? "null")}={bubble.DotColorHex}");
        }

        return "DOT_COLORS=" + string.Join("|", parts);
    }

    /// <summary>自检用：灌几组合成样本，回报「攒 3 取平均」的结果（验证 30 秒一次的取数口径）。</summary>
    internal string LatencyAverageForTest()
    {
        var report = new List<string>();

        void Run(string label, params int?[] samples)
        {
            _latencySamples.Clear();
            int? average = null;

            foreach (var sample in samples)
            {
                if (TryAverageLatency("self-test", sample, out var value))
                {
                    average = value;
                }
            }

            report.Add($"{label}={average?.ToString() ?? "null"}");
        }

        Run("100,100,100", 100, 100, 100);
        Run("100,150,200", 100, 150, 200);
        Run("400,500,300", 400, 500, 300);
        Run("120,null,180", 120, null, 180);
        Run("null,null,null", null, null, null);

        _latencySamples.Clear();
        return "LATENCY_AVG=" + string.Join("|", report);
    }

    /// <summary>自检用：连采 3 次（等于跑满 30 秒的节奏）后回报圆点颜色。</summary>
    internal async Task<string> RefreshLatencyDotForTestAsync()
    {
        _latencySamples.Clear();

        for (var i = 0; i < LatencySamplesPerColor; i++)
        {
            await RefreshLatencyAsync();
        }

        return $"DOT_LIVE={ActiveBubble?.DotColorHex ?? "none"}";
    }

    /// <summary>自检用：直接触发面板里的「全屏」。</summary>
    internal void InvokeBubbleFullscreenForTest() => ActiveBubble?.InvokeFullscreen();

    /// <summary>自检用：面板三个按钮当前是否可点（全屏 / 恢复 / 最小化）。</summary>
    internal (bool Fullscreen, bool Restore, bool Minimize) BubbleActionsForTest => ActiveBubble is null
        ? (false, false, false)
        : ActiveBubble.ActionStates;

    internal void ToggleBubblePanelForTest() => ActiveBubble?.TogglePanelForTest();

    internal void InvokeBubbleMinimizeForTest() => MinimizeMainWindow();

    /// <summary>自检用：参数是「透明程度」百分比（0 不透明 / 90 最透明），与面板档位同义。</summary>
    internal void SetBubbleOpacityForTest(int percent)
    {
        var transparency = UiState.ClampTransparency(percent / 100.0);
        foreach (var bubble in _bubbles.Values)
        {
            bubble.SetOpacity(transparency);
        }
    }

    internal WindowState StateForTest
    {
        get => WindowState;
        set => WindowState = value;
    }

    // ================= 全局快捷键的自检钩子 =================

    /// <summary>自检用：三条热键当前绑定的组合。</summary>
    internal string HotkeyStateForTest =>
        $"min={(_minimizeHotkey?.ToString() ?? "none")};esc={(_escapeHotkey?.ToString() ?? "none")}"
        + $";cycle={(_cycleHostHotkey?.ToString() ?? "none")}";

    /// <summary>
    /// 自检用：发一条 WM_HOTKEY 给窗口自己，走的是和真按键完全一样的分发路径
    /// （RegisterHotKey 注册的组合没法用 SendInput 模拟，系统会挡掉）。
    /// </summary>
    internal bool SimulateHotkeyForTest(int which)
    {
        var id = which switch
        {
            HotkeyMinimize => HotkeyMinimize,
            HotkeyCycleHost => HotkeyCycleHost,
            _ => HotkeyFullscreen
        };
        return _hwnd != IntPtr.Zero
               && PostMessageW(_hwnd, WmHotkey, new IntPtr(id), IntPtr.Zero);
    }

    internal int MinimizeHotkeyIdForTest => HotkeyMinimize;

    internal int CycleHotkeyIdForTest => HotkeyCycleHost;

    internal bool CycleHotkeyRegisteredForTest => _cycleHotkeyRegistered;

    /// <summary>自检用：直接改三条热键并立即生效（等价于在设置窗口里改完保存）。cycle 传 null 表示不动它。</summary>
    internal string? SetHotkeysForTest(string minimize, string escape, string? cycle = null)
    {
        _uiState.MinimizeHotkey = minimize;
        _uiState.EscapeHotkey = escape;

        if (cycle is not null)
        {
            _uiState.CycleHostHotkey = cycle;
        }

        // 自检要看得到落盘，所以这里不看 SuppressConfigSave
        _uiState.Save();
        return ApplyHotkeys();
    }

    /// <summary>自检用：把「全局设置」标签页非模态地打开，好用屏幕拷贝拍一张。</summary>
    internal void OpenSettingsForTest()
    {
        EnsureSettingsTab();
        Activate(SettingsTabKey);
    }

    internal void CloseSettingsForTest() => CloseSettingsTab();

    /// <summary>自检用：把全局设置页滚到底，便于拍到快捷键区。</summary>
    internal void ScrollSettingsToEndForTest() => _settingsView?.ScrollToEndForTest();

    /// <summary>自检用：用真实鼠标把气泡往下拖一段，返回拖动前后的 Top。</summary>
    internal async Task<(double Before, double After, double During, bool PanelDuring)> DragBubbleForTestAsync(int deltaY)
    {
        if (ActiveBubble is not { IsVisible: true } bubble)
        {
            return (0, 0, 0, false);
        }

        var before = bubble.Top;
        var screen = bubble.PointToScreen(
            new Point(Math.Max(1, bubble.Width / 2), Math.Max(1, bubble.Height / 2)));

        var x0 = (int)Math.Round(screen.X);
        var y0 = (int)Math.Round(screen.Y);

        GetCursorPos(out var origin);
        SetCursorPos(x0, y0);
        await Task.Delay(150);

        mouse_event(MouseLeftDown, 0, 0, 0, UIntPtr.Zero);
        await Task.Delay(120);

        const int steps = 10;
        for (var i = 1; i <= steps; i++)
        {
            SetCursorPos(x0, y0 + deltaY * i / steps);
            await Task.Delay(30);
        }

        // 抬手前先记录：区分「拖动输入根本没进气泡」和「松手后被重排逻辑弹回」
        var duringTop = bubble.Top;
        var panelDuring = bubble.PanelOpen;

        mouse_event(MouseLeftUp, 0, 0, 0, UIntPtr.Zero);
        await Task.Delay(300);
        SetCursorPos(origin.X, origin.Y);

        return (before, bubble.Top, duringTop, panelDuring);
    }

    /// <summary>自检用：气泡面板里选一个分辨率（0×0 = 自适应）。</summary>
    internal Task ChooseBubbleResolutionForTestAsync(int width, int height) =>
        ActiveBubble is null
            ? Task.CompletedTask
            : ApplyResolutionAsync(new Size(width, height));

    /// <summary>自检用：选一个远程缩放档位，走真实的「落盘 → 重连」路径。</summary>
    internal Task SetBubbleScaleForTestAsync(int percent) =>
        ActiveBubble is null
            ? Task.CompletedTask
            : ApplyScaleAsync(percent);

    /// <summary>自检用：读出当前活动会话「请求的 / 控件回读的」分辨率与缩放属性。</summary>
    internal string ScaleProbeForTest() =>
        _activeKey is ConnectionProfile profile
            && _sessionViews.TryGetValue(profile, out var view)
            && view.Session is { } session
                ? session.ScaleProbe()
                : "no-session";

    // ================= 标签页骨架 =================

    private sealed record TabHeader(Border Container, TextBlock Label, Ellipse Dot, Button Close);

    private void BuildHomeTab()
    {
        _home = new HomeView();
        _home.ConnectRequested += async (_, profile) => await ConnectFromHomeAsync(profile, maximize: false);
        _home.ConnectMaximizedRequested += async (_, profile) => await ConnectFromHomeAsync(profile, maximize: true);
        _home.TestRequested += (_, profile) =>
        {
            _vm.SelectedProfile = profile;
            OnTestClick(this, new RoutedEventArgs());
        };
        _home.WakeRequested += async (_, profile) =>
        {
            SetBusy(true);
            using var cts = new CancellationTokenSource();
            _wakeCts = cts;
            ShowWakeStop(true);
            try
            {
                await WakeProfileAsync(profile, cts.Token);
            }
            catch (OperationCanceledException)
            {
                _vm.Log(TunnelLogLevel.Warning, $"「{profile.DisplayTitle}」唤醒已停止");
                FlashStatus($"{profile.DisplayTitle} · 已停止唤醒", false, null);
            }
            finally
            {
                _wakeCts = null;
                ShowWakeStop(false);
                SetBusy(false);
            }
        };
        _home.EditRequested += (_, profile) => OpenConfigTab(profile);
        _home.DisconnectRequested += async (_, profile) => await CloseSessionAsync(profile);
        _home.ReconnectRequested += async (_, profile) =>
        {
            _vm.SelectedProfile = profile;

            if (_sessionViews.ContainsKey(profile))
            {
                await ReconnectAsync(profile);
            }
            else
            {
                await StartSessionAsync(profile);
            }
        };
        _home.CreateRequested += (_, _) => OnNewClick(this, new RoutedEventArgs());

        ContentHost.Children.Add(_home);

        var header = CreateTabHeader("主页", closable: false,
            onActivate: () => Activate(HomeTabKey),
            onClose: null);

        _tabHeaders[HomeTabKey] = header;
        TabStrip.Children.Insert(0, header.Container);

        // 启动就停在首页：先看得到「有哪些主机」，而不是一头扎进配置表单
        Activate(HomeTabKey);
    }

    /// <summary>首页卡片的「连接 / 最大化连接」。</summary>
    private async Task ConnectFromHomeAsync(ConnectionProfile profile, bool maximize)
    {
        _vm.SelectedProfile = profile;

        if (_sessionViews.ContainsKey(profile))
        {
            Activate(profile);
        }
        else
        {
            await StartSessionAsync(profile);
        }

        if (maximize && _sessionViews.ContainsKey(profile))
        {
            SetLayoutMaximized(true);
        }
    }

    private void BuildConfigTab()
    {
        _editor = new ProfileEditor();
        _editor.OpenExternalRequested += OnOpenExternalRequested;
        _editor.SaveRequested += (_, _) => CommitProfileEdit();
        _editor.CancelRequested += (_, _) => CancelProfileEdit();
        _editor.Visibility = Visibility.Collapsed;
        ContentHost.Children.Add(_editor);

        // 启动时不建「配置」标签页：它是可关闭的，等用户点「编辑」/「新建」时
        // 再由 OpenConfigTab 调 EnsureConfigTab 挂回来。
    }

    /// <summary>构建全局设置页（以标签页打开，不再弹窗）。</summary>
    private void BuildSettingsTab()
    {
        _settingsView = new GlobalSettingsView(_vm, _uiState);

        // 录制快捷键期间先撤热键，否则被系统占住的组合录不到
        _settingsView.CaptureStarted += (_, _) =>
        {
            if (_hwnd != IntPtr.Zero)
            {
                UnregisterHotKey(_hwnd, HotkeyFullscreen);
                UnregisterHotKey(_hwnd, HotkeyMinimize);
                UnregisterHotKey(_hwnd, HotkeyCycleHost);
            }
        };

        _settingsView.HotkeysChosen += (_, args) =>
        {
            _uiState.MinimizeHotkey = args.Minimize?.ToSettingString() ?? string.Empty;
            _uiState.EscapeHotkey = args.Escape?.ToSettingString() ?? string.Empty;
            _uiState.CycleHostHotkey = args.CycleHost?.ToSettingString() ?? string.Empty;

            if (!SuppressConfigSave)
            {
                _uiState.Save();
            }

            var warning = ApplyHotkeys();
            FlashStatus(
                warning ?? $"快捷键已生效：{NameOf(_minimizeHotkey)} 最小化 / 恢复",
                warning is null,
                warning);

            // 气泡底部那行提示里也带着热键，改完顺手刷一下
            foreach (var bubble in _bubbles.Values)
            {
                bubble.SetGestureHint(_minimizeHotkey?.ToString());
            }
        };

        _settingsView.BubbleSizeChosen += (_, diameter) =>
        {
            if (!SuppressConfigSave)
            {
                _uiState.Save();
            }

            foreach (var bubble in _bubbles.Values)
            {
                bubble.SetDiameter(diameter);
            }

            LayoutBubbles();
            FlashStatus($"气泡大小已改为 {diameter:0}（所有会话生效）", true, null);
        };

        _settingsView.BorderColorChosen += (_, hex) =>
        {
            if (!SuppressConfigSave)
            {
                _uiState.Save();
            }

            foreach (var bubble in _bubbles.Values)
            {
                bubble.SetBorderColor(hex);
            }

            FlashStatus(hex.Length == 0 ? "气泡边框已恢复默认白" : $"气泡边框颜色已改为 {hex}",
                true, null);
        };

        _settingsView.BubbleGesturesChanged += (_, _) =>
        {
            if (!SuppressConfigSave)
            {
                _uiState.Save();
            }

            ApplyGestureSettingsToAll();
            FlashStatus("气泡手势与悬停时长已更新（所有会话生效）", true, null);
        };

        _settingsView.BubbleOpacityChosen += (_, value) =>
        {
            if (!SuppressConfigSave)
            {
                _uiState.Save();
            }

            foreach (var bubble in _bubbles.Values)
            {
                bubble.SetOpacity(value);
            }
        };

        _settingsView.SaveRequested += (_, _) =>
        {
            if (!SuppressConfigSave)
            {
                _uiState.Save();
            }

            CloseSettingsTab();
            FlashStatus("全局设置已保存", true, null);
        };

        // 取消：不落盘直接关页。气泡 / 代理 / 热键本来就「改动即生效」，这里只保证不额外写盘
        _settingsView.CancelRequested += (_, _) =>
        {
            CloseSettingsTab();
            FlashStatus("已关闭全局设置", true, null);
        };

        // 增删了全局代理：重新挂监听、清理主机里指向已删代理的引用、落盘并刷新只读展示
        _settingsView.GlobalProxiesChanged += (_, _) =>
        {
            TrackGlobalProxies();
            ClearDanglingGlobalProxyIds();

            if (!SuppressConfigSave)
            {
                _uiState.Save();
            }

            _editor.RefreshProxySources();
            FlashStatus($"全局代理共 {_uiState.GlobalProxies.Count} 条", true, null);
        };

        // 增删了唤醒中继：重新挂监听、清理主机里指向已删中继的引用、落盘并刷新配置页下拉
        _settingsView.WakeRelaysChanged += (_, _) =>
        {
            TrackWakeRelays();
            ClearDanglingWakeRelayIds();

            if (!SuppressConfigSave)
            {
                _uiState.Save();
            }

            _editor.RefreshWakeRelays();
            FlashStatus($"唤醒中继共 {_uiState.WakeRelays.Count} 条", true, null);
        };

        ContentHost.Children.Add(_settingsView);
        _settingsView.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 保证「全局设置」标签页在：可关闭，被叉掉之后点「设置」再挂回来，
    /// 位置固定在「配置」右边。
    /// </summary>
    private void EnsureSettingsTab()
    {
        if (_tabHeaders.ContainsKey(SettingsTabKey))
        {
            return;
        }

        var header = CreateTabHeader("全局设置", closable: true,
            onActivate: () => Activate(SettingsTabKey),
            onClose: CloseSettingsTab,
            showDot: false,
            closeTip: "关闭全局设置");

        _tabHeaders[SettingsTabKey] = header;

        var index = _tabHeaders.TryGetValue(ConfigTabKey, out var config)
                    && TabStrip.Children.Contains(config.Container)
            ? TabStrip.Children.IndexOf(config.Container) + 1
            : _tabHeaders.TryGetValue(HomeTabKey, out var home)
                ? TabStrip.Children.IndexOf(home.Container) + 1
                : 0;

        TabStrip.Children.Insert(index, header.Container);
    }

    /// <summary>叉掉全局设置页：控件留在内存里，只是从标签栏摘下来。</summary>
    private void CloseSettingsTab()
    {
        if (!_tabHeaders.ContainsKey(SettingsTabKey))
        {
            return;
        }

        if (Equals(_activeKey, SettingsTabKey))
        {
            Activate(HomeTabKey);
        }

        CloseTabHeader(SettingsTabKey);
        _settingsView!.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 保证「配置」标签页在：它是可关闭的，被叉掉之后下次「编辑」/「新建」再挂回来，
    /// 位置固定在「主页」右边第一格。
    /// </summary>
    private void EnsureConfigTab()
    {
        if (_tabHeaders.ContainsKey(ConfigTabKey))
        {
            return;
        }

        var header = CreateTabHeader("配置", closable: true,
            onActivate: () => Activate(ConfigTabKey),
            onClose: CloseConfigTab,
            showDot: false,
            closeTip: "关闭配置页");

        _tabHeaders[ConfigTabKey] = header;

        var index = _tabHeaders.TryGetValue(HomeTabKey, out var home)
                    && TabStrip.Children.Contains(home.Container)
            ? TabStrip.Children.IndexOf(home.Container) + 1
            : 0;

        TabStrip.Children.Insert(index, header.Container);
        UpdateConfigTabTitle();
    }

    /// <summary>叉掉配置页：编辑器控件留在内存里，只是从标签栏摘下来。</summary>
    private void CloseConfigTab()
    {
        if (!_tabHeaders.ContainsKey(ConfigTabKey))
        {
            return;
        }

        if (Equals(_activeKey, ConfigTabKey))
        {
            // 关掉正在看的页：优先切到某个会话，没有会话就回首页
            Activate(_sessionViews.Keys.FirstOrDefault() ?? HomeTabKey);
        }

        CloseTabHeader(ConfigTabKey);
        _editor.Visibility = Visibility.Collapsed;
    }

    /// <summary>打开配置页并选中指定主机（侧栏右键「编辑」、首页「新建」都走这里）。</summary>
    private void OpenConfigTab(ConnectionProfile profile, bool isNew = false)
    {
        if (!ReferenceEquals(_vm.SelectedProfile, profile))
        {
            _vm.SelectedProfile = profile;
        }

        _editSnapshot = profile.Snapshot();
        _editingIsNew = isNew;

        EnsureConfigTab();
        Activate(ConfigTabKey);
    }

    /// <summary>
    /// 配置页「保存」：当前表单本来就写在对象上，这里落盘后收起配置页。
    /// </summary>
    private void CommitProfileEdit()
    {
        if (_vm.SelectedProfile is { } profile)
        {
            _vm.Save();
            _editSnapshot = profile.Snapshot();
            _vm.Log(TunnelLogLevel.Info, $"已保存连接配置「{profile.DisplayTitle}」。");
            FlashStatus($"「{profile.DisplayTitle}」配置已保存", true, null);
        }

        _editingIsNew = false;
        CloseConfigTab();
    }

    /// <summary>
    /// 配置页「取消」：把表单恢复成进入编辑时的样子并落盘；刚新建还没保存过的那台直接移除。
    /// </summary>
    private void CancelProfileEdit()
    {
        var profile = _vm.SelectedProfile;

        if (profile is not null && _editingIsNew)
        {
            var index = _vm.Profiles.IndexOf(profile);
            _vm.Profiles.Remove(profile);

            _vm.SelectedProfile = _vm.Profiles.Count == 0
                ? null
                : _vm.Profiles[Math.Clamp(index - 1, 0, _vm.Profiles.Count - 1)];

            _vm.Save();
            _vm.Log(TunnelLogLevel.Info, "已放弃新建的连接。");
            FlashStatus("已放弃新建的连接", true, null);
        }
        else if (profile is not null && _editSnapshot is { } snapshot)
        {
            profile.RestoreFrom(snapshot);
            _editor.RefreshFromModel();
            _vm.Save();
            _vm.Log(TunnelLogLevel.Info, $"已撤销对「{profile.DisplayTitle}」的改动。");
            FlashStatus("已取消修改", true, null);
        }

        _editSnapshot = null;
        _editingIsNew = false;
        CloseConfigTab();
    }

    /// <summary>标签页标题跟着左栏选中的主机走：配置 · 主机名。</summary>
    private void UpdateConfigTabTitle()
    {
        if (!_tabHeaders.TryGetValue(ConfigTabKey, out var header))
        {
            return;
        }

        var name = _vm.SelectedProfile?.DisplayTitle;
        header.Label.Text = string.IsNullOrWhiteSpace(name) ? "配置" : $"配置 · {name}";
    }

    private TabHeader CreateTabHeader(
        string title,
        bool closable,
        Action onActivate,
        Action? onClose,
        bool showDot = true,
        string? closeTip = null)
    {
        var dot = new Ellipse
        {
            Width = 7,
            Height = 7,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Fill = new SolidColorBrush(Color.FromRgb(0x9C, 0xA3, 0xAF)),
            Visibility = showDot ? Visibility.Visible : Visibility.Collapsed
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
                ToolTip = closeTip ?? "关闭此会话"
            };
            close.Click += (_, _) => onClose();
            panel.Children.Add(close);
        }

        var container = new Border
        {
            Padding = new Thickness(12, 4, 10, 4),
            Margin = new Thickness(0, 2, 2, 0),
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
        // 离开全局设置页时把热键重新挂回去：用户可能录制到一半直接切走，热键还处于撤下状态
        var leavingSettings = Equals(_activeKey, SettingsTabKey) && !Equals(key, SettingsTabKey);
        _activeKey = key;

        if (leavingSettings)
        {
            ApplyHotkeys();
        }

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
        _home.Visibility = key == HomeTabKey ? Visibility.Visible : Visibility.Collapsed;

        // 每次切到配置页都按当前全局代理列表重建「代理来源」下拉：期间可能改过名称 / 增删过代理
        if (key == ConfigTabKey)
        {
            _editor.RefreshProxySources();
        }

        if (_settingsView is not null)
        {
            _settingsView.Visibility = key == SettingsTabKey ? Visibility.Visible : Visibility.Collapsed;
        }

        foreach (var (profile, view) in _sessionViews)
        {
            view.Visibility = Equals(profile, key) ? Visibility.Visible : Visibility.Collapsed;
        }

        // 键盘只服务画面上那个会话：切到主页 / 设置页时它已经没有接收方，收起来
        // （切到另一个会话则保留，接着对新的当前会话发按键）
        if (key is not ConnectionProfile && _screenKeyboardVisible)
        {
            HideScreenKeyboard();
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
                ? session.Profile.TargetEndpoint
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

        // 切到/切走会话标签都要让气泡跟着出现或收起
        UpdateFloatingBubble();

        // 测试连通性等一次性结果压在状态栏那一格上，不被这里的常规文案冲掉
        ApplyStatusFlash();
    }

    // ================= 侧栏拖动排序 =================

    /// <summary>按下左键时的位置与命中的主机，用来判断「是点击还是拖动」。</summary>
    private Point _dragOrigin;
    private ConnectionProfile? _dragSource;

    private void OnSessionListPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragOrigin = e.GetPosition(SessionList);
        _dragSource = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)
            ?.DataContext as ConnectionProfile;
    }

    private void OnSessionListPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragSource is not { } source || e.LeftButton != MouseButtonState.Pressed)
        {
            return;
        }

        // 超过 6px 才算拖动，否则单击选中的手感会被破坏
        var now = e.GetPosition(SessionList);
        if (Math.Abs(now.X - _dragOrigin.X) < 6 && Math.Abs(now.Y - _dragOrigin.Y) < 6)
        {
            return;
        }

        _dragSource = null;
        DragDrop.DoDragDrop(SessionList, source, DragDropEffects.Move);
    }

    private void OnSessionListDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(ConnectionProfile))
            ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnSessionListDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(ConnectionProfile)) is not ConnectionProfile dragged)
        {
            return;
        }

        // 落在某一项上就插到它的位置；落在空白处则不动
        var target = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)
            ?.DataContext as ConnectionProfile;

        MoveProfile(dragged, target);
        e.Handled = true;
    }

    /// <summary>把 <paramref name="dragged"/> 挪到 <paramref name="target"/> 的位置，顺序变化立刻落盘。</summary>
    internal void MoveProfile(ConnectionProfile dragged, ConnectionProfile? target)
    {
        if (target is null || ReferenceEquals(dragged, target))
        {
            return;
        }

        var from = _vm.Profiles.IndexOf(dragged);
        var to = _vm.Profiles.IndexOf(target);
        if (from < 0 || to < 0 || from == to)
        {
            return;
        }

        _vm.Profiles.Move(from, to);
        _vm.SelectedProfile = dragged;
        _vm.Save();
    }

    /// <summary>自检用：按索引挪一项，返回挪完之后的顺序。</summary>
    internal string MoveProfileForTest(int from, int to)
    {
        if (from < 0 || to < 0 || from >= _vm.Profiles.Count || to >= _vm.Profiles.Count)
        {
            return "ORDER=out-of-range";
        }

        MoveProfile(_vm.Profiles[from], _vm.Profiles[to]);
        return "ORDER=" + ProfileOrder;
    }

    /// <summary>侧栏当前的顺序（按显示名）。</summary>
    internal string ProfileOrder => string.Join(",", _vm.Profiles.Select(p => p.DisplayTitle));

    internal int ProfileCount => _vm.Profiles.Count;

    /// <summary>自检用：按标题把顺序还原（拖动排序会落盘，测完得恢复原样）。</summary>
    internal void RestoreProfileOrderForTest(string orderCsv)
    {
        var titles = orderCsv.Split(',', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < titles.Length; i++)
        {
            if (_vm.Profiles.FirstOrDefault(p => p.DisplayTitle == titles[i]) is not { } want)
            {
                continue;
            }

            var at = _vm.Profiles.IndexOf(want);
            if (at != i)
            {
                _vm.Profiles.Move(at, i);
            }
        }

        _vm.Save();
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

    /// <summary>侧栏右键「最大化连接」：连上之后直接进最大化布局，省得再点一次顶栏。</summary>
    private async void OnSessionMenuConnectMaximized(object sender, RoutedEventArgs e)
    {
        if (_contextMenuTarget is not { } profile)
        {
            return;
        }

        await ConnectFromHomeAsync(profile, maximize: true);
    }

    /// <summary>侧栏右键「编辑」：把配置页打开（关掉过就重新挂回来）并选中这台主机。</summary>
    private void OnSessionMenuEdit(object sender, RoutedEventArgs e)
    {
        if (_contextMenuTarget is { } profile)
        {
            OpenConfigTab(profile);
        }
    }

    /// <summary>侧栏右键「测试连通性」：对这个主机做端到端探测（不影响当前选中的主机）。</summary>
    private async void OnSessionMenuTest(object sender, RoutedEventArgs e)
    {
        if ((_contextMenuTarget ?? _vm.SelectedProfile) is { } profile)
        {
            await TestProfileConnectivityAsync(profile);
        }
    }

    private void OnSessionMenuDuplicate(object sender, RoutedEventArgs e)
    {
        if ((_contextMenuTarget ?? _vm.SelectedProfile) is { } profile)
        {
            DuplicateProfile(profile);
        }
    }

    private async void OnSessionMenuDelete(object sender, RoutedEventArgs e)
    {
        if ((_contextMenuTarget ?? _vm.SelectedProfile) is { } profile)
        {
            await DeleteProfileAsync(profile);
        }
    }

    private async void OnSessionMenuDisconnect(object sender, RoutedEventArgs e)    {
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

        var dupItem = menu?.Items.OfType<MenuItem>()
            .FirstOrDefault(m => MenuHeaderText(m) == "复制");
        var delItem = menu?.Items.OfType<MenuItem>()
            .FirstOrDefault(m => MenuHeaderText(m) == "删除主机");

        // 点一次「复制」，确认真的多出一条、名字带「副本」；测完把这条复制品摘掉
        var beforeCount = _vm.Profiles.Count;
        var copyResult = "skipped";
        if (dupItem is not null && _contextMenuTarget is { } source)
        {
            dupItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            var made = _vm.SelectedProfile;
            var added = _vm.Profiles.Count - beforeCount;
            copyResult = $"{added}|{made?.DisplayTitle}|{made?.CardColorHex}|{made?.Host}";

            if (made is not null && !ReferenceEquals(made, source) && _vm.Profiles.Contains(made))
            {
                _vm.Profiles.Remove(made);
                _vm.SelectedProfile = source;
                _vm.Save();
            }
        }

        var report = string.Join('\n',
            "MENU_OPEN=True",
            $"TARGET={_contextMenuTarget?.DisplayTitle ?? "(null)"}",
            $"ITEM_COUNT={menu?.Items.Count ?? 0}",
            $"TARGET_HAS_SESSION={running}",
            $"CONNECT_ENABLED={MenuConnect.IsEnabled}",
            $"DISCONNECT_ENABLED={MenuDisconnect.IsEnabled}",
            $"RECONNECT_ENABLED={MenuReconnect.IsEnabled}",
            $"DUPLICATE_ITEM={dupItem is not null}",
            $"DELETE_ITEM={delItem is not null}",
            $"COPY_RESULT={copyResult}",
            $"COUNT_RESTORED={_vm.Profiles.Count == beforeCount}");

        if (!keepOpen && menu is not null)
        {
            menu.IsOpen = false;
        }

        return report;
    }

    /// <summary>菜单项标题文字：有的项用字符串，有的用 TextBlock（为了单独上色）。</summary>
    private static string? MenuHeaderText(MenuItem item) => item.Header switch
    {
        string text => text,
        TextBlock block => block.Text,
        _ => null
    };

    /// <summary>自检用：关掉当前打开的侧栏右键菜单。</summary>
    internal void CloseSidebarMenuForTest()
    {
        if (SessionList.ContextMenu is { } menu)
        {
            menu.IsOpen = false;
        }
    }

    /// <summary>自检用：把侧栏与首页卡片上的右键菜单都收起来。</summary>
    internal void CloseAllMenusForTest()
    {
        CloseSidebarMenuForTest();
        _home.CloseMenusForTest();
    }

    /// <summary>自检用：弹首页卡片的右键菜单并试一次「卡片颜色」。</summary>
    internal string TestHomeCardMenu() => _home.TestCardColorMenu();

    /// <summary>配置标签页当前是否挂在标签栏上。</summary>
    internal bool ConfigTabOpen => _tabHeaders.ContainsKey(ConfigTabKey);

    /// <summary>配置标签页的标题文本（应形如「配置 · 主机名」）。</summary>
    internal string ConfigTabTitle =>
        _tabHeaders.TryGetValue(ConfigTabKey, out var header) ? header.Label.Text : string.Empty;

    /// <summary>自检用：关掉配置页再打开，确认可关闭且能挂回来。</summary>
    internal string TestConfigTab()
    {
        var before = ConfigTabOpen;
        var titleBefore = ConfigTabTitle;

        CloseConfigTab();
        var afterClose = ConfigTabOpen;

        if (_vm.SelectedProfile is { } profile)
        {
            OpenConfigTab(profile);
        }

        return string.Join('\n',
            "CONFIG_TAB_BEFORE=" + before,
            "CONFIG_TAB_AFTER_CLOSE=" + afterClose,
            "CONFIG_TAB_AFTER_OPEN=" + ConfigTabOpen,
            "CONFIG_TAB_TITLE_BEFORE=" + titleBefore,
            "CONFIG_TAB_TITLE_AFTER=" + ConfigTabTitle);
    }

    /// <summary>
    /// 自检用：打开首台主机的配置页，把「代理来源」下拉里每一行的文字读出来。
    /// 期望看到的是全局代理的自定义名称（如「Debian（SOCKS5 …）」），而不是「全局代理 1」。
    /// </summary>
    internal string TestProxySourceItems()
    {
        if (_vm.Profiles.FirstOrDefault() is not { } profile)
        {
            return "PROXY_SOURCE=none";
        }

        OpenConfigTab(profile);
        UpdateLayout();
        Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);

        var texts = _editor.ProxySourceTexts;
        var lines = new List<string> { $"PROXY_SOURCE_COUNT={texts.Count}" };
        for (var i = 0; i < texts.Count; i++)
        {
            lines.Add($"PROXY_SOURCE[{i}]={texts[i]}");
        }

        // 改名即时刷新：临时给第一条全局代理换个名字，下拉文字应立刻跟着换（随后改回原值）
        if (ProxySettings.GlobalProxies.FirstOrDefault() is { } first)
        {
            var original = first.Name;
            try
            {
                first.Name = "自检临时名称";
                var hit = _editor.ProxySourceTexts.FirstOrDefault(t => t.Contains("自检临时名称"));
                lines.Add(hit is null ? "PROXY_SOURCE_RENAME=fail" : $"PROXY_SOURCE_RENAME=ok|{hit}");
            }
            finally
            {
                first.Name = original;
            }

            var restored = _editor.ProxySourceTexts.ElementAtOrDefault(1);
            lines.Add($"PROXY_SOURCE_RENAME_RESTORED={restored}");
        }

        return string.Join('\n', lines);
    }

    /// <summary>自检用：展开 / 收起配置页的「代理来源」下拉（截图核对名称用）。</summary>
    internal void SetProxySourceDropDownForTest(bool open)
    {
        _editor.SetProxySourceDropDown(open);
        UpdateLayout();
        Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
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

    /// <summary>
    /// 首页右键「唤醒主机」：不探测、不轮询，只按固定节奏发 3 次开机魔包。调用方负责 SetBusy。
    /// </summary>
    private async Task WakeProfileAsync(ConnectionProfile profile, CancellationToken token)
    {
        var wake = profile.WakeOnLan ??= new WakeOnLanSettings();
        if (wake.Validate() is { } error)
        {
            FlashStatus($"{profile.DisplayTitle} · {error}", false, null);
            _vm.Log(TunnelLogLevel.Warning, $"跳过唤醒：{error}");
            return;
        }

        var ok = await SendMagicPacketsAsync(profile, wake, wake.EffectiveRelay!, token);
        token.ThrowIfCancellationRequested();
        FlashStatus($"{profile.DisplayTitle} · {(ok ? "已发出 3 次唤醒请求" : "唤醒请求失败")}", ok, null);
    }

    /// <summary>间隔 2 秒连发 3 次魔包；返回是否至少一次成功。取消时抛 OperationCanceledException。</summary>
    private async Task<bool> SendMagicPacketsAsync(ConnectionProfile profile, WakeOnLanSettings wake,
        WakeRelaySettings relay, CancellationToken token)
    {
        var anyOk = false;
        var count = WakeOnLanSettings.MagicPacketCount;
        for (var i = 1; i <= count; i++)
        {
            token.ThrowIfCancellationRequested();
            FlashStatus($"{profile.DisplayTitle} · 发送开机魔包 {i}/{count}…", true, null);
            try
            {
                _vm.Log(TunnelLogLevel.Info,
                    $"正在唤醒「{profile.DisplayTitle}」（第 {i}/{count} 次，MAC {WakeOnLanSettings.NormalizeMac(wake.MacAddress)}）…");
                var result = await WakeOnLanClient.WakeAsync(profile.EffectiveProxy, relay, wake.MacAddress, token);
                token.ThrowIfCancellationRequested();

                foreach (var step in result.Steps)
                {
                    _vm.Log(result.Success ? TunnelLogLevel.Info : TunnelLogLevel.Warning,
                        $"唤醒 {i}/{count}：{step}");
                }

                anyOk |= result.Success;
                if (!result.Success)
                {
                    _vm.Log(TunnelLogLevel.Error, $"第 {i} 次唤醒请求失败：{result.Message}");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _vm.Log(TunnelLogLevel.Error, $"第 {i} 次唤醒异常：{ex.Message}");
            }

            if (i < count)
            {
                await Task.Delay(TimeSpan.FromSeconds(WakeOnLanSettings.MagicPacketIntervalSeconds), token);
            }
        }

        return anyOk;
    }

    /// <summary>
    /// 连接前的四阶段唤醒编排（用户 2026-11-30 定的节奏）：
    /// ① 目标主机按 5 秒节拍探 3 次（t=5/10/15 秒），任一通就不唤醒；
    /// ② 3 次全不通立即发魔包（点连接 → 发魔包约 15 秒），间隔 2 秒连发 3 次；
    /// ③ 每 5 秒探 PVE 管理端口直到上线或超时；
    /// ④ PVE 上线后再等 10 秒才继续建 RDP 会话。
    /// 每一步都在状态栏显示进度；取消时抛 OperationCanceledException 立即中止。
    /// </summary>
    private async Task WakeBeforeConnectAsync(ConnectionProfile profile, CancellationToken token)
    {
        var wake = profile.WakeOnLan ??= new WakeOnLanSettings();
        if (wake.Validate() is { } error)
        {
            _vm.Log(TunnelLogLevel.Warning, $"跳过唤醒：{error}");
            FlashStatus($"{profile.DisplayTitle} · 唤醒配置不完整：{error}", false, null);
            return;
        }

        var relay = wake.EffectiveRelay!;
        var proxy = profile.EffectiveProxy;

        // ① 按固定节拍探 3 次：第 i 次对准第 i 个 5 秒，全不通时约 15 秒后发魔包。
        //    用节拍而非「探完再等 5 秒」，避免探测自身耗时把总延迟越推越长。
        var probeCount = WakeOnLanSettings.TargetProbeCount;
        var stageClock = Stopwatch.StartNew();
        for (var i = 1; i <= probeCount; i++)
        {
            var dueMs = (long)WakeOnLanSettings.TargetProbeIntervalSeconds * 1000 * i;
            var waitMs = dueMs - stageClock.ElapsedMilliseconds;
            if (waitMs > 0)
            {
                var seconds = (int)Math.Ceiling(waitMs / 1000.0);
                FlashStatus($"{profile.DisplayTitle} · {seconds} 秒后第 {i}/{probeCount} 次探测目标…", true, null);
                await Task.Delay(TimeSpan.FromMilliseconds(waitMs), token);
            }

            token.ThrowIfCancellationRequested();
            FlashStatus($"{profile.DisplayTitle} · 探测目标主机 {i}/{probeCount}…", true, null);
            var probe = await ConnectivityTester.TestAsync(proxy, profile.Host, profile.Port, token);
            token.ThrowIfCancellationRequested();

            foreach (var step in probe.Steps)
            {
                _vm.Log(probe.Success ? TunnelLogLevel.Info : TunnelLogLevel.Warning,
                    $"探测 {i}/{probeCount}：{step}");
            }

            if (probe.Success)
            {
                _vm.Log(TunnelLogLevel.Info, $"目标主机在线（第 {i} 次探测），跳过唤醒");
                FlashStatus($"{profile.DisplayTitle} · 目标在线，正在连接…", true, null);
                return;
            }

            _vm.Log(TunnelLogLevel.Warning,
                $"目标主机第 {i}/{probeCount} 次探测未通（{probe.ElapsedText}）");
        }

        // ② 3 次全不通：立即发魔包，此时距点连接约 15 秒
        var sent = await SendMagicPacketsAsync(profile, wake, relay, token);
        if (!sent)
        {
            FlashStatus($"{profile.DisplayTitle} · 唤醒请求失败，仍尝试连接", false, null);
        }

        // ③ 每 5 秒探 PVE 管理端口，直到上线或超时
        var sw = Stopwatch.StartNew();
        var deadline = DateTime.UtcNow.AddSeconds(wake.WaitSeconds);
        var round = 0;
        var pveOnline = false;
        while (DateTime.UtcNow < deadline)
        {
            token.ThrowIfCancellationRequested();
            round++;
            await Task.Delay(TimeSpan.FromSeconds(WakeOnLanSettings.PveProbeIntervalSeconds), token);

            var pve = await ConnectivityTester.TestAsync(proxy, wake.PveHost, wake.PvePort, token);
            token.ThrowIfCancellationRequested();
            var elapsed = (int)Math.Round(sw.Elapsed.TotalSeconds);
            if (pve.Success)
            {
                pveOnline = true;
                _vm.Log(TunnelLogLevel.Info,
                    $"PVE {wake.PveHost}:{wake.PvePort} 已上线（第 {round} 次探测，等待 {elapsed} 秒）");
                FlashStatus($"{profile.DisplayTitle} · PVE 已上线，{WakeOnLanSettings.AfterPveOnlineDelaySeconds} 秒后连接…",
                    true, null);
                break;
            }

            _vm.Log(TunnelLogLevel.Info,
                $"等待 PVE 上线：第 {round} 次探测未通（{elapsed}/{wake.WaitSeconds} 秒）");
            FlashStatus($"{profile.DisplayTitle} · 等待 PVE 上线…（第 {round} 次，{elapsed}/{wake.WaitSeconds} 秒）",
                true, pve.Message);
        }

        if (!pveOnline)
        {
            _vm.Log(TunnelLogLevel.Warning,
                $"等待 {wake.WaitSeconds} 秒后 PVE 仍未上线，按原行为仍尝试连接");
            FlashStatus($"{profile.DisplayTitle} · PVE 未上线，仍尝试连接", false, null);
            return;
        }

        // ④ PVE 上线后再等 10 秒（每秒刷新倒计时，避免状态栏 8 秒后自动恢复）
        for (var left = WakeOnLanSettings.AfterPveOnlineDelaySeconds; left >= 1; left--)
        {
            token.ThrowIfCancellationRequested();
            FlashStatus($"{profile.DisplayTitle} · PVE 已上线，{left} 秒后连接 Windows…", true, null);
            await Task.Delay(TimeSpan.FromSeconds(1), token);
        }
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

        // 探测 / 开机流程可被状态栏「停止」取消；按钮只在流程进行时露面。
        using var wakeCts = new CancellationTokenSource();
        _wakeCts = wakeCts;
        ShowWakeStop(profile.WakeOnLan.Enabled);
        var wakeToken = wakeCts.Token;

        var view = CreateSessionTab(profile);

        // 先切到该标签页：RDP 控件必须有真实窗口和尺寸才会真正发起连接，
        // 在隐藏状态下调 Connect() 会静默无事发生（tunnelConns 一直是 0）。
        Activate(profile);

        try
        {
            var connector = ProxyConnectorFactory.Create(profile.EffectiveProxy);
            _vm.Log(TunnelLogLevel.Info,
                $"准备连接 {profile.TargetEndpoint}，代理：{connector.DisplayName}");

            // 配了开机唤醒：走四阶段编排（探目标 3 次 → 发 3 次魔包 → 探 PVE → 等 10 秒），
            // 每步都在状态栏报进度。没配：沿用原来的单次探测，只记日志不阻断连接。
            if (profile.WakeOnLan.Enabled)
            {
                await WakeBeforeConnectAsync(profile, wakeToken);
            }
            else
            {
                var probe = await ConnectivityTester.TestAsync(profile.EffectiveProxy, profile.Host, profile.Port);
                foreach (var step in probe.Steps)
                {
                    _vm.Log(probe.Success ? TunnelLogLevel.Info : TunnelLogLevel.Warning, $"探测：{step}");
                }

                if (!probe.Success)
                {
                    _vm.Log(TunnelLogLevel.Warning, $"通道探测未通过（{probe.ElapsedText}），仍将尝试连接");
                }
            }

            if (!EnsureCredential(profile))
            {
                CloseSession(profile);
                return;
            }

            var session = EmbeddedSession.Create(profile, (level, message) => _vm.Log(level, message),
                proxyOverride: profile.EffectiveProxy);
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
        catch (OperationCanceledException) when (wakeCts.IsCancellationRequested)
        {
            _vm.Log(TunnelLogLevel.Warning, $"「{profile.DisplayTitle}」探测 / 开机已停止，取消本次连接");
            FlashStatus($"{profile.DisplayTitle} · 已停止，未建立连接", false, null);
            CloseSession(profile);
        }
        catch (Exception ex)
        {
            // 控件不可用 / COM 激活失败时，给出可操作的中文提示 + 一键降级到系统 mstsc；
            // 完整诊断（含每个 CLSID 的 HRESULT、DLL 位数）写进日志并挂在提示文字的 ToolTip 上。
            var report = ex is RdpControlUnavailableException unavailable
                ? unavailable.Report
                : ex.ToString();

            _vm.Log(TunnelLogLevel.Error, $"连接失败：{ex.Message}");
            if (ex is RdpControlUnavailableException)
            {
                _vm.Log(TunnelLogLevel.Error, report);
            }

            var friendly = ex switch
            {
                RdpControlUnavailableException =>
                    "本机无法加载内嵌的远程桌面控件：已尝试所有已注册版本，均未成功。\n"
                    + "可点「用系统远程桌面打开」改用系统自带 mstsc 连接同一台主机。",
                COMException =>
                    "本机内嵌远程桌面控件激活失败（COM 类工厂不可用）。\n"
                    + "可点「用系统远程桌面打开」改用系统自带 mstsc 连接同一台主机。",
                _ => ex.Message
            };

            view.ShowFailure(friendly, report);
            profile.IsRunning = false;
            Activate(profile);
        }
        finally
        {
            _wakeCts = null;
            ShowWakeStop(false);
            SetBusy(false);
            UpdateShellState();
        }
    }

    private SessionTabView CreateSessionTab(ConnectionProfile profile)
    {
        var view = new SessionTabView();
        view.CloseRequested += async (_, _) => await CloseSessionAsync(profile);
        view.ReconnectRequested += async (_, _) => await ReconnectAsync(profile);
        view.OpenExternalRequested += async (_, _) => await OpenExternalAsync(profile);

        _sessionViews[profile] = view;
        ContentHost.Children.Add(view);
        view.Visibility = Visibility.Collapsed;

        // 会话页不再自己画状态条，状态词/灯色一变就通知主窗口刷新底部状态栏
        view.PresentationChanged += (_, _) =>
        {
            UpdateTabDot(profile);
            TrackSessionAvailability();
            WatchForAutoReconnect(profile, view);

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

        // 改的正好是配置页正在编辑的那台，标题里的主机名也要跟着改
        if (Equals(_vm.SelectedProfile, profile))
        {
            UpdateConfigTabTitle();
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

        CancelAutoReconnect(profile);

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

        // 关掉最后一个会话后，最大化/全屏就没有意义了：按可用性重新判定，
        // 如果还停在这两种布局里，15 秒后会自动退回普通布局。
        TrackSessionAvailability();

        // 键盘跟着会话走：一个都不剩就一起收起来
        if (_sessionViews.Count == 0)
        {
            HideScreenKeyboard();
        }

        // 用户主动断开（不是重连前的正常拆除）：立刻退出全屏/最大化。
        // 全屏时侧栏、标签栏、状态栏全是隐藏的，等 15 秒的兜底计时器到点，
        // 用户只会对着一块静止的桌面残影发呆，还找不到退出的入口。
        if (activateFallback && !HasConnectedSession)
        {
            ExitFullscreen();

            if (_layoutMaximized)
            {
                SetLayoutMaximized(false);
            }
        }

        _vm.Log(TunnelLogLevel.Info, $"会话「{profile.DisplayTitle}」已关闭。");

        if (activateFallback && Equals(_activeKey, profile))
        {
            // 断开之后回主页：九宫格里还摆着这些主机，想重连点一下就行，
            // 比留在一块已经断掉的黑屏上更直观
            Activate(HomeTabKey);
        }
        else
        {
            UpdateShellState();
        }
    }

    // ================= 全局设置（标签页） =================

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        EnsureSettingsTab();
        Activate(SettingsTabKey);
    }

    private static string NameOf(HotkeyBinding? binding) => binding?.ToString() ?? "未设置";

    // ================= 测试连通性 =================

    /// <summary>
    /// 测试连通性：结果只写状态栏那一行（不弹窗）。
    /// 成功给「连通正常 · 建链 xx ms」，失败给一句「卡在哪一段」，完整的多行分析放进 ToolTip。
    /// </summary>
    private async void OnTestClick(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedProfile is not { } profile)
        {
            FlashStatus("先在左侧选一台主机", false, "「测试连通性」测的是当前选中的那条配置。");
            return;
        }

        await TestProfileConnectivityAsync(profile);
    }

    /// <summary>
    /// 端到端连通性测试：本机 → 隧道 → 代理 → 远程主机，四段全通且 RDP 服务真的回应才算通。
    /// 延时显示的是这次握手的往返时间（客户端 ↔ 远程主机），建链耗时单独记在日志里。
    /// </summary>
    private async Task TestProfileConnectivityAsync(ConnectionProfile profile)
    {
        var error = ValidateProfile(profile);
        if (error is not null)
        {
            FlashStatus($"{profile.DisplayTitle} · 配置不完整，无法测试", false, error);
            return;
        }

        SetBusy(true);
        try
        {
            _vm.Log(TunnelLogLevel.Info, $"开始测试连通性：{profile.DisplayTitle}…");
            FlashStatus($"{profile.DisplayTitle} · 正在测试…", true, null);

            var result = await ConnectivityTester.TestEndToEndAsync(
                profile.EffectiveProxy, profile.Host, profile.Port, profile.EffectiveLoopbackAddress);

            foreach (var step in result.Steps)
            {
                _vm.Log(result.Success ? TunnelLogLevel.Info : TunnelLogLevel.Error, $"探测：{step}");
            }

            var tooltip = result.Success
                ? result.Message + $"\n\n时延（客户端 ↔ 远程主机）：{result.RttMilliseconds} ms"
                  + $"\n建链耗时：{result.SetupMilliseconds} ms"
                : result.Message;

            FlashStatus(result.Success
                    ? $"{profile.DisplayTitle} · 连通正常 · 延时 {result.RttMilliseconds} ms"
                    : $"{profile.DisplayTitle} · 连通失败 · {FirstLine(result.Message)}",
                result.Success,
                tooltip);
        }
        catch (Exception ex)
        {
            _vm.Log(TunnelLogLevel.Error, $"测试连通性异常：{ex.Message}");
            FlashStatus($"{profile.DisplayTitle} · 测试连通性异常", false, ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>取多行提示的第一行，状态栏放不下整段分析。</summary>
    private static string FirstLine(string text)
    {
        var line = text.Split('\n')[0].Trim();

        // 「卡在「代理 → 目标 192.0.2.10:3389」：」这类句尾冒号去掉，读起来更像状态而不是报错
        return line.TrimEnd('：', ':').Trim();
    }

    // ---- 状态栏的一行临时提示 ----
    // 测试连通性、配置不完整这类「一次性结果」走这里：显示在端点信息那一格，8 秒后自动让位，
    // 期间任何一次 UpdateShellState 都不会把它冲掉（配置页来回切也不会闪没）。

    private const int StatusFlashSeconds = 8;

    private string? _statusFlash;
    private Brush? _statusFlashBrush;
    private Brush? _sessionInfoDefaultBrush;
    private DispatcherTimer? _statusFlashTimer;

    /// <summary>连接前探测 / 开机流程的取消源；状态栏「停止」按钮会 Cancel 它。</summary>
    private CancellationTokenSource? _wakeCts;

    private void FlashStatus(string text, bool ok, string? tooltip)
    {
        _statusFlash = text;
        _statusFlashBrush = new SolidColorBrush(
            ok ? Color.FromRgb(0x15, 0x80, 0x3D) : Color.FromRgb(0xB9, 0x1C, 0x1C));

        SessionInfo.Text = text;
        SessionInfo.Foreground = _statusFlashBrush;
        SessionInfo.ToolTip = tooltip;

        if (_statusFlashTimer is null)
        {
            _statusFlashTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(StatusFlashSeconds) };
            _statusFlashTimer.Tick += (_, _) =>
            {
                _statusFlashTimer!.Stop();
                _statusFlash = null;
                _statusFlashBrush = null;
                SessionInfo.ToolTip = null;
                UpdateShellState();
            };
        }

        _statusFlashTimer.Stop();
        _statusFlashTimer.Start();
    }

    /// <summary>探测 / 开机流程进行时亮出状态栏「停止」，结束后收起。</summary>
    private void ShowWakeStop(bool visible)
    {
        StopWakeButton.IsEnabled = true;
        StopWakeButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>状态栏「停止」：取消当前主机的探测或开机流程，不波及已连着的 RDP 会话。</summary>
    private void OnStopWakeClick(object sender, RoutedEventArgs e)
    {
        var cts = _wakeCts;
        if (cts is null || cts.IsCancellationRequested)
        {
            return;
        }

        StopWakeButton.IsEnabled = false;
        _vm.Log(TunnelLogLevel.Warning, "用户点了「停止」，正在终止探测 / 开机流程");
        FlashStatus("正在停止…", false, null);
        cts.Cancel();
    }

    /// <summary>临时提示还在显示时，让 UpdateShellState 别把状态栏那一格刷回端点信息。</summary>
    private void ApplyStatusFlash()
    {
        _sessionInfoDefaultBrush ??= SessionInfo.Foreground;

        if (_statusFlash is not null)
        {
            SessionInfo.Text = _statusFlash;
            SessionInfo.Foreground = _statusFlashBrush ?? _sessionInfoDefaultBrush;
            return;
        }

        SessionInfo.Foreground = _sessionInfoDefaultBrush;
    }

    // ================= 会话列表操作 =================

    private void OnNewClick(object sender, RoutedEventArgs e)
    {
        var profile = _vm.CreateNewProfile();
        _vm.Profiles.Add(profile);
        OpenConfigTab(profile, isNew: true);
        _vm.Save();
        _vm.Log(TunnelLogLevel.Info, $"已新建连接「{profile.Name}」，请填写目标地址与代理信息。");
    }

    private void OnDuplicateClick(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedProfile is { } source)
        {
            DuplicateProfile(source);
        }
    }

    /// <summary>复制一份配置：紧跟原条目插入，名称加「副本」，然后选中新的一份。</summary>
    private void DuplicateProfile(ConnectionProfile source)
    {
        var copy = source.CloneAsNew(MakeCopyName(source.Name));
        copy.LoopbackAddress = _vm.AllocateLoopbackAddress();

        var index = _vm.Profiles.IndexOf(source);
        _vm.Profiles.Insert(index < 0 ? _vm.Profiles.Count : index + 1, copy);
        _vm.SelectedProfile = copy;
        _vm.Save();

        _vm.Log(TunnelLogLevel.Info, $"已复制连接「{source.DisplayTitle}」→「{copy.DisplayTitle}」。");
    }

    /// <summary>
    /// 名称加「副本」；已经叫「某某 副本」再复制一次就叫「某某 副本 2」，
    /// 免得侧栏里出现一排一模一样的名字。
    /// </summary>
    private string MakeCopyName(string name)
    {
        var trimmed = string.IsNullOrWhiteSpace(name) ? "新建连接" : name.Trim();
        var candidate = $"{trimmed} 副本";

        for (var i = 2; _vm.Profiles.Any(p => p.DisplayTitle == candidate) && i < 1000; i++)
        {
            candidate = $"{trimmed} 副本 {i}";
        }

        return candidate;
    }

    private async void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedProfile is { } target)
        {
            await DeleteProfileAsync(target);
        }
    }

    private async Task DeleteProfileAsync(ConnectionProfile target)
    {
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

        _vm.Log(TunnelLogLevel.Info, $"已删除连接「{target.DisplayTitle}」。");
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
        if (_vm.SelectedProfile is { } profile)
        {
            await OpenExternalAsync(profile);
        }
    }

    /// <summary>
    /// 用系统 mstsc 连接指定主机（同一套本地隧道）。配置页的「系统 mstsc 打开」按钮
    /// 与会话页失败覆盖层的降级按钮共用这条路径。
    /// </summary>
    private async Task OpenExternalAsync(ConnectionProfile profile)
    {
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

            var connector = ProxyConnectorFactory.Create(profile.EffectiveProxy);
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

        return ProxyConnectorFactory.Validate(profile.EffectiveProxy);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        SaveQuietly();

        // 关窗时窗口可能正好在最大化/最小化状态，这里走 RestoreBounds 那条路记还原态矩形
        CaptureWindowGeometry();
        _geometrySaveTimer?.Stop();

        if (!SuppressConfigSave && SidebarColumn.ActualWidth > 0)
        {
            _uiState.SidebarWidth = SidebarColumn.ActualWidth;
            _uiState.Save();
        }

        if (_hwnd != IntPtr.Zero)
        {
            UnregisterHotKey(_hwnd, HotkeyFullscreen);
            UnregisterHotKey(_hwnd, HotkeyMinimize);
            UnregisterHotKey(_hwnd, HotkeyCycleHost);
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

    /// <summary>自检用：关掉自动重连，单独验证「断开 15 秒自动退出最大化/全屏」。</summary>
    internal bool AutoReconnectEnabled { get; set; } = true;

    /// <summary>自检用：最大化/全屏按钮当前是否可点（没连上会话时应为 false）。</summary>
    internal bool ModeButtonsEnabled => MaximizeLayoutButton.IsEnabled && FullscreenButton.IsEnabled;

    /// <summary>自检用：首页当前是否可见。</summary>
    internal bool HomeVisible => _home.Visibility == Visibility.Visible;

    /// <summary>自检用：当前激活的标签名（主页 / 配置 / 会话标题）。</summary>
    internal string ActiveTabName => _activeKey switch
    {
        null => "none",
        _ when Equals(_activeKey, HomeTabKey) => "主页",
        _ when Equals(_activeKey, ConfigTabKey) => "配置",
        ConnectionProfile p => p.DisplayTitle,
        _ => _activeKey.ToString() ?? "?"
    };

    /// <summary>自检用：首页上摆了多少张主机卡片。</summary>
    internal int HomeCardCount => _home.CardCount;

    /// <summary>自检用：右侧现在有几颗气泡（= 几个已开的会话）。</summary>
    internal int BubbleCountForTest => _bubbles.Count;

    /// <summary>
    /// 自检用：每颗气泡一行「标题|底色|Top|是否当前|所属主机卡片色」，
    /// 用来核对「一颗气泡一个主机、颜色跟首页贴片一致、竖着不重叠」。
    /// </summary>
    internal string BubbleSnapshotForTest()
    {
        var lines = new List<string>();

        foreach (var bubble in OrderedBubbles())
        {
            var profile = _bubbles.FirstOrDefault(kv => ReferenceEquals(kv.Value, bubble)).Key;
            lines.Add($"{bubble.HostTitle}|{bubble.SurfaceColorHex}|{bubble.Top:F0}"
                      + $"|active={bubble.ActiveForTest}|card={profile?.CardColorHex ?? "-"}");
        }

        return "BUBBLES=" + string.Join(" ;; ", lines);
    }

    /// <summary>自检用：等价于双击某颗气泡（切换显示那台主机）。</summary>
    internal void SwitchBubbleForTest(string profileName)
    {
        if (FindProfileByName(profileName) is { } profile)
        {
            OnBubbleSwitch(profile);
        }
    }

    /// <summary>自检用：等价于右键某颗气泡（弹它的功能面板）。</summary>
    internal void OpenBubbleMenuForTest(string profileName)
    {
        if (FindProfileByName(profileName) is { } profile)
        {
            OnBubbleMenu(profile);
        }
    }

    /// <summary>自检用：按显示名找配置。</summary>
    internal ConnectionProfile? FindProfileByName(string name) =>
        _vm.Profiles.FirstOrDefault(p => string.Equals(p.DisplayTitle, name, StringComparison.Ordinal)
                                         || string.Equals(p.Name, name, StringComparison.Ordinal));

    /// <summary>自检用：配置列表里的第一条（没指定名字时用它）。</summary>
    internal ConnectionProfile? FirstProfileForTest => _vm.Profiles.FirstOrDefault();

    /// <summary>自检用：走首页那条「连接 / 最大化连接」路径。</summary>
    internal Task ConnectFromHomeForTestAsync(ConnectionProfile profile, bool maximize) =>
        ConnectFromHomeAsync(profile, maximize);

    /// <summary>自检用：等价于在首页单击这张主机卡片（新行为＝常规模式连接，不自动最大化）。</summary>
    internal void ClickHomeCardForTest(ConnectionProfile profile) => _home.ClickCardForTest(profile);

    /// <summary>自检用：选中某条配置（「测试连通性」作用在选中项上）。</summary>
    internal void SelectProfileForTest(ConnectionProfile profile) => _vm.SelectedProfile = profile;

    /// <summary>
    /// 自检用：点一次「测试连通性」，等状态栏出现结果后把那一行的文本 / 颜色 / ToolTip 回读出来。
    /// 用来证明结果是写进状态栏的，而不是弹了个对话框等人点「确定」。
    /// </summary>
    internal async Task<string> TestConnectivityForTestAsync()
    {
        OnTestClick(this, new RoutedEventArgs());

        for (var i = 0; i < 80; i++)
        {
            await Task.Delay(200);

            // 「正在测试…」是中间态，等它被结果替换掉
            if (_statusFlash is { } flash && !flash.Contains("正在测试", StringComparison.Ordinal))
            {
                break;
            }
        }

        return $"STATUS_FLASH={_statusFlash ?? "none"}" + Environment.NewLine
               + $"STATUS_COLOR={(_statusFlashBrush as SolidColorBrush)?.Color.ToString() ?? "none"}"
               + Environment.NewLine
               + $"STATUS_TEXT={SessionInfo.Text}" + Environment.NewLine
               + $"STATUS_TIP={SessionInfo.ToolTip ?? "none"}";
    }

    /// <summary>自检用：直接按固定像素改远端画布，观察控件 DesktopWidth 是否真的跟着变。</summary>
    internal bool ForceDisplaySizeForTest(int width, int height) =>
        _activeKey is ConnectionProfile p
        && _sessionViews.TryGetValue(p, out var v)
        && v.Session is { } s
        && s.ForceDisplaySize(width, height);

    /// <summary>自检用：活动会话是否已经连上。</summary>
    internal bool ActiveSessionConnected =>
        _activeKey is ConnectionProfile p
        && _sessionViews.TryGetValue(p, out var v)
        && v.Session is { State: RemoteSessionState.Connected };

    /// <summary>自检用：当前窗口矩形（DIP）。</summary>
    internal (double Left, double Top, double Width, double Height, bool Maximized) WindowGeometry =>
        (Left, Top, Width, Height, WindowState == WindowState.Maximized);

    /// <summary>自检用：把窗口摆到指定矩形，模拟用户拖动/缩放窗口。</summary>
    internal void SetWindowGeometryForTest(double left, double top, double width, double height)
    {
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowState = WindowState.Normal;
        Left = left;
        Top = top;
        Width = width;
        Height = height;
        UpdateLayout();
    }

    /// <summary>自检用：不等防抖计时器，直接走一次落盘。</summary>
    internal void CaptureWindowGeometryForTest() => CaptureWindowGeometry();

    internal async Task<string> TestConnectAsync(ConnectionProfile profile)
    {
        // 自检拿到的往往是配置库里已有的对象，重复 Insert 会在侧栏里堆出一串同名主机。
        if (!_vm.Profiles.Contains(profile))
        {
            _vm.Profiles.Insert(0, profile);
        }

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
