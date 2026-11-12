using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace RemoteDesk.App.Views;

/// <summary>
/// 贴在界面右缘的那颗半透明小气泡：常态、最大化、全屏都显示，且形态一致——都是被边缘裁掉一半的半圆。
/// 单击弹出显示设置面板，拖动可以换位置；面板里固定三个按钮「全屏 / 恢复 / 最小化」。
/// 以前每 10 秒展开成胶囊刷一次延迟，太干扰视线，已去掉——延迟只在面板打开时测一次。
///
/// 为什么是一个独立窗口而不是主窗口里的元素：主窗口里内嵌的 RDP 控件是 HwndHost
/// 子窗口，会把同一窗口里的所有 WPF 内容盖住（空域问题）；独立顶层窗口才画得出来。
/// </summary>
public partial class FullscreenBubble : Window
{
    /// <summary>气泡直径（DIP）。露出屏幕的那一半是它的半径，直径 30 ≈ 1 厘米，露出约 0.4 厘米。</summary>
    private const double Diameter = 30;

    private const double Radius = Diameter / 2;

    /// <summary>收起时窗口宽度 = 半径，形状再向右多伸出半径，正好被窗口边缘裁成半圆。</summary>
    private const double BubbleWidth = Radius;

    private Rect _screen = new(0, 0, 1920, 1080);
    private bool _onRight = true;
    private double _topRatio = 0.5;

    private bool _dragging;
    private bool _moved;
    private Point _dragOrigin;
    private double _dragLeft;
    private double _dragTop;

    private int? _latencyMs;

    public FullscreenBubble()
    {
        InitializeComponent();
    }

    /// <summary>测一次延迟，返回毫秒；拿不到返回 null（没连会话、探测失败）。只在面板打开时用。</summary>
    public Func<Task<int?>>? LatencyProbe { get; set; }

    public event EventHandler? RestoreRequested;

    /// <summary>面板里点了「全屏」：进入全屏（铺满整块屏幕）。</summary>
    public event EventHandler? FullscreenRequested;

    /// <summary>面板里点了「最小化」：把主窗口收到任务栏，会话本身不断。</summary>
    public event EventHandler? MinimizeRequested;

    /// <summary>气泡透明度被拖动（传出的是 alpha 系数 0.1 ~ 1.0），由主窗口负责记住。</summary>
    public event EventHandler<double>? OpacityChosen;

    /// <summary>选了固定分辨率（Width/Height 为 0 表示回到跟随窗口）。</summary>
    public event EventHandler<Size>? ResolutionChosen;

    public event EventHandler<int>? ColorDepthChosen;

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

    private void Reposition()
    {
        Width = BubbleWidth;
        Height = Diameter;

        // 形状本身比窗口宽一个半径，多出来的那一截伸出窗口、被边缘裁掉，
        // 于是看着就是一个贴着边缘的半圆。
        Bubble.Width = Width + Radius;
        Bubble.Height = Diameter;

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

    /// <summary>面板上那行小字：单次探测值，和圆点的 30 秒平均值分开维护。</summary>
    private void ApplyLatencyText(int? ms)
    {
        _latencyMs = ms;
        PanelLatency.Text = ms is { } p ? $"延时 {p} ms" : "延时 —";
    }

    /// <summary>圆点颜色 + 面板小字一起设（圆点用 10 秒一次、三次平均后的值）。</summary>
    public void ApplyLatency(int? ms)
    {
        ApplyLatencyText(ms);
        ApplyLatencyDot(ms);
    }

    /// <summary>只改圆点颜色：主窗口按「10s 一测、取 3 次平均、每 30s 刷一次」驱动它。</summary>
    public void ApplyLatencyDot(int? ms) => QualityDot.Fill = new SolidColorBrush(LatencyColor(ms));

    /// <summary>
    /// 圆点颜色就是延迟分级：&lt;150ms 浅绿、150~300ms 橙、300ms 以上红；
    /// 测不到（未连接 / 探测失败）保持中性灰，不要用红色吓人。
    /// </summary>
    private static Color LatencyColor(int? ms) => ms switch
    {
        null => Color.FromRgb(0xC6, 0xCE, 0xDA),
        < 150 => Color.FromRgb(0x4A, 0xDE, 0x80),
        <= 300 => Color.FromRgb(0xFB, 0x92, 0x3C),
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
        _dragging = true;
        _moved = false;
        _dragOrigin = CursorInDip();
        _dragLeft = Left;
        _dragTop = Top;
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

        _moved = true;
        Left = Math.Clamp(_dragLeft + dx, _screen.Left - Radius, _screen.Right - Width);
        Top = Math.Clamp(_dragTop + dy, _screen.Top, Math.Max(_screen.Top, _screen.Bottom - Height));
    }

    private void OnBubbleMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        Bubble.ReleaseMouseCapture();
        e.Handled = true;

        if (!_moved)
        {
            TogglePanel();
            return;
        }

        // 松手后吸回最近的一条边，并把竖直位置记成比例，下次全屏还在原地
        _onRight = Left + Width / 2 >= _screen.Left + _screen.Width / 2;
        _topRatio = Math.Clamp(
            (Top + Height / 2 - _screen.Top) / Math.Max(1, _screen.Height), 0.02, 0.98);
        Reposition();
    }

    // ================= 设置面板 =================

    private void TogglePanel()
    {
        if (PanelHost.IsOpen)
        {
            PanelHost.IsOpen = false;
            return;
        }

        PanelHost.Placement = _onRight ? PlacementMode.Left : PlacementMode.Right;
        PanelHost.HorizontalOffset = _onRight ? -6 : 6;
        PanelHost.VerticalOffset = 0;
        PanelLatency.Text = _latencyMs is { } ms ? $"延时 {ms} ms" : "延时 —";
        PanelHost.IsOpen = true;

        // 面板里那行延迟按需测一次就够，不再挂 10 秒定时器
        _ = RefreshLatencyAsync();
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

    public void Note(string text) => PanelHint.Text = text;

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

        var alpha = (byte)Math.Round(255 * _surfaceOpacity);
        Bubble.Background = new SolidColorBrush(Color.FromArgb(alpha, 0x10, 0x17, 0x1F));

        var edge = (byte)Math.Clamp(Math.Round(0x59 * (_surfaceOpacity / 0.5)), 0x1C, 0xFF);
        Bubble.BorderBrush = new SolidColorBrush(Color.FromArgb(edge, 0xFF, 0xFF, 0xFF));

        var transparency = (int)Math.Round((1 - _surfaceOpacity) * 100);

        // 代码回写滑杆时不要再反过来触发一次事件
        _syncingOpacity = true;
        OpacitySlider.Value = transparency;
        _syncingOpacity = false;

        OpacityValue.Text = $"{transparency}%";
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
    /// </summary>
    public void SetMode(bool fullscreen, bool maximized, bool hasSession)
    {
        FullscreenAction.IsEnabled = hasSession && !fullscreen;
        RestoreAction.IsEnabled = fullscreen || maximized;
    }

    // ================= 自检钩子 =================

    internal void TogglePanelForTest() => TogglePanel();

    internal (bool Fullscreen, bool Restore, bool Minimize) ActionStates =>
        (FullscreenAction.IsEnabled, RestoreAction.IsEnabled, MinimizeAction.IsEnabled);

    /// <summary>自检用：当前圆点填充色（#AARRGGBB）。</summary>
    internal string DotColorHex =>
        QualityDot.Fill is SolidColorBrush brush ? brush.Color.ToString() : "none";

    internal Rect ScreenBounds => _screen;
}
