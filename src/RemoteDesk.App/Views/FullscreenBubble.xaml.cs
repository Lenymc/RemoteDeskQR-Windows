using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace RemoteDesk.App.Views;

/// <summary>
/// 贴在界面右缘的那颗半透明小气泡：常态、最大化、全屏都显示，且形态一致——都是被边缘裁掉一半的半圆。
/// 一个已连接的会话一颗气泡，竖着排在右缘，颜色取自这台主机在首页卡片上的颜色。
/// 手势：单击 / 双击 / 右键各绑定一个可配置动作（全局设置里选），按住拖动换位置。
/// 功能面板复刻 Android 版：竖状图标一级栏 + 左侧级联二级选项列表。
///
/// 为什么是一个独立窗口而不是主窗口里的元素：主窗口里内嵌的 RDP 控件是 HwndHost
/// 子窗口，会把同一窗口里的所有 WPF 内容盖住（空域问题）；独立顶层窗口才画得出来。
/// </summary>
public partial class FullscreenBubble : Window
{
    /// <summary>默认气泡直径（DIP）。三档（小 30 / 中 36 / 大 42）在「全局设置」里选。</summary>
    public const double DefaultDiameter = 30;

    /// <summary>本颗气泡的直径（DIP）。露出屏幕的那一半是它的半径。</summary>
    public double Diameter { get; private set; } = DefaultDiameter;

    private double Radius => Diameter / 2;

    /// <summary>收起时窗口宽度 = 半径，形状再向右多伸出半径，正好被窗口边缘裁成半圆。</summary>
    private double BubbleWidth => Radius;

    /// <summary>
    /// 气泡可以贴的那块区域（**物理像素**）。跨屏 DPI 不一致时，DIP 坐标是有歧义的：
    /// WPF 把 Window.Left/Top 按「窗口当前所在显示器」的缩放换算，窗口还没挪过去时
    /// 就会差一个系数（笔记本 125% + 外接 100% 时，气泡会被推到屏幕外看不见）。
    /// 所以这里全程用物理像素，落位一律走 SetWindowPos，和键盘窗口同一套做法。
    /// </summary>
    private Rect _screenPx = new(0, 0, 1920, 1080);

    /// <summary>目标显示器的缩放系数（DIP → 物理像素用）。尺寸仍是 DIP，只有位置按像素算。</summary>
    private double _dpiScale = 1.0;

    /// <summary>气泡左上角（物理像素），位置唯一真值。</summary>
    private double _leftPx;
    private double _topPx;

    private bool _onRight = true;
    private double _topRatio = 0.5;

    private bool _dragging;
    private bool _moved;
    private Point _dragOriginPx;
    private double _dragLeftPx;
    private double _dragTopPx;

    // ================= 手势轨迹（诊断） =================
    // 自检里的合成鼠标偶发不生效（344->344），靠这条轨迹区分
    // 「按下/移动没送达气泡」和「送达但松手被弹回」。
    private readonly System.Text.StringBuilder _gestureTrace = new();

    /// <summary>诊断用：本次进程内气泡手势的轨迹（按下/移动/抬起时的 Top）。</summary>
    internal string GestureTrace => _gestureTrace.ToString();

    private void TraceGesture(string stage)
    {
        if (_gestureTrace.Length > 400)
        {
            _gestureTrace.Clear();
        }

        _gestureTrace.Append($"{stage}{_topPx:0} ");
    }

    /// <summary>左键按下中（可能演变成拖动 / 单击）。</summary>
    private bool _pressed;

    /// <summary>单击计时：短按抬手后等一个双击判定时间，没等到第二下才最小化。</summary>
    private DispatcherTimer? _clickTimer;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetDoubleClickTime();

    private int? _latencyMs;

    /// <summary>气泡底色，默认是原来的深蓝黑；接上主机后换成这台主机在首页卡片上的颜色。</summary>
    private Color _baseColor = Color.FromRgb(0x10, 0x17, 0x1F);

    /// <summary>气泡边框颜色（全局设置里可自定义，默认白）。</summary>
    private Color _borderColor = Colors.White;

    /// <summary>是否是「当前正在显示」的那台主机：是的话白边更实、更粗。</summary>
    private bool _isActive = true;

    /// <summary>这一下按下是双击的第二下：别再当单击去开面板。</summary>
    private bool _suppressClick;

    /// <summary>
    /// 面板上次关闭的时刻（TickCount64）。StaysOpen=False 的 Popup 会在「按下」阶段自己关掉，
    /// 所以右键抬起时它早就是关着的了，只能靠这个时间戳判断「刚刚那一下是不是我关的」。
    /// </summary>
    private long _panelClosedAt;

    /// <summary>面板刚被这次点击关掉的时间窗（毫秒）。</summary>
    private const long PanelJustClosedWindow = 400;

    // ================= 两级功能菜单 =================

    private enum ToolKind { Display, Window, View, Bubble, Keyboard, Session }

    /// <summary>一级顺序与 Android 版一致；「模式」是移动端触控/模拟鼠标，Windows 无对应概念故省略。</summary>
    private static readonly (ToolKind Kind, string Name, string Icon)[] Tools =
    {
        (ToolKind.Display, "显示", "M2,3 L22,3 L22,16 L2,16 Z M9,20 L15,20 M12,16 L12,20"),
        (ToolKind.Window, "窗口", "M3,8 L3,3 L8,3 M16,3 L21,3 L21,8 M21,16 L21,21 L16,21 M8,21 L3,21 L3,16"),
        (ToolKind.View, "缩放", "M10,3 A7,7 0 1 0 10,17 A7,7 0 1 0 10,3 M15,15 L21,21"),
        (ToolKind.Bubble, "气泡", "M12,3 A9,9 0 1 0 12,21 A9,9 0 1 0 12,3 M12,10 A2,2 0 1 0 12,14 A2,2 0 1 0 12,10"),
        (ToolKind.Keyboard, "键盘", "M2,6 L22,6 L22,18 L2,18 Z M6,10 L6,10 M10,10 L10,10 M14,10 L14,10 M18,10 L18,10 M6,14 L18,14"),
        (ToolKind.Session, "会话", "M12,3 A9,9 0 1 0 12,21 A9,9 0 1 0 12,3 M12,7 L12,12 L16,14"),
    };

    /// <summary>
    /// 会话中不可用的工具。缩放已经改成建链期生效（desktopScaleFactor 在建连协商时下发），
    /// 进会话以后再点这些档位不会改变远端画面，所以整项置灰、不响应鼠标。
    /// </summary>
    private static readonly HashSet<ToolKind> DisabledTools = new() { ToolKind.View };

    /// <summary>透明度档位（透明程度 %）：0% 完全不透明，90% 最透明，始终留 10% 底色。</summary>
    private static readonly int[] OpacitySteps = { 0, 20, 40, 60, 80, 90 };

    private static readonly int[] ScaleSteps = { 100, 125, 150, 175 };

    private static readonly (string Name, int Width, int Height)[] Resolutions =
    {
        ("自适应", 0, 0), ("1280 × 720", 1280, 720),
        ("1600 × 900", 1600, 900), ("1920 × 1080", 1920, 1080),
    };

    private readonly List<Button> _toolButtons = new();
    private TextBlock? _keyboardLabel;
    private int _activeTool = -1;

    private static readonly SolidColorBrush MenuAccent = new(Color.FromRgb(0x25, 0x63, 0xEB));
    private static readonly SolidColorBrush MenuDark = new(Color.FromRgb(0x1A, 0x23, 0x32));
    private static readonly SolidColorBrush MenuSelectedBg = new(Color.FromRgb(0xE3, 0xEB, 0xFB));
    private static readonly SolidColorBrush MenuNote = new(Color.FromRgb(0x6B, 0x72, 0x80));

    // 当前选项状态（由主窗口 SyncOptions / SetMode / SetOpacity 灌进来，绘制二级列表时读它们）
    private bool _autoResolution = true;
    private int _desktopWidth;
    private int _desktopHeight;
    private int _colorDepth = 32;
    private int _scalePercent = 100;
    private bool? _remoteScaleSupported;
    private bool _fullscreenEnabled = true;
    private bool _restoreEnabled;
    private bool _keyboardVisible;

    public FullscreenBubble()
    {
        InitializeComponent();
        PanelHost.Closed += (_, _) => _panelClosedAt = Environment.TickCount64;
        BuildToolbar();

        // 兜底：WPF 自己在 Show / DPI 变化后可能会按 Left/Top 再摆一次窗口。
        // 一旦发现实际位置和我们要的物理像素位置不一致，立刻纠正回来，防止气泡跑到屏幕外。
        LocationChanged += OnLocationChangedGuard;

        // 置灰项收不到 MouseEnter，靠工具栏的移动补一次「收掉上一项高亮」
        ToolbarItems.MouseMove += OnToolbarMouseMove;
    }

    /// <summary>测一次延迟，返回毫秒；拿不到返回 null（没连会话、探测失败）。只在面板打开时用。</summary>
    public Func<Task<int?>>? LatencyProbe { get; set; }

    public event EventHandler? RestoreRequested;

    /// <summary>面板里点了「全屏」：进入全屏（铺满整块屏幕）。</summary>
    public event EventHandler? FullscreenRequested;

    /// <summary>面板里点了「最小化」：把主窗口收到任务栏，会话不断。</summary>
    public event EventHandler? MinimizeRequested;

    /// <summary>拖动松手：位置变了，主窗口要把整串气泡重新排一遍并记住。</summary>
    public event EventHandler? PositionChanged;

    /// <summary>气泡透明度被选中（传出的是透明程度 0 ~ 0.9），由主窗口负责记住并灌给所有气泡。</summary>
    public event EventHandler<double>? OpacityChosen;

    /// <summary>选了固定分辨率（Width/Height 为 0 表示回到跟随窗口）。</summary>
    public event EventHandler<Size>? ResolutionChosen;

    public event EventHandler<int>? ColorDepthChosen;

    /// <summary>选了远程缩放档位（100 / 125 / 150 / 175）。</summary>
    public event EventHandler<int>? ScaleChosen;

    /// <summary>会话菜单里的操作，主窗口负责执行。</summary>
    public event EventHandler<BubbleSessionAction>? SessionActionChosen;

    /// <summary>「键盘」一级项：请求打开 / 关闭系统屏幕键盘，参数是目标可见状态。</summary>
    public event EventHandler<bool>? KeyboardToggleRequested;

    /// <summary>手势触发了可配置动作：统一交给主窗口分派，气泡自己不决定做什么。</summary>
    public event EventHandler<BubbleAction>? ActionRequested;

    /// <summary>三种手势绑定的动作（全局设置里选），None = 这个手势不做事。</summary>
    public BubbleAction ClickAction { get; set; } = BubbleAction.Minimize;

    public BubbleAction DoubleClickAction { get; set; } = BubbleAction.Switch;

    public BubbleAction RightClickAction { get; set; } = BubbleAction.Menu;

    /// <summary>悬停多久弹功能面板（毫秒，0 = 不自动弹）。主窗口从 ui.json 灌进来。</summary>
    public int HoverDelayMs { get; set; } = 1500;

    /// <summary>None 不往外抛，其余动作一律交给主窗口。</summary>
    private void RaiseAction(BubbleAction action)
    {
        if (action != BubbleAction.None)
        {
            ActionRequested?.Invoke(this, action);
        }
    }

    public bool OnRight => _onRight;

    public double TopRatio => _topRatio;

    public bool PanelOpen => PanelHost.IsOpen;

    // ================= 定位与形状 =================

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect32 rect);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Rect32
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    /// <summary>
    /// 贴到给定区域（**物理像素**）的一条边上，竖直位置按比例还原。
    /// 形态与最大化/全屏完全一致：始终是被边缘裁掉一半的半圆。
    /// dpiScale 是这块区域所在显示器的缩放（气泡尺寸是 DIP，换算成像素要用它）。
    /// </summary>
    public void Place(Rect screenPx, double dpiScale, bool onRight, double topRatio)
    {
        _screenPx = screenPx;
        _dpiScale = dpiScale > 0 ? dpiScale : 1.0;
        _onRight = onRight;
        _topRatio = Math.Clamp(topRatio, 0.02, 0.98);
        Reposition();
    }

    /// <summary>换档气泡大小（30 / 36 / 42，其余值回默认档）。位置在换档后重算。</summary>
    public void SetDiameter(double diameter)
    {
        var d = diameter is 30 or 36 or 42 ? diameter : DefaultDiameter;
        if (Diameter == d)
        {
            return;
        }

        Diameter = d;
        Reposition();
    }

    private void Reposition()
    {
        Width = BubbleWidth;
        Height = Diameter;

        // 形状本身比窗口宽一个半径，多出来的那一截伸出窗口、被边缘裁掉，
        // 于是看着就是一个贴着边缘的半圆。
        Bubble.Width = Width + Radius;
        Bubble.Height = Diameter;
        Bubble.CornerRadius = new CornerRadius(Radius);

        // 尺寸保持 DIP（窗口自己按所在屏缩放），位置一律折成物理像素
        var widthPx = Width * _dpiScale;
        var heightPx = Height * _dpiScale;
        var centerY = _screenPx.Top + _topRatio * _screenPx.Height;

        _topPx = Math.Clamp(
            centerY - heightPx / 2,
            _screenPx.Top,
            Math.Max(_screenPx.Top, _screenPx.Bottom - heightPx));
        _leftPx = _onRight ? _screenPx.Right - widthPx : _screenPx.Left;

        ApplyPositionPx();
        ApplyShapeForSide();
    }

    /// <summary>
    /// 用 SetWindowPos 落位（物理像素）。不能用 Left/Top：那两个属性是 DIP，
    /// 窗口还在另一块屏幕时 WPF 会按那块屏的缩放换算，跨屏 DPI 不同就会整体偏移甚至出界。
    /// </summary>
    /// <summary>正在用 SetWindowPos 落位：这期间的 LocationChanged 不触发守卫，免得自己跟自己抢。</summary>
    private bool _applyingPosition;

    private void ApplyPositionPx()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;   // 窗口还没建，等 OnSourceInitialized / ShowBubble 时再落一次
        }

        _applyingPosition = true;
        try
        {
            SetWindowPos(
                hwnd,
                IntPtr.Zero,
                (int)Math.Round(_leftPx),
                (int)Math.Round(_topPx),
                0,
                0,
                SwpNoSize | SwpNoZOrder | SwpNoActivate);
        }
        finally
        {
            _applyingPosition = false;
        }
    }

    /// <summary>真实窗口位置（物理像素）。拖动手势以它为准，避免内部值与实际不一致。</summary>
    private bool TryGetPositionPx(out double leftPx, out double topPx)
    {
        leftPx = _leftPx;
        topPx = _topPx;

        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var rect))
        {
            return false;
        }

        leftPx = rect.Left;
        topPx = rect.Top;
        return true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // 窗口刚建出来时 WPF 会按 Left/Top 默认值（0,0）摆，这里补一次物理像素落位
        ApplyPositionPx();
    }

    /// <summary>
    /// 位置守卫：只要实际窗口位置偏离了我们算的物理像素位置，就重新落位。
    /// WPF 的 Left/Top 是 DIP，跨屏不同缩放时会按「窗口当前所在屏」换算，
    /// 很可能把窗口摆到别的显示器甚至桌子外面去，这个守卫是最后一道保险。
    /// </summary>
    private void OnLocationChangedGuard(object? sender, EventArgs e)
    {
        if (_applyingPosition)
        {
            return;
        }

        if (!TryGetPositionPx(out var leftPx, out var topPx))
        {
            return;
        }

        // 容忍 2px：SetWindowPos 的取整与 DPI 换算可能带来 1px 抖动，留着免得来回抢
        if (Math.Abs(leftPx - _leftPx) <= 2 && Math.Abs(topPx - _topPx) <= 2)
        {
            return;
        }

        ApplyPositionPx();
    }

    /// <summary>
    /// 换到缩放不同的显示器：WPF 会按新 DPI 缩放窗口尺寸，像素尺寸随之变化，
    /// 贴边位置必须重算，否则右边缘会露出空隙或跑出屏幕。
    /// </summary>
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _dpiScale = newDpi.DpiScaleX > 0 ? newDpi.DpiScaleX : 1.0;
        Reposition();
    }

    /// <summary>
    /// 贴右边时形状往右伸出半径（被窗口右缘裁掉），贴左边时反过来往左伸出。
    /// 两种情况下"被裁掉的一半"都在屏幕外，看着就是贴在边缘的半圆。
    /// </summary>
    private void ApplyShapeForSide()
    {
        Bubble.Margin = _onRight ? new Thickness(0, 0, -Radius, 0) : new Thickness(-Radius, 0, 0, 0);
        Bubble.HorizontalAlignment = _onRight ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        QualityDot.HorizontalAlignment = _onRight ? HorizontalAlignment.Left : HorizontalAlignment.Right;

        // 质量点始终落在「露在外面那一半」的中间
        var dot = Math.Max(4, Radius * 0.34);
        QualityDot.Width = dot;
        QualityDot.Height = dot;
        var dotMargin = Math.Max(2, Radius / 2 - dot / 2);

        QualityDot.Margin = _onRight
            ? new Thickness(dotMargin, 0, 0, 0)
            : new Thickness(0, 0, dotMargin, 0);
    }

    // ================= 外观：主机名 + 卡片底色 =================

    /// <summary>
    /// 绑到一台主机：气泡底色用这台主机在首页九宫格上的卡片色，
    /// 这样右侧一串气泡一眼就能和首页贴片对上号。
    /// 不设 ToolTip：悬停时不再弹出那行白色说明文字。
    /// </summary>
    public void SetHost(string title, string colorHex)
    {
        HostTitle = title;
        SetBaseColor(ParseHex(colorHex, _baseColor));
    }

    public string HostTitle { get; private set; } = string.Empty;

    /// <summary>诊断用：可见性、置顶与当前位置（物理像素 + 所在区域），供主窗口写进落盘日志远程取证。</summary>
    internal string StateForDiagnostics
    {
        get
        {
            TryGetPositionPx(out var leftPx, out var topPx);
            return $"visible={IsVisible} topmost={Topmost} dpi={_dpiScale:0.##} "
                   + $"px=({leftPx:0},{topPx:0}) {ActualWidth:0}x{ActualHeight:0} "
                   + $"区域=({_screenPx.Left:0},{_screenPx.Top:0})-({_screenPx.Right:0},{_screenPx.Bottom:0})";
        }
    }

    public void SetBaseColor(Color color)
    {
        if (_baseColor == color)
        {
            return;
        }

        _baseColor = color;
        ApplySurface();
    }

    /// <summary>换气泡边框颜色（#RRGGBB，空串/非法 = 默认白）。全局设置里改，所有气泡一起换。</summary>
    public void SetBorderColor(string? hex)
    {
        var raw = hex?.Trim().TrimStart('#');
        var color = raw is { Length: 6 }
            ? TryParseRgb(raw, out var rgb) ? rgb : Colors.White
            : Colors.White;

        if (_borderColor == color)
        {
            return;
        }

        _borderColor = color;
        ApplySurface();
    }

    private static bool TryParseRgb(string raw, out Color color)
    {
        try
        {
            color = Color.FromRgb(
                Convert.ToByte(raw[..2], 16),
                Convert.ToByte(raw[2..4], 16),
                Convert.ToByte(raw[4..], 16));
            return true;
        }
        catch (Exception)
        {
            color = Colors.White;
            return false;
        }
    }

    /// <summary>标出哪一颗是当前显示的画面：白边加粗并且更实。</summary>
    public void SetActive(bool active)
    {
        if (_isActive == active)
        {
            return;
        }

        _isActive = active;
        ApplySurface();
    }

    private static Color ParseHex(string? hex, Color fallback)
    {
        var raw = hex?.Trim().TrimStart('#');
        if (raw is not { Length: 6 })
        {
            return fallback;
        }

        try
        {
            return Color.FromRgb(
                Convert.ToByte(raw[..2], 16),
                Convert.ToByte(raw[2..4], 16),
                Convert.ToByte(raw[4..], 16));
        }
        catch (Exception)
        {
            return fallback;
        }
    }

    // ================= 显示 / 隐藏 =================

    public void ShowBubble()
    {
        if (!IsVisible)
        {
            Show();
        }

        // Show 之后 WPF 可能按 Left/Top 重新摆一次，补一次物理像素落位更稳；
        // 再排一个 Loaded 优先级的回调，兜住 WPF 在首次布局后做的二次定位。
        ApplyPositionPx();
        Dispatcher.BeginInvoke(new Action(ApplyPositionPx), DispatcherPriority.Loaded);
    }

    public void HideBubble()
    {
        CloseMenu();
        _clickTimer?.Stop();
        _hoverOpenTimer?.Stop();
        _hoverCloseTimer?.Stop();
        _pressed = false;
        _dragging = false;

        if (IsVisible)
        {
            Hide();
        }
    }

    /// <summary>
    /// 只有最大化/全屏才置顶：常态下气泡要是 Topmost，切到别的程序它还会浮在最前面挡人。
    /// </summary>
    public void SetTopmost(bool on)
    {
        if (Topmost != on)
        {
            Topmost = on;
        }
    }

    // ================= 延迟 =================

    /// <summary>
    /// 只在打开设置面板时测一次：不弹胶囊、不占画面，纯粹给面板上那行小字用。
    /// </summary>
    private async Task RefreshLatencyAsync()
    {
        if (LatencyProbe is null)
        {
            return;
        }

        int? ms;
        try
        {
            ms = await LatencyProbe();
        }
        catch (Exception)
        {
            ms = null;
        }

        ApplyLatencyText(ms);
    }

    /// <summary>
    /// 面板上那行小字：与圆点同口径（最近 3 次建链耗时取平均）。
    /// 写的是「建链」不是「延时」——它量的是「本机 → 代理 → 目标 3389 建立连接的耗时」，
    /// 天然比 RDP 画面的实际往返大得多，写成「延时」会误导。
    /// </summary>
    private void ApplyLatencyText(int? ms)
    {
        _latencyMs = ms;
        PanelLatency.Text = ms is { } p ? $"建链 {p} ms" : "建链 —";
    }

    /// <summary>圆点颜色 + 面板小字一起设（圆点用 10 秒一次、三次平均后的值）。</summary>
    public void ApplyLatency(int? ms)
    {
        ApplyLatencyText(ms);
        ApplyLatencyDot(ms);
    }    /// <summary>只改圆点颜色：主窗口按「10s 一测、取 3 次平均、每 30s 刷一次」驱动它。</summary>
    public void ApplyLatencyDot(int? ms) => QualityDot.Fill = new SolidColorBrush(LatencyColor(ms));

    /// <summary>
    /// 圆点颜色就是延迟分级：&lt;1000ms 浅绿、1000~2000ms 橙、2000ms 以上红；
    /// 测不到（未连接 / 探测失败）保持中性灰，不要用红色吓人。
    /// </summary>
    private static Color LatencyColor(int? ms) => ms switch
    {
        null => Color.FromRgb(0xC6, 0xCE, 0xDA),
        < 1000 => Color.FromRgb(0x4A, 0xDE, 0x80),
        <= 2000 => Color.FromRgb(0xFB, 0x92, 0x3C),
        _ => Color.FromRgb(0xEF, 0x44, 0x44)
    };

    public int? LatencyMs => _latencyMs;

    // ================= 拖动 / 单击 =================

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out System.Drawing.Point point);

    /// <summary>当前鼠标位置（物理像素）。GetCursorPos 本身就是物理像素，不需要再按 DPI 换算。</summary>
    private Point CursorPx()
    {
        if (!GetCursorPos(out var p))
        {
            return new Point(_leftPx, _topPx);
        }

        return new Point(p.X, p.Y);
    }

    private void OnBubbleMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        // 双击的第二下：取消「单击」，执行双击绑定的动作
        if (e.ClickCount >= 2)
        {
            _suppressClick = true;
            _pressed = false;
            _dragging = false;
            _clickTimer?.Stop();
            if (DoubleClickAction != BubbleAction.Menu)
            {
                CloseMenu();
            }

            Bubble.ReleaseMouseCapture();
            RaiseAction(DoubleClickAction);
            e.Handled = true;
            return;
        }

        _suppressClick = false;
        _pressed = true;
        _dragging = true;
        _moved = false;
        _dragOriginPx = CursorPx();
        TryGetPositionPx(out _dragLeftPx, out _dragTopPx);
        TraceGesture("D");
        Bubble.CaptureMouse();
        e.Handled = true;
    }

    private void OnBubbleMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        // 必须用「屏幕坐标」算位移：窗口自己跟着鼠标走，用窗口内坐标算会一直自我抵消
        var now = CursorPx();
        var dx = now.X - _dragOriginPx.X;
        var dy = now.Y - _dragOriginPx.Y;

        if (!_moved && Math.Abs(dx) + Math.Abs(dy) < 4)
        {
            return;
        }

        // 位移超过 4px 才算「拖动」，抬手时就不再当单击去最小化
        _moved = true;

        var widthPx = Width * _dpiScale;
        var heightPx = Height * _dpiScale;
        _leftPx = Math.Clamp(
            _dragLeftPx + dx,
            _screenPx.Left - Radius * _dpiScale,
            Math.Max(_screenPx.Left - Radius * _dpiScale, _screenPx.Right - widthPx));
        _topPx = Math.Clamp(
            _dragTopPx + dy,
            _screenPx.Top,
            Math.Max(_screenPx.Top, _screenPx.Bottom - heightPx));
        ApplyPositionPx();
        TraceGesture("M");
    }

    private void OnBubbleMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        if (_suppressClick)
        {
            // 双击的第二下，MouseDown 已经处理完（切换主机），抬手不再做任何事
            _suppressClick = false;
            _pressed = false;
            _dragging = false;
            Bubble.ReleaseMouseCapture();
            e.Handled = true;
            return;
        }

        if (!_pressed)
        {
            return;
        }

        _pressed = false;
        _dragging = false;
        Bubble.ReleaseMouseCapture();
        e.Handled = true;

        if (!_moved)
        {
            // 短按：先等一个双击判定时间，确认没有第二下才执行单击绑定的动作
            StartClickTimer();
            return;
        }

        // 松手后吸回最近的一条边，并把竖直位置记成比例，下次还在原地
        TryGetPositionPx(out var leftPx, out var topPx);
        var widthPx = Width * _dpiScale;
        var heightPx = Height * _dpiScale;
        _onRight = leftPx + widthPx / 2 >= _screenPx.Left + _screenPx.Width / 2;
        _topRatio = Math.Clamp(
            (topPx + heightPx / 2 - _screenPx.Top) / Math.Max(1, _screenPx.Height), 0.02, 0.98);
        TraceGesture("U");
        Reposition();

        // 一串气泡是排在一起的：告诉主窗口「我挪了」，由它把整串重排并落盘
        PositionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 右键：执行右键绑定的动作。默认仍是弹功能面板，这时保留原来的防抖逻辑
    /// （面板已开就别关、刚被收起也别立刻弹回来）；换成别的动作就直接执行。
    /// 顺手把「待判定的单击」掐掉——否则左手刚单击完、右手马上右键会互相打架。
    /// </summary>
    private void OnBubbleMouseRightUp(object sender, MouseButtonEventArgs e)
    {
        _clickTimer?.Stop();
        e.Handled = true;

        var action = RightClickAction;
        if (action == BubbleAction.None)
        {
            return;
        }

        if (action == BubbleAction.Menu)
        {
            // 面板开着（多半是悬停弹的）：保持打开
            if (PanelHost.IsOpen)
            {
                return;
            }

            // 面板在极近时间内刚被程序收起（右键连点保护），别立刻又弹回去
            var justClosed = _panelClosedAt != 0
                             && Environment.TickCount64 - _panelClosedAt < PanelJustClosedWindow;
            _panelClosedAt = 0;

            if (justClosed)
            {
                return;
            }
        }

        RaiseAction(action);
    }

    // ================= 手势计时器：单击 =================
    // 三种左键手势：
    //   双击 → 执行双击绑定的动作
    //   按住拖动 → 换位置（松手吸回最近的边）
    //   单击（短按后松开）→ 执行单击绑定的动作，但要先等一个双击判定时间，
    //                        否则双击的第一下就动了，第二下根本落不到气泡上。

    private void StartClickTimer()
    {
        if (ClickAction == BubbleAction.None)
        {
            return;
        }

        if (_clickTimer is null)
        {
            _clickTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(Math.Max(250, GetDoubleClickTime()))
            };

            _clickTimer.Tick += (_, _) =>
            {
                _clickTimer?.Stop();
                RaiseAction(ClickAction);
            };
        }

        _clickTimer.Stop();
        _clickTimer.Start();
    }

    // ================= 设置面板 =================

    public void TogglePanel()
    {
        if (PanelHost.IsOpen)
        {
            CloseMenu();
            return;
        }

        OpenPanel();
    }

    /// <summary>弹出功能面板（右键与悬停共用），不切换当前会话。默认只展开一级栏。</summary>
    private void OpenPanel()
    {
        PanelHost.Placement = _onRight ? PlacementMode.Left : PlacementMode.Right;
        PanelHost.HorizontalOffset = _onRight ? -6 : 6;
        PanelHost.VerticalOffset = 0;

        // 贴左缘时把整块菜单镜像：工具栏仍然紧挨气泡，二级列表在它外侧。
        Grid.SetColumn(ToolbarRoot, _onRight ? 1 : 0);
        Grid.SetColumn(SubmenuRoot, _onRight ? 0 : 1);
        SubmenuRoot.Margin = _onRight ? new Thickness(0, 0, 8, 0) : new Thickness(8, 0, 0, 0);

        ResetSubmenu();
        PanelLatency.Text = _latencyMs is { } ms ? $"建链 {ms} ms" : "建链 —";
        _panelClosedAt = 0;
        PanelHost.IsOpen = true;

        // 点主窗口任意处收起菜单（气泡是独立窗口，点它自己不走这里）
        if (Owner is Window owner)
        {
            owner.PreviewMouseDown -= OnOwnerPreviewMouseDown;
            owner.PreviewMouseDown += OnOwnerPreviewMouseDown;
        }

        // 已经有值（30 秒一轮的平均）就直接用，保证面板上的数字和圆点颜色同源；
        // 只有还没测过（刚连上就打开面板）才临时测一次
        if (_latencyMs is null)
        {
            _ = RefreshLatencyAsync();
        }
    }

    private void OnOwnerPreviewMouseDown(object sender, MouseButtonEventArgs e) => CloseMenu();

    /// <summary>收起整套菜单，并把一级高亮 / 二级列表复位，下次打开回到初始态。</summary>
    private void CloseMenu()
    {
        if (Owner is Window owner)
        {
            owner.PreviewMouseDown -= OnOwnerPreviewMouseDown;
        }

        PanelHost.IsOpen = false;
        ResetSubmenu();
    }

    private void ResetSubmenu()
    {
        _activeTool = -1;
        HighlightTool(-1);
        SubmenuItems.Children.Clear();
        SubmenuRoot.Visibility = Visibility.Collapsed;
    }

    // ================= 悬停弹面板 =================
    // 悬停时长在「全局设置」里配（HoverDelayMs），0 = 关掉悬停弹出；移开 ~1/2 秒收起。
    // 按下/拖动期间不弹，避免拖动途中面板闪出来。

    private const int HoverCloseDelayMs = 450;

    private DispatcherTimer? _hoverOpenTimer;
    private DispatcherTimer? _hoverCloseTimer;

    private DispatcherTimer HoverTimer(int delayMs, Action onTick)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            onTick();
        };
        return t;
    }

    private void OnBubbleMouseEnter(object sender, MouseEventArgs e)
    {
        _hoverCloseTimer?.Stop();
        _hoverOpenTimer?.Stop();

        var delay = Math.Clamp(HoverDelayMs, 0, 10000);
        if (delay <= 0 || _pressed || _dragging || PanelHost.IsOpen)
        {
            return;
        }

        _hoverOpenTimer = HoverTimer(delay, () =>
        {
            // 计时期间可能已经按下去开始拖了，别弹
            if (!_pressed && !_dragging && !PanelHost.IsOpen)
            {
                OpenPanel();
            }
        });
        _hoverOpenTimer.Start();
    }

    private void OnBubbleMouseLeave(object sender, MouseEventArgs e)
    {
        _hoverOpenTimer?.Stop();

        if (!PanelHost.IsOpen)
        {
            return;
        }

        ScheduleHoverClose();
    }

    private void OnPanelMouseEnter(object sender, MouseEventArgs e)
        => _hoverCloseTimer?.Stop();

    private void OnPanelMouseLeave(object sender, MouseEventArgs e)
        => ScheduleHoverClose();

    private void ScheduleHoverClose()
    {
        _hoverCloseTimer?.Stop();
        _hoverCloseTimer = HoverTimer(HoverCloseDelayMs, () =>
        {
            // 等待期间又被打开（右键）就不抢：交给右键自己管
            if (PanelHost.IsOpen && !_pressed && !_dragging)
            {
                CloseMenu();
            }
        });
        _hoverCloseTimer.Start();
    }

    public void ClosePanel() => CloseMenu();

    /// <summary>把配置里当前的值记下来（自适应 / 固定分辨率、色深），二级列表展开时才画选中标记。</summary>
    public void SyncOptions(bool autoResolution, int width, int height, int depth,
        int scalePercent = 100, bool? remoteScaleSupported = null)
    {
        _autoResolution = autoResolution;
        _desktopWidth = width;
        _desktopHeight = height;
        _colorDepth = depth;
        // 缩放档位随连接配置回灌，新会话 / 重启后菜单里的选中标记才不会退回 100%。
        _scalePercent = scalePercent is 100 or 125 or 150 or 175 ? scalePercent : 100;
        // 本机控件不支持远端显示缩放时，二级列表里直接说明，免得反复点一个没反应的档位。
        _remoteScaleSupported = remoteScaleSupported;

        if (_activeTool >= 0 && Tools[_activeTool].Kind is ToolKind.Display or ToolKind.View)
        {
            OpenSubmenu(_activeTool);
        }
    }

    /// <summary>
    /// 面板底部原本有一行「手势提示 / 操作反馈」，现已整体去掉：悬停时不出现任何说明文字。
    /// 保留这个方法是为了不改动主窗口里那几处「分辨率、色深已生效」的调用点；
    /// 生效状态由面板里按钮的高亮和画面本身体现。
    /// </summary>
    public void Note(string text) { _ = text; }

    /// <summary>提示行已取消，保留空实现供主窗口在热键变更后调用。</summary>
    public void SetGestureHint(string? minimizeHotkey) { _ = minimizeHotkey; }

    // ================= 透明度 =================

    private double _transparency = UiState.DefaultBubbleOpacity;

    /// <summary>
    /// 参数是「透明程度」0 ~ 0.9：0 = 完全不透明，0.9 = 最透明。语义与 Android 版 ui.json 一致，
    /// 面板档位和全局设置滑杆共用同一份值。
    /// 用 Background 的 alpha 调透明度，而不是设 Window/Border 的 Opacity：
    /// 整块 Opacity 会把面板/圆点一起压暗，只改表面画刷的 alpha 才能做到「背景更透、内容还清楚」。
    /// </summary>
    public void SetOpacity(double transparency)
    {
        _transparency = UiState.ClampTransparency(transparency);
        ApplySurface();

        if (_activeTool >= 0 && Tools[_activeTool].Kind == ToolKind.Bubble)
        {
            OpenSubmenu(_activeTool);
        }
    }

    /// <summary>底色（主机卡片色）只改 RGB，透明度只改 A，两层叠起来才是最终表面。</summary>
    private void ApplySurface()
    {
        var alphaRatio = 1.0 - _transparency;
        var alpha = (byte)Math.Round(255 * alphaRatio);
        Bubble.Background = new SolidColorBrush(
            Color.FromArgb(alpha, _baseColor.R, _baseColor.G, _baseColor.B));

        // 当前显示的那颗白边更实更粗，一眼能看出点哪颗是现在这块屏
        var edgeBase = _isActive ? 0xE6 : 0x59;
        var edge = (byte)Math.Clamp(Math.Round(edgeBase * (alphaRatio / 0.5)), 0x1C, 0xFF);
        Bubble.BorderBrush = new SolidColorBrush(Color.FromArgb(edge, _borderColor.R, _borderColor.G, _borderColor.B));
        Bubble.BorderThickness = new Thickness(_isActive ? 2 : 1);
    }

    // ================= 菜单构建与分派 =================

    /// <summary>一级工具栏：一行一个线性图标 + 短文字，顺序与 Android 版一致。</summary>
    private void BuildToolbar()
    {
        for (var i = 0; i < Tools.Length; i++)
        {
            var index = i;
            var row = new Grid { Height = 42 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new Path
            {
                Data = Geometry.Parse(Tools[i].Icon),
                Stroke = new SolidColorBrush(Color.FromRgb(0x4B, 0x55, 0x63)),
                StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Stretch = Stretch.Uniform,
                Width = 20,
                Height = 20,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(icon, 0);
            row.Children.Add(icon);

            var label = new TextBlock
            {
                Text = Tools[i].Name,
                FontSize = 12.5,
                Foreground = MenuDark,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(label, 2);
            row.Children.Add(label);

            if (Tools[i].Kind == ToolKind.Keyboard)
            {
                _keyboardLabel = label;
            }

            var button = new Button
            {
                Style = (Style)FindResource("MenuTool"),
                Content = row,
            };

            // 置灰项：图标与文字都调淡，且完全不响应鼠标（连同悬停展开一起失效）
            if (DisabledTools.Contains(Tools[i].Kind))
            {
                var dim = new SolidColorBrush(Color.FromRgb(0xB6, 0xBC, 0xC6));
                icon.Stroke = dim;
                label.Foreground = dim;
                button.IsEnabled = false;
                button.Cursor = Cursors.Arrow;
                button.ToolTip = "远端缩放在连接时按主机配置下发，进入会话后不能再调整";
                ToolTipService.SetShowOnDisabled(button, true);
            }

            button.Click += (_, _) => OnToolClick(index);
            button.MouseEnter += (_, _) => OnToolHover(index);
            _toolButtons.Add(button);
            ToolbarItems.Children.Add(button);
        }
    }

    /// <summary>
    /// 鼠标划过一级图标就展开它的二级选项，不必先点一下。
    /// 键盘是「开 / 关」开关，没有二级列表；置灰项直接跳过。
    /// </summary>
    private void OnToolHover(int index)
    {
        if (DisabledTools.Contains(Tools[index].Kind))
        {
            return;
        }

        // 键盘没有二级列表，划过它时要把上一项的选中底色和列表一起收掉，
        // 否则鼠标停在键盘上，上一项的底色会一直赖着——看着像两项同时被选中。
        if (Tools[index].Kind == ToolKind.Keyboard)
        {
            CollapseSubmenuIfAny();
            return;
        }

        // 已经展开的就是它，不重复重建列表，避免鼠标在图标上抖动时闪
        if (_activeTool == index && SubmenuRoot.Visibility == Visibility.Visible)
        {
            return;
        }

        OpenSubmenu(index);
    }

    /// <summary>
    /// 置灰项（<c>IsEnabled=false</c>）收不到 MouseEnter，鼠标划过它并不会触发展开，
    /// 但上一项的选中底色同样该收掉。这里靠工具栏上的 MouseMove 补上这一段。
    /// </summary>
    private void OnToolbarMouseMove(object sender, MouseEventArgs e)
    {
        if (_activeTool < 0 || e.OriginalSource is not DependencyObject source)
        {
            return;
        }

        var button = FindButtonAncestor(source);
        var index = button is null ? -1 : _toolButtons.IndexOf(button);
        if (index < 0 || index == _activeTool)
        {
            return;
        }

        if (DisabledTools.Contains(Tools[index].Kind) || Tools[index].Kind == ToolKind.Keyboard)
        {
            CollapseSubmenuIfAny();
        }
    }

    private void CollapseSubmenuIfAny()
    {
        if (_activeTool >= 0)
        {
            ResetSubmenu();
        }
    }

    private static Button? FindButtonAncestor(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is Button button)
            {
                return button;
            }

            node = node is Visual or Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }

        return null;
    }

    /// <summary>「键盘」是单击开关，不展开二级；其余一级项在左侧展开对应选项列表。</summary>
    private void OnToolClick(int index)
    {
        if (Tools[index].Kind == ToolKind.Keyboard)
        {
            var next = !_keyboardVisible;
            SetKeyboardVisible(next);
            KeyboardToggleRequested?.Invoke(this, next);
            CloseMenu();
            return;
        }

        OpenSubmenu(index);
    }

    public void SetKeyboardVisible(bool visible)
    {
        _keyboardVisible = visible;
        if (_keyboardLabel is not null)
        {
            _keyboardLabel.Foreground = visible ? MenuAccent : MenuDark;
            _keyboardLabel.FontWeight = visible ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void HighlightTool(int index)
    {
        for (var i = 0; i < _toolButtons.Count; i++)
        {
            _toolButtons[i].Background = i == index ? MenuSelectedBg : Brushes.Transparent;
        }
    }

    private void OpenSubmenu(int index)
    {
        _activeTool = index;
        HighlightTool(index);
        SubmenuTitle.Text = Tools[index].Name;
        SubmenuItems.Children.Clear();

        switch (Tools[index].Kind)
        {
            case ToolKind.Display: FillDisplay(); break;
            case ToolKind.Window: FillWindow(); break;
            case ToolKind.View: FillView(); break;
            case ToolKind.Bubble: FillBubble(); break;
            case ToolKind.Session: FillSession(); break;
        }

        SubmenuRoot.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 一条二级选项：选中项 ● + 蓝色加粗，未选中 ○ + 深色。
    /// 圆点单独占一列固定宽度，文字从同一条竖线起排——不能把「● 」「○  」拼进
    /// 同一个 TextBlock，两种前缀的空格数与字形宽度不同，选中行会明显左右错位。
    /// </summary>
    private void AddItem(string text, bool selected, Action onClick)
    {
        var ink = selected ? MenuAccent : MenuDark;

        var mark = new TextBlock
        {
            Text = selected ? "●" : "○",
            Foreground = ink,
            FontSize = 12.5,
            Width = 18,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var caption = new TextBlock
        {
            Text = text,
            Foreground = ink,
            FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(mark, 0);
        Grid.SetColumn(caption, 1);
        row.Children.Add(mark);
        row.Children.Add(caption);

        var button = new Button { Style = (Style)FindResource("MenuItem"), Content = row };
        button.Click += (_, _) => RunAndClose(onClick);
        SubmenuItems.Children.Add(button);
    }

    /// <summary>二级列表里的说明行：不可点、浅灰，用来说明当前控件的能力边界。</summary>
    private void AddNote(string text)
    {
        var note = new TextBlock
        {
            Text = text,
            Foreground = MenuNote,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 208,
            Margin = new Thickness(18, 6, 8, 6),
        };

        SubmenuItems.Children.Add(note);
    }

    /// <summary>点选项应用并收起整套菜单，与 Android 版一致。</summary>
    private void RunAndClose(Action action)
    {
        CloseMenu();
        RefocusOwner();
        action();
    }

    private void FillDisplay()
    {
        foreach (var r in Resolutions)
        {
            var selected = r.Width == 0
                ? _autoResolution
                : !_autoResolution && _desktopWidth == r.Width && _desktopHeight == r.Height;
            var size = new Size(r.Width, r.Height);
            AddItem("分辨率 · " + r.Name, selected, () => ResolutionChosen?.Invoke(this, size));
        }

        foreach (var depth in new[] { 16, 24, 32 })
        {
            var selected = _colorDepth == depth;
            var value = depth;
            AddItem($"色深 · {value} 位", selected, () => ColorDepthChosen?.Invoke(this, value));
        }
    }

    private void FillWindow()
    {
        AddItem("全屏", false, InvokeFullscreen);
        AddItem("恢复 / 退出全屏", false, InvokeRestore);
        AddItem("最小化", false, () => MinimizeRequested?.Invoke(this, EventArgs.Empty));
    }

    private void FillView()
    {
        // 本机控件写不进 desktopScaleFactor 时，这几个档位点了不会有任何变化，
        // 先说明清楚再列档位，避免用户反复试。
        if (_remoteScaleSupported == false)
        {
            AddNote("本机远程桌面控件不支持远端缩放。要让远端内容变大，请在远端系统里调「显示 → 缩放」。");
        }

        foreach (var percent in ScaleSteps)
        {
            var value = percent;
            AddItem($"远程缩放 · {value}%", _scalePercent == value,
                () => ScaleChosen?.Invoke(this, value));
        }
    }

    private void FillBubble()
    {
        var current = (int)Math.Round(_transparency * 100);
        foreach (var step in OpacitySteps)
        {
            var value = step;
            // 用户要求：0% 只写「透明度 0%」，不再附加「（不透明）」注释
            AddItem($"透明度 {value}%", Math.Abs(current - value) <= 5, () =>
            {
                var t = UiState.ClampTransparency(value / 100.0);
                SetOpacity(t);
                OpacityChosen?.Invoke(this, t);
            });
        }
    }

    private void FillSession()
    {
        AddItem("重新连接", false, () => SessionActionChosen?.Invoke(this, BubbleSessionAction.Reconnect));
        AddItem("断开", false, () => SessionActionChosen?.Invoke(this, BubbleSessionAction.Disconnect));
    }

    /// <summary>主窗口应用缩放档位后回灌，二级列表里的选中标记才跟着走。</summary>
    public void SetScalePercent(int percent)
    {
        _scalePercent = percent;
        if (_activeTool >= 0 && Tools[_activeTool].Kind == ToolKind.View)
        {
            OpenSubmenu(_activeTool);
        }
    }

    /// <summary>
    /// 点完面板里的按钮把焦点还给主窗口：气泡是独立窗口，点一下焦点就跑到它身上，
    /// 这时按键盘是打不进远端会话的。
    /// </summary>
    private void RefocusOwner()
    {
        if (Owner is Window owner && !owner.IsActive)
        {
            owner.Activate();
        }
    }

    internal void InvokeFullscreen()
    {
        if (!_fullscreenEnabled)
        {
            return;
        }

        CloseMenu();
        RefocusOwner();
        FullscreenRequested?.Invoke(this, EventArgs.Empty);
    }

    internal void InvokeRestore()
    {
        if (!_restoreEnabled)
        {
            return;
        }

        CloseMenu();
        RefocusOwner();
        RestoreRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 只按当前模式记下两个动作的可用性：已全屏时「全屏」没意义，常态时「恢复」没意义。
    /// canFullscreen 还要带「这颗是当前显示的主机」——别的气泡上点全屏没意义。
    /// </summary>
    public void SetMode(bool fullscreen, bool maximized, bool canFullscreen)
    {
        _fullscreenEnabled = canFullscreen && !fullscreen;
        _restoreEnabled = fullscreen || maximized;

        if (_activeTool >= 0 && Tools[_activeTool].Kind == ToolKind.Window)
        {
            OpenSubmenu(_activeTool);
        }
    }

    // ================= 自检钩子 =================

    internal void TogglePanelForTest() => TogglePanel();

    internal (bool Fullscreen, bool Restore, bool Minimize) ActionStates =>
        (_fullscreenEnabled, _restoreEnabled, true);

    /// <summary>自检用：当前圆点填充色（#AARRGGBB）。</summary>
    internal string DotColorHex =>
        QualityDot.Fill is SolidColorBrush brush ? brush.Color.ToString() : "none";

    /// <summary>自检用：气泡表面色（含透明度 alpha），用来核对是不是主机卡片色。</summary>
    internal string SurfaceColorHex =>
        Bubble.Background is SolidColorBrush brush ? brush.Color.ToString() : "none";

    internal bool ActiveForTest => _isActive;

    /// <summary>自检用：气泡可贴区域（物理像素）。</summary>
    internal Rect ScreenBounds => _screenPx;

    /// <summary>自检用：气泡左上角（物理像素）。</summary>
    internal Rect PositionPx
    {
        get
        {
            TryGetPositionPx(out var leftPx, out var topPx);
            return new Rect(leftPx, topPx, Width * _dpiScale, Height * _dpiScale);
        }
    }
}
