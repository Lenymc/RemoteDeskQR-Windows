using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace RemoteDesk.App.Views;

/// <summary>
/// 贴在界面右缘的那颗半透明小气泡：常态、最大化、全屏都显示，且形态一致——都是被边缘裁掉一半的半圆。
/// 一个已连接的会话一颗气泡，竖着排在右缘，颜色取自这台主机在首页卡片上的颜色。
/// 手势：单击 / 双击 / 右键各绑定一个可配置动作（全局设置里选），按住拖动换位置。
/// 面板里固定三个按钮「全屏 / 恢复 / 最小化」。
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

    private Rect _screen = new(0, 0, 1920, 1080);
    private bool _onRight = true;
    private double _topRatio = 0.5;

    private bool _dragging;
    private bool _moved;
    private Point _dragOrigin;
    private double _dragLeft;
    private double _dragTop;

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

        _gestureTrace.Append($"{stage}{Top:0} ");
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

    public FullscreenBubble()
    {
        InitializeComponent();
        PanelHost.Closed += (_, _) => _panelClosedAt = Environment.TickCount64;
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

    /// <summary>气泡透明度被拖动（传出的是 alpha 系数 0.1 ~ 1.0），由主窗口负责记住。</summary>
    public event EventHandler<double>? OpacityChosen;

    /// <summary>选了固定分辨率（Width/Height 为 0 表示回到跟随窗口）。</summary>
    public event EventHandler<Size>? ResolutionChosen;

    public event EventHandler<int>? ColorDepthChosen;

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

    /// <summary>
    /// 贴到给定区域（DIP 坐标）的右缘，竖直位置按比例还原。
    /// 形态与最大化/全屏完全一致：始终是被边缘裁掉一半的半圆。
    /// </summary>
    public void Place(Rect screen, bool onRight, double topRatio)
    {
        _screen = screen;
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

        var centerY = _screen.Top + _topRatio * _screen.Height;
        Top = Math.Clamp(centerY - Height / 2, _screen.Top, Math.Max(_screen.Top, _screen.Bottom - Height));

        Left = _onRight ? _screen.Right - Width : _screen.Left;

        ApplyShapeForSide();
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
    /// 绑到一台主机：面板标题用主机名，气泡底色用这台主机在首页九宫格上的卡片色，
    /// 这样右侧一串气泡一眼就能和首页贴片对上号。
    /// 不设 ToolTip：悬停时不再弹出那行白色说明文字。
    /// </summary>
    public void SetHost(string title, string colorHex)
    {
        HostTitle = title;
        PanelTitle.Text = title;
        SetBaseColor(ParseHex(colorHex, _baseColor));
    }

    public string HostTitle { get; private set; } = string.Empty;

    /// <summary>诊断用：可见性、置顶与当前位置（DIP），供主窗口写进落盘日志远程取证。</summary>
    internal string StateForDiagnostics =>
        $"visible={IsVisible} topmost={Topmost} at=({Left:0},{Top:0}) {ActualWidth:0}x{ActualHeight:0}";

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

    }

    public void HideBubble()
    {
        PanelHost.IsOpen = false;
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

    /// <summary>当前鼠标位置，换算成和 Window.Left/Top 同一套 DIP 坐标。</summary>
    private Point CursorInDip()
    {
        if (!GetCursorPos(out var p))
        {
            return new Point(Left, Top);
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        return new Point(p.X / dpi.DpiScaleX, p.Y / dpi.DpiScaleY);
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
                PanelHost.IsOpen = false;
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
        _dragOrigin = CursorInDip();
        _dragLeft = Left;
        _dragTop = Top;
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
        var now = CursorInDip();
        var dx = now.X - _dragOrigin.X;
        var dy = now.Y - _dragOrigin.Y;

        if (!_moved && Math.Abs(dx) + Math.Abs(dy) < 4)
        {
            return;
        }

        // 位移超过 4px 才算「拖动」，抬手时就不再当单击去最小化
        _moved = true;

        Left = Math.Clamp(_dragLeft + dx, _screen.Left - Radius, _screen.Right - Width);
        Top = Math.Clamp(_dragTop + dy, _screen.Top, Math.Max(_screen.Top, _screen.Bottom - Height));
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
        _onRight = Left + Width / 2 >= _screen.Left + _screen.Width / 2;
        _topRatio = Math.Clamp(
            (Top + Height / 2 - _screen.Top) / Math.Max(1, _screen.Height), 0.02, 0.98);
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
            PanelHost.IsOpen = false;
            return;
        }

        OpenPanel();
    }

    /// <summary>弹出功能面板（右键与悬停共用），不切换当前会话。</summary>
    private void OpenPanel()
    {
        PanelHost.Placement = _onRight ? PlacementMode.Left : PlacementMode.Right;
        PanelHost.HorizontalOffset = _onRight ? -6 : 6;
        PanelHost.VerticalOffset = 0;
        PanelLatency.Text = _latencyMs is { } ms ? $"建链 {ms} ms" : "建链 —";
        _panelClosedAt = 0;
        PanelHost.IsOpen = true;

        // 已经有值（30 秒一轮的平均）就直接用，保证面板上的数字和圆点颜色同源；
        // 只有还没测过（刚连上就打开面板）才临时测一次
        if (_latencyMs is null)
        {
            _ = RefreshLatencyAsync();
        }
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
                PanelHost.IsOpen = false;
            }
        });
        _hoverCloseTimer.Start();
    }

    public void ClosePanel() => PanelHost.IsOpen = false;

    /// <summary>把配置里当前的值标到面板上（自适应 / 固定分辨率、色深）。</summary>
    public void SyncOptions(bool autoResolution, int width, int height, int depth)
    {
        var selected = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB));
        var normal = new SolidColorBrush(Color.FromRgb(0x2E, 0x36, 0x46));
        var selectedFg = Brushes.White;
        var normalFg = new SolidColorBrush(Color.FromRgb(0xC9, 0xD1, 0xDC));

        void Mark(Button chip, bool on)
        {
            chip.Background = on ? selected : normal;
            chip.Foreground = on ? selectedFg : normalFg;
        }

        Mark(ChipAuto, autoResolution);
        Mark(Chip720, !autoResolution && width == 1280 && height == 720);
        Mark(Chip900, !autoResolution && width == 1600 && height == 900);
        Mark(Chip1080, !autoResolution && width == 1920 && height == 1080);

        Mark(ChipDepth16, depth == 16);
        Mark(ChipDepth24, depth == 24);
        Mark(ChipDepth32, depth == 32);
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

    private double _surfaceOpacity = 0.5;
    private bool _syncingOpacity;

    /// <summary>
    /// 面板上给用户看的是「透明度」（0% 全不透明 ~ 90% 几乎看不见），内部存的仍是
    /// alpha 系数 _surfaceOpacity = 1 - 透明度。
    /// 用 Background 的 alpha 调透明度，而不是设 Window/Border 的 Opacity：
    /// 整块 Opacity 会把面板/圆点一起压暗，只改表面画刷的 alpha 才能做到「背景更透、内容还清楚」。
    /// </summary>
    public void SetOpacity(double opacity)
    {
        _surfaceOpacity = Math.Clamp(opacity, 0.1, 1.0);
        ApplySurface();

        var transparency = (int)Math.Round((1 - _surfaceOpacity) * 100);

        // 代码回写滑杆时不要再反过来触发一次事件
        _syncingOpacity = true;
        OpacitySlider.Value = transparency;
        _syncingOpacity = false;

        OpacityValue.Text = $"{transparency}%";
    }

    /// <summary>底色（主机卡片色）只改 RGB，透明度只改 A，两层叠起来才是最终表面。</summary>
    private void ApplySurface()
    {
        var alpha = (byte)Math.Round(255 * _surfaceOpacity);
        Bubble.Background = new SolidColorBrush(
            Color.FromArgb(alpha, _baseColor.R, _baseColor.G, _baseColor.B));

        // 当前显示的那颗白边更实更粗，一眼能看出点哪颗是现在这块屏
        var edgeBase = _isActive ? 0xE6 : 0x59;
        var edge = (byte)Math.Clamp(Math.Round(edgeBase * (_surfaceOpacity / 0.5)), 0x1C, 0xFF);
        Bubble.BorderBrush = new SolidColorBrush(Color.FromArgb(edge, _borderColor.R, _borderColor.G, _borderColor.B));
        Bubble.BorderThickness = new Thickness(_isActive ? 2 : 1);
    }

    private void OnOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingOpacity || !IsLoaded)
        {
            return;
        }

        SetOpacity(1 - e.NewValue / 100.0);
        OpacityChosen?.Invoke(this, _surfaceOpacity);
    }

    private void OnResolutionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag })
        {
            return;
        }

        var parts = tag.Split('x');
        var size = new Size(int.Parse(parts[0]), int.Parse(parts[1]));
        ResolutionChosen?.Invoke(this, size);
    }

    private void OnDepthClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var depth))
        {
            ColorDepthChosen?.Invoke(this, depth);
        }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
    {
        PanelHost.IsOpen = false;
        RefocusOwner();
        MinimizeRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnFullscreenClick(object sender, RoutedEventArgs e) => InvokeFullscreen();

    private void OnRestoreClick(object sender, RoutedEventArgs e) => InvokeRestore();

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
        if (!FullscreenAction.IsEnabled)
        {
            return;
        }

        PanelHost.IsOpen = false;
        RefocusOwner();
        FullscreenRequested?.Invoke(this, EventArgs.Empty);
    }

    internal void InvokeRestore()
    {
        if (!RestoreAction.IsEnabled)
        {
            return;
        }

        PanelHost.IsOpen = false;
        RefocusOwner();
        RestoreRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 三个按钮的位置固定不变，只按当前模式改可用性：
    /// 已全屏时「全屏」没意义，常态时「恢复」没意义。
    /// canFullscreen 还要带「这颗是当前显示的主机」——别的气泡上点全屏没意义。
    /// </summary>
    public void SetMode(bool fullscreen, bool maximized, bool canFullscreen)
    {
        FullscreenAction.IsEnabled = canFullscreen && !fullscreen;
        RestoreAction.IsEnabled = fullscreen || maximized;
    }

    // ================= 自检钩子 =================

    internal void TogglePanelForTest() => TogglePanel();

    internal (bool Fullscreen, bool Restore, bool Minimize) ActionStates =>
        (FullscreenAction.IsEnabled, RestoreAction.IsEnabled, MinimizeAction.IsEnabled);

    /// <summary>自检用：当前圆点填充色（#AARRGGBB）。</summary>
    internal string DotColorHex =>
        QualityDot.Fill is SolidColorBrush brush ? brush.Color.ToString() : "none";

    /// <summary>自检用：气泡表面色（含透明度 alpha），用来核对是不是主机卡片色。</summary>
    internal string SurfaceColorHex =>
        Bubble.Background is SolidColorBrush brush ? brush.Color.ToString() : "none";

    internal bool ActiveForTest => _isActive;

    internal Rect ScreenBounds => _screen;
}
