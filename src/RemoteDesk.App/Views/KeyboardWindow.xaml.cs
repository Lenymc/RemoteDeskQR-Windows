using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace RemoteDesk.App.Views;

/// <summary>
/// 悬浮在远程画面之上的屏幕键盘：一个独立顶层窗口，内容就是 <see cref="OnScreenKeyboard"/>。
///
/// 为什么要独立窗口：会话画面由 WindowsFormsHost 承载，那是原生子窗口，永远绘制在
/// WPF 内容之上，主窗口里任何覆盖层都会被完全遮住（airspace issue，Panel.ZIndex 无效）。
/// 顶层窗口走的是另一套 z 序规则，因此能正常浮在画面上——气泡用的也是同一个办法。
///
/// 之所以不设 Topmost：本窗口以主窗口为 Owner，owned window 天然位于 owner 之上，
/// 主窗口被别的程序挡住时键盘也跟着被挡住，符合直觉。设成 Topmost 反而会压在别人窗口上。
///
/// 位置与尺寸全部由 <see cref="SyncBounds"/> 用物理像素的 SetWindowPos 算出来，
/// 绕开 WPF 的 DIP 与多显示器缩放换算；主窗口移动 / 改尺寸 / 全屏 / 换屏都会重新对齐。
///
/// 三种手势各有归属：
///   顶部把手条 —— 整体移动（四向箭头），位置记在 <see cref="LeftValue"/> / <see cref="TopValue"/>；
///   把手中间细条 —— 改高度（上下箭头），记在 <see cref="HeightValue"/>；
///   左右两侧窄带 —— 改宽度（左右箭头），记在 <see cref="WidthValue"/>。
/// 没被用户动过的位置就以「水平居中 + 贴客户区底边」为默认，宽度默认铺满整幅画面。
/// </summary>
public partial class KeyboardWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExNoActivate = 0x08000000;

    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNoTopmost = new(-2);

    private Window? _anchor;
    private bool _wantVisible;
    private bool _syncing;

    // 宽度：0 = 铺满客户区宽度（默认），否则是用户拖出来的 DIP 宽。
    private double _widthDip;

    // 位置：null = 没被用户动过，按「居中 + 贴底」算。
    private double? _leftDip;
    private double? _topDip;

    // 上一次同步后的实际几何（DIP），拖动时以它为基准，避免累积误差。
    private double _lastLeft;
    private double _lastTop;
    private double _lastWidth;
    private double _lastHeight;
    private double _lastClientWidth;
    private double _lastClientHeight;

    private bool _resizingWidth;
    private bool _resizeFromLeft;
    private double _resizeStartX;
    private double _resizeStartLeft;
    private double _resizeStartWidth;

    public KeyboardWindow()
    {
        InitializeComponent();

        // 点键盘时不要把自己的窗口激活走：焦点留在内嵌控件上，本机实体键盘才不会突然失效
        SourceInitialized += OnSourceInitialized;

        Keyboard.HeightChanged += (_, _) =>
        {
            SyncBounds();
            HeightChanged?.Invoke(this, EventArgs.Empty);
        };

        // 顶部把手拖动：键盘只发位移，挪窗口是这里的事（只有它知道远程画面的边界）
        Keyboard.Moved += MoveBy;
        Keyboard.PositionChanged += (_, _) =>
        {
            _leftDip = _lastLeft;
            _topDip = _lastTop;
            LayoutChanged?.Invoke(this, EventArgs.Empty);
        };

        // 拖动把手时 Height 是逐帧变化的（松手才触发 HeightChanged），
        // 这里跟着 Height 的每一次变化同步窗口尺寸，键盘才会跟手长高。
        DependencyPropertyDescriptor
            .FromProperty(HeightProperty, typeof(FrameworkElement))
            .AddValueChanged(Keyboard, (_, _) => SyncBounds());
    }

    /// <summary>键盘高度（DIP），由主窗口读写并持久化。</summary>
    public double HeightValue
    {
        get => Keyboard.HeightValue;
        set => Keyboard.HeightValue = value;
    }

    /// <summary>键盘宽度（DIP）。0 表示铺满远程桌面宽度，也是默认值。</summary>
    public double WidthValue
    {
        get => _widthDip;
        set
        {
            _widthDip = Math.Max(0, value);
            SyncBounds();
        }
    }

    /// <summary>左边距（DIP，相对远程画面）。null 表示没动过，按居中算。</summary>
    public double? LeftValue
    {
        get => _leftDip;
        set
        {
            _leftDip = value;
            SyncBounds();
        }
    }

    /// <summary>上边距（DIP，相对远程画面）。null 表示没动过，按贴底算。</summary>
    public double? TopValue
    {
        get => _topDip;
        set
        {
            _topDip = value;
            SyncBounds();
        }
    }

    /// <summary>普通键点按（扫描码 + 是否扩展键），由主窗口接到当前会话上。</summary>
    public Action<int, bool>? Tapped
    {
        get => Keyboard.Tapped;
        set => Keyboard.Tapped = value;
    }

    /// <summary>修饰键按下 / 松开。</summary>
    public Action<int, bool, bool>? Held
    {
        get => Keyboard.Held;
        set => Keyboard.Held = value;
    }

    /// <summary>拖动改高结束（松手时触发），供上层持久化。</summary>
    public event EventHandler? HeightChanged;

    /// <summary>拖动改宽或移动结束（松手时触发），供上层持久化宽度与位置。</summary>
    public event EventHandler? LayoutChanged;

    /// <summary>
    /// 挂到主窗口上：建立 owner 关系并跟随它的位置、尺寸、状态与 DPI 变化。
    /// 只调用一次。
    /// </summary>
    public void AttachTo(Window anchor)
    {
        _anchor = anchor;
        Owner = anchor;
        Keyboard.AvailableHeight = () => anchor.ActualHeight;

        anchor.LocationChanged += (_, _) => SyncBounds();
        anchor.SizeChanged += (_, _) => SyncBounds();
        anchor.StateChanged += OnAnchorStateChanged;
        anchor.DpiChanged += (_, _) => SyncBounds();
        anchor.Closed += (_, _) => Close();
    }

    /// <summary>展开键盘。主窗口已最小化时先不显示，恢复时由 StateChanged 补上。</summary>
    public void ShowKeyboard()
    {
        _wantVisible = true;

        if (_anchor?.WindowState == WindowState.Minimized)
        {
            return;
        }

        if (!IsVisible)
        {
            Show();
        }

        SyncBounds();
    }

    /// <summary>收起键盘。收起时把还按着的修饰键全部松开，避免远端一直保持 Ctrl/Shift 按下。</summary>
    public void HideKeyboard()
    {
        _wantVisible = false;
        Keyboard.ReleaseAllModifiers();
        Hide();
    }

    /// <summary>按主窗口客户区重新对齐（全屏切换、会话页切换后需要显式调一次）。</summary>
    public void SyncBounds()
    {
        if (_syncing || _anchor is null || !_wantVisible)
        {
            return;
        }

        var self = new WindowInteropHelper(this).Handle;
        var anchor = new WindowInteropHelper(_anchor).Handle;
        if (self == IntPtr.Zero || anchor == IntPtr.Zero)
        {
            return;
        }

        if (!GetClientRect(anchor, out var client))
        {
            return;
        }

        var origin = default(NativePoint);
        if (!ClientToScreen(anchor, ref origin))
        {
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(_anchor);
        var clientWidth = (client.Right - client.Left) / dpi.DpiScaleX;
        var clientHeight = (client.Bottom - client.Top) / dpi.DpiScaleY;

        // 键盘比主窗口还高时收一收，避免顶到标题栏外
        var maxHeight = Math.Max(
            OnScreenKeyboard.MinKeyboardHeight + 40, _anchor.ActualHeight * 0.72);
        var height = Math.Clamp(Keyboard.HeightValue, OnScreenKeyboard.MinKeyboardHeight, maxHeight);

        // 宽度：默认铺满整幅画面，但绝不允许超出（换到更小的屏幕 / 缩小主窗口时收回来）。
        // 画面本身比最小宽度还窄时以画面为准，否则会把键盘顶到画面外。
        var width = _widthDip <= 0 || clientWidth <= OnScreenKeyboard.MinKeyboardWidth
            ? clientWidth
            : Math.Clamp(_widthDip, OnScreenKeyboard.MinKeyboardWidth, clientWidth);
        if (_widthDip > clientWidth)
        {
            _widthDip = clientWidth;
        }

        // 位置：没动过就居中贴底；动过就夹在画面内，保证整块键盘都看得见
        var left = Math.Clamp(
            _leftDip ?? (clientWidth - width) / 2, 0, Math.Max(0, clientWidth - width));
        var top = Math.Clamp(
            _topDip ?? clientHeight - height, 0, Math.Max(0, clientHeight - height));

        _syncing = true;
        try
        {
            if (Math.Abs(height - Keyboard.HeightValue) > 0.5)
            {
                Keyboard.HeightValue = height;
            }

            _lastLeft = left;
            _lastTop = top;
            _lastWidth = width;
            _lastHeight = height;
            _lastClientWidth = clientWidth;
            _lastClientHeight = clientHeight;

            // z 序跟着主窗口走：全屏时主窗口是 Topmost，键盘也抬到 Topmost；
            // 主窗口不是 Topmost 时退回普通窗口，免得压到别人的程序上面。
            SetWindowPos(
                self,
                _anchor.Topmost ? HwndTopmost : HwndNoTopmost,
                origin.X + (int)Math.Round(left * dpi.DpiScaleX),
                origin.Y + (int)Math.Round(top * dpi.DpiScaleY),
                Math.Max(1, (int)Math.Round(width * dpi.DpiScaleX)),
                Math.Max(1, (int)Math.Round(height * dpi.DpiScaleY)),
                SwpNoActivate | SwpShowWindow);
        }
        finally
        {
            _syncing = false;
        }
    }

    // ==================== 拖动改宽度 ====================

    private void OnWidthGripDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        _resizingWidth = true;
        _resizeFromLeft = ReferenceEquals(sender, LeftGrip);
        _resizeStartX = ScreenDip(e).X;
        _resizeStartLeft = _lastLeft;
        _resizeStartWidth = _lastWidth;

        ((UIElement)sender).CaptureMouse();
        e.Handled = true;
    }

    private void OnWidthGripMove(object sender, MouseEventArgs e)
    {
        if (!_resizingWidth)
        {
            return;
        }

        var dx = ScreenDip(e).X - _resizeStartX;
        var right = _resizeStartLeft + _resizeStartWidth;

        double left;
        double width;

        if (_resizeFromLeft)
        {
            // 拖左边：右边界钉住，左边界跟着鼠标走
            left = Math.Clamp(
                _resizeStartLeft + dx, 0, Math.Max(0, right - OnScreenKeyboard.MinKeyboardWidth));
            width = right - left;
        }
        else
        {
            // 拖右边：左边界钉住
            left = _resizeStartLeft;
            width = Math.Clamp(
                _resizeStartWidth + dx,
                OnScreenKeyboard.MinKeyboardWidth,
                Math.Max(OnScreenKeyboard.MinKeyboardWidth, _lastClientWidth - left));
        }

        _widthDip = width;
        _leftDip = left;
        SyncBounds();
    }

    private void OnWidthGripUp(object sender, MouseButtonEventArgs e) => EndWidthDrag();

    private void OnWidthGripUp(object sender, MouseEventArgs e) => EndWidthDrag();

    private void EndWidthDrag()
    {
        if (!_resizingWidth)
        {
            return;
        }

        _resizingWidth = false;
        LeftGrip.ReleaseMouseCapture();
        RightGrip.ReleaseMouseCapture();

        // 落盘用夹过界的实际值；拖到几乎铺满就回到「跟随画面宽度」的自动模式
        _widthDip = _lastWidth >= _lastClientWidth - 2 ? 0 : _lastWidth;
        _leftDip = _lastLeft;
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    // ==================== 整体移动 ====================

    /// <summary>顶部把手拖动时，键盘逐帧发位移过来，这里挪窗口并在画面内夹住。</summary>
    private void MoveBy(double dx, double dy)
    {
        if (_anchor is null)
        {
            return;
        }

        _leftDip = Math.Clamp(
            _lastLeft + dx, 0, Math.Max(0, _lastClientWidth - _lastWidth));
        _topDip = Math.Clamp(
            _lastTop + dy, 0, Math.Max(0, _lastClientHeight - _lastHeight));
        SyncBounds();
    }

    private Point ScreenDip(MouseEventArgs e)
    {
        var point = PointToScreen(e.GetPosition(this));
        var dpi = VisualTreeHelper.GetDpi(this);
        return new Point(point.X / dpi.DpiScaleX, point.Y / dpi.DpiScaleY);
    }

    private void OnAnchorStateChanged(object? sender, EventArgs e)
    {
        if (_anchor is null)
        {
            return;
        }

        if (_anchor.WindowState == WindowState.Minimized)
        {
            base.Hide();
            return;
        }

        if (_wantVisible && !IsVisible)
        {
            base.Show();
            SyncBounds();
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLong(handle, GwlExStyle);
        SetWindowLong(handle, GwlExStyle, style | WsExNoActivate);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out NativeRect lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(IntPtr hWnd, ref NativePoint lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
