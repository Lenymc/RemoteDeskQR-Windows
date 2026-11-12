using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace RemoteDesk.App.Views;

/// <summary>
/// 全屏时贴在屏幕右边的那颗半透明气泡：默认只是一颗带延时质量点的小半圆，
/// 每 10 秒展开成胶囊显示一次连接延迟，单击弹出显示设置面板，拖动可以换位置。
///
/// 为什么是一个独立窗口而不是主窗口里的元素：主窗口里内嵌的 RDP 控件是 HwndHost
/// 子窗口，会把同一窗口里的所有 WPF 内容盖住（空域问题）；独立顶层窗口才画得出来。
/// </summary>
public partial class FullscreenBubble : Window
{
    /// <summary>气泡直径（DIP）。露出屏幕的那一半是它的半径，直径 30 ≈ 1 厘米，露出约 0.4 厘米。</summary>
    private const double Diameter = 30;

    private const double Radius = Diameter / 2;

    /// <summary>展开成胶囊时的宽度（可见部分，不含被屏幕边缘裁掉的半径）。</summary>
    private const double PillWidth = 82;

    private const double PillHeight = 26;

    /// <summary>收起时窗口宽度 = 半径，形状再向右多伸出半径，正好被窗口边缘裁成半圆。</summary>
    private const double BubbleWidth = Radius;

    private readonly DispatcherTimer _latencyTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly DispatcherTimer _shrinkTimer = new() { Interval = TimeSpan.FromSeconds(4) };

    private Rect _screen = new(0, 0, 1920, 1080);
    private bool _onRight = true;
    private double _topRatio = 0.5;

    private bool _pill;
    private bool _dragging;
    private bool _moved;
    private Point _dragOrigin;
    private double _dragLeft;
    private double _dragTop;

    private int? _latencyMs;

    public FullscreenBubble()
    {
        InitializeComponent();

        _latencyTimer.Tick += async (_, _) => await RefreshLatencyAsync(showPill: true);
        _shrinkTimer.Tick += (_, _) => ShowPill(false);
    }

    /// <summary>测一次延迟，返回毫秒；拿不到返回 null（没连会话、探测失败）。</summary>
    public Func<Task<int?>>? LatencyProbe { get; set; }

    public event EventHandler? ExitModeRequested;

    /// <summary>面板里点了「最小化」：把主窗口收到任务栏，会话本身不断。</summary>
    public event EventHandler? MinimizeRequested;

    /// <summary>气泡不透明度被拖动（0.2 ~ 1.0），由主窗口负责记住。</summary>
    public event EventHandler<double>? OpacityChosen;

    /// <summary>选了固定分辨率（Width/Height 为 0 表示回到跟随窗口）。</summary>
    public event EventHandler<Size>? ResolutionChosen;

    public event EventHandler<int>? ColorDepthChosen;

    public bool OnRight => _onRight;

    public double TopRatio => _topRatio;

    public bool PanelOpen => PanelHost.IsOpen;

    public bool PillShowing => _pill;

    public string LatencyLabel => LatencyText.Text;

    // ================= 定位与形状 =================

    /// <summary>贴到给定屏幕区域（DIP 坐标）的右缘，竖直位置按比例还原。</summary>
    public void Place(Rect screen, bool onRight, double topRatio)
    {
        _screen = screen;
        _onRight = onRight;
        _topRatio = Math.Clamp(topRatio, 0.02, 0.98);
        Reposition();
    }

    private void Reposition()
    {
        Width = _pill ? PillWidth : BubbleWidth;
        Height = _pill ? PillHeight : Diameter;

        // 形状本身比窗口宽一个半径，多出来的那一截伸出窗口、被边缘裁掉，
        // 于是看着就是一个贴着屏幕边的半圆（或半胶囊）。
        Bubble.Width = Width + Radius;
        Bubble.Height = _pill ? PillHeight : Diameter;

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
        PillContent.Margin = _onRight
            ? new Thickness(0, 0, Radius, 0)
            : new Thickness(Radius, 0, 0, 0);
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

        _latencyTimer.Start();
        _ = RefreshLatencyAsync(showPill: true);
    }

    public void HideBubble()
    {
        _latencyTimer.Stop();
        _shrinkTimer.Stop();
        PanelHost.IsOpen = false;
        ShowPill(false);

        if (IsVisible)
        {
            Hide();
        }
    }

    // ================= 延迟 =================

    private void ShowPill(bool on)
    {
        _pill = on;
        _shrinkTimer.Stop();

        QualityDot.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        PillContent.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        Bubble.Height = on ? PillHeight : Diameter;
        Bubble.CornerRadius = new CornerRadius(on ? PillHeight / 2 : Radius);

        Reposition();

        if (on)
        {
            _shrinkTimer.Start();
        }
    }

    public async Task RefreshLatencyAsync(bool showPill)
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

        ApplyLatency(ms);

        // 测不到（没连会话 / 探测失败）就别展开成胶囊，安安静静躺着，免得每 10 秒弹一次空值
        if (showPill && ms is not null)
        {
            ShowPill(true);
        }
    }

    public void ApplyLatency(int? ms)
    {
        _latencyMs = ms;

        var color = ms switch
        {
            null => Color.FromRgb(0xC6, 0xCE, 0xDA),
            < 60 => Color.FromRgb(0x22, 0xC5, 0x5E),
            < 120 => Color.FromRgb(0xF5, 0x9E, 0x0B),
            _ => Color.FromRgb(0xEF, 0x44, 0x44)
        };

        var brush = new SolidColorBrush(color);
        QualityDot.Fill = brush;
        PillDot.Fill = brush;

        var text = ms is { } v ? $"{v} ms" : "— ";
        LatencyText.Text = text;
        PanelLatency.Text = ms is { } p ? $"延时 {p} ms" : "延时 —";

        var tip = ms is { } q
            ? $"延时 {q} ms（每 10 秒刷新）\n拖动可移动，单击打开显示设置"
            : "暂无会话/探测失败\n拖动可移动，单击打开显示设置";
        Bubble.ToolTip = tip;
    }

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
        Left = Math.Clamp(_dragLeft + dx, _screen.Left - Radius, _screen.Right - BubbleWidth);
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

    // ================= 不透明度 =================

    private double _surfaceOpacity = 0.5;
    private bool _syncingOpacity;

    /// <summary>
    /// 用 Background 的 alpha 调透明度，而不是设 Window/Border 的 Opacity：
    /// 整块 Opacity 会把里面的文字一起变淡，低透明度下延迟数字就看不清了。
    /// </summary>
    public void SetOpacity(double opacity)
    {
        _surfaceOpacity = Math.Clamp(opacity, 0.2, 1.0);

        var alpha = (byte)Math.Round(255 * _surfaceOpacity);
        Bubble.Background = new SolidColorBrush(Color.FromArgb(alpha, 0x10, 0x17, 0x1F));

        var edge = (byte)Math.Clamp(Math.Round(0x59 * (_surfaceOpacity / 0.5)), 0x1C, 0xFF);
        Bubble.BorderBrush = new SolidColorBrush(Color.FromArgb(edge, 0xFF, 0xFF, 0xFF));

        var percent = (int)Math.Round(_surfaceOpacity * 100);

        // 代码回写滑杆时不要再反过来触发一次事件
        _syncingOpacity = true;
        OpacitySlider.Value = percent;
        _syncingOpacity = false;

        OpacityValue.Text = $"{percent}%";
    }

    private void OnOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingOpacity || !IsLoaded)
        {
            return;
        }

        SetOpacity(e.NewValue / 100.0);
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
        MinimizeRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnExitModeClick(object sender, RoutedEventArgs e) => InvokeExitForTest();

    internal void InvokeExitForTest()
    {
        PanelHost.IsOpen = false;
        ExitModeRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>全屏与最大化的退出按钮文案不同，模式一变就同步一次。</summary>
    public void SetMode(bool fullscreen)
    {
        ExitModeText.Text = fullscreen ? "退出全屏" : "退出最大化";
    }

    // ================= 自检钩子 =================

    internal void ShowPillForTest(bool on) => ShowPill(on);

    internal void TogglePanelForTest() => TogglePanel();

    internal Rect ScreenBounds => _screen;
}
