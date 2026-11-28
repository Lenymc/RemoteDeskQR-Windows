using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace RemoteDesk.App.Views;

/// <summary>
/// 屏幕键盘本体，按 Android 版 <c>OnScreenKeyboard</c> 一一对应移植：
/// 六行 ThinkPad 紧凑键位、每行按实际比例分配键宽、修饰键保持按下、
/// 顶部把手拖动改高度、整块键盘可拖动换位置（宽度由宿主窗口的左右边缘决定）。
///
/// 按键不走本地输入，而是把扫描码交给 <see cref="Tapped"/> / <see cref="Held"/>，
/// 由会话层直接注入远端（对齐 Android 的 <c>RdpInputDispatcher.postKey</c>）。
///
/// 本控件由 <see cref="KeyboardWindow"/> 装进一个独立顶层窗口里悬浮在画面上。
/// 不能直接放进会话页：画面由 WindowsFormsHost 承载，那是原生窗口，永远盖在 WPF 内容之上。
/// </summary>
public partial class OnScreenKeyboard : UserControl
{
    /// <summary>默认高度（DIP）。Android 是 244dp，桌面窗口更宽，键面留到 262 更舒展。</summary>
    public const double DefaultHeight = 262;

    /// <summary>最小高度。再矮双标注键面会挤在一起。</summary>
    public const double MinKeyboardHeight = 220;

    /// <summary>最小宽度（DIP）。再窄功能键那 17 个键的标签就装不下了。</summary>
    public const double MinKeyboardWidth = 520;

    /// <summary>键面字号开始收缩的宽度（DIP）。比这宽就按原始字号排。</summary>
    private const double FontShrinkWidth = 760;

    private const double MainFontSize = 10.8;
    private const double SubFontSize = 7.0;

    private static readonly Brush KeyBackground = Frozen("#F8F9FC");
    private static readonly Brush KeyBorder = Frozen("#B6C3D6");
    private static readonly Brush KeyPressed = Frozen("#DCE6FA");
    private static readonly Brush KeyHeld = Frozen("#2F6BFF");
    private static readonly Brush TextDark = Frozen("#2C3444");
    private static readonly Brush TextOnHeld = Frozen("#FFFFFF");
    private static readonly Brush SubLabelBrush = Frozen("#2F6BFF");
    private static readonly Brush GripIdle = Frozen("#B6C3D6");
    private static readonly Brush GripActive = Frozen("#2F6BFF");

    /// <summary>
    /// 键位表：Label 里 <c>\n</c> 表示上下双标注（符号在上、字符在下），
    /// <c>|</c> 表示主标签 + 蓝色小副标签（功能键的 Fn 功能）。
    /// 扫描码与 Android 的 <c>RemoteView.scancode</c> 一致，bit 用 Extended 表示。
    /// </summary>
    private static readonly KeyDef[][] Layout =
    {
        new KeyDef[]
        {
            new("Esc|FnLk", 0x01, false, 0.882), new("F1|Mute", 0x3B, false, 0.882),
            new("F2|Vol-", 0x3C, false, 0.882), new("F3|Vol+", 0x3D, false, 0.882),
            new("F4|Mic", 0x3E, false, 0.882), new("F5|Dim", 0x3F, false, 0.882),
            new("F6|Bright", 0x40, false, 0.882), new("F7|Disp", 0x41, false, 0.882),
            new("F8|WiFi", 0x42, false, 0.882), new("F9|Prev", 0x43, false, 0.882),
            new("F10|Play", 0x44, false, 0.882), new("F11|Next", 0x57, false, 0.882),
            new("F12|Menu", 0x58, false, 0.882), new("Insert|PrtSc", 0x52, true, 0.882),
            new("Delete|SysRq", 0x53, true, 0.882), new("Home|ScrLk", 0x47, true, 0.882),
            new("End|Break", 0x4F, true, 0.882)
        },
        new KeyDef[]
        {
            new("~\n`", 0x29, false, 1), new("!\n1", 0x02, false, 1), new("@\n2", 0x03, false, 1),
            new("#\n3", 0x04, false, 1), new("$\n4", 0x05, false, 1), new("%\n5", 0x06, false, 1),
            new("^\n6", 0x07, false, 1), new("&\n7", 0x08, false, 1), new("*\n8", 0x09, false, 1),
            new("(\n9", 0x0A, false, 1), new(")\n0", 0x0B, false, 1), new("_\n-", 0x0C, false, 1),
            new("+\n=", 0x0D, false, 1), new("Backspace", 0x0E, false, 2)
        },
        new KeyDef[]
        {
            new("Tab", 0x0F, false, 1.5), new("Q", 0x10, false, 1), new("W", 0x11, false, 1),
            new("E", 0x12, false, 1), new("R", 0x13, false, 1), new("T", 0x14, false, 1),
            new("Y", 0x15, false, 1), new("U", 0x16, false, 1), new("I", 0x17, false, 1),
            new("O", 0x18, false, 1), new("P", 0x19, false, 1), new("{\n[", 0x1A, false, 1),
            new("}\n]", 0x1B, false, 1), new("|\n\\", 0x2B, false, 1.5)
        },
        new KeyDef[]
        {
            new("CapsLock", 0x3A, false, 1.75), new("A", 0x1E, false, 1), new("S", 0x1F, false, 1),
            new("D", 0x20, false, 1), new("F", 0x21, false, 1), new("G", 0x22, false, 1),
            new("H", 0x23, false, 1), new("J", 0x24, false, 1), new("K", 0x25, false, 1),
            new("L", 0x26, false, 1), new(":\n;", 0x27, false, 1), new("\"\n'", 0x28, false, 1),
            new("Enter", 0x1C, false, 2.25)
        },
        new KeyDef[]
        {
            new("Shift", 0x2A, false, 2.25, true), new("Z", 0x2C, false, 1), new("X", 0x2D, false, 1),
            new("C", 0x2E, false, 1), new("V", 0x2F, false, 1), new("B", 0x30, false, 1),
            new("N", 0x31, false, 1), new("M", 0x32, false, 1), new("<\n,", 0x33, false, 1),
            new(">\n.", 0x34, false, 1), new("?\n/", 0x35, false, 1),
            new("PgUp", 0x49, true, 0.917), new("↑", 0x48, true, 0.917),
            new("PgDn", 0x51, true, 0.916)
        },
        new KeyDef[]
        {
            new("Ctrl", 0x1D, false, 1.25, true), new("Fn", 0, false, 1), new("Win", 0x5B, true, 1.25, true),
            new("Alt", 0x38, false, 1.25, true), new("Space", 0x39, false, 5),
            new("Alt", 0x38, true, 1.25, true), new("Ctrl", 0x1D, true, 1.25, true),
            new("←", 0x4B, true, 0.917), new("↓", 0x50, true, 0.917), new("→", 0x4D, true, 0.916)
        }
    };

    private readonly List<(TextBlock Block, double BaseSize)> _texts = new();
    private readonly Dictionary<Border, KeyVisual> _keyVisuals = new();
    private readonly HashSet<Border> _held = new();

    private Border? _pressed;
    private bool _dragging;
    private double _dragStartY;
    private double _dragStartHeight;

    private bool _moving;
    private Point _moveAnchor;

    public OnScreenKeyboard()
    {
        InitializeComponent();

        Focusable = false;
        Build();
        SizeChanged += (_, _) => ApplyFontScale();
    }

    /// <summary>普通键点按完成（扫描码 + 是否扩展键）。</summary>
    public Action<int, bool>? Tapped { get; set; }

    /// <summary>修饰键按下 / 松开。</summary>
    public Action<int, bool, bool>? Held { get; set; }

    /// <summary>拖动改高结束后触发，供上层持久化。</summary>
    public event EventHandler? HeightChanged;

    /// <summary>按住顶部把手拖动时逐帧触发，参数是本次的位移（DIP），由宿主窗口挪动自己。</summary>
    public event Action<double, double>? Moved;

    /// <summary>拖动移动结束（松手时触发），供上层持久化位置。</summary>
    public event EventHandler? PositionChanged;

    /// <summary>
    /// 可用高度来源（主窗口高度）。键盘在独立窗口里，不能用自己的窗口高度算上限，
    /// 否则上限会随着键盘变高而抬高、越拖越失控。
    /// </summary>
    public Func<double>? AvailableHeight { get; set; }

    /// <summary>高度（DIP）。由宿主窗口按这个值调整自己的高度。</summary>
    public double HeightValue
    {
        get => Height;
        set => Height = Math.Max(MinKeyboardHeight, value);
    }

    /// <summary>面板收起时把还按着的修饰键全部松开，避免远端一直保持 Ctrl/Shift 按下。</summary>
    public void ReleaseAllModifiers()
    {
        foreach (var border in _held.ToArray())
        {
            var info = _keyVisuals[border];
            Held?.Invoke(info.Def.Scan, info.Def.Extended, false);
            Paint(border, info, held: false);
        }

        _held.Clear();
    }

    // ==================== 构建键面 ====================

    private void Build()
    {
        var rows = new[] { Row0, Row1, Row2, Row3, Row4, Row5 };

        for (var r = 0; r < rows.Length; r++)
        {
            var row = rows[r];
            var defs = Layout[r];

            foreach (var def in defs)
            {
                row.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(def.Weight, GridUnitType.Star)
                });
            }

            for (var i = 0; i < defs.Length; i++)
            {
                var key = BuildKey(defs[i]);
                Grid.SetColumn(key, i);
                row.Children.Add(key);
            }
        }
    }

    private Border BuildKey(KeyDef def)
    {
        var content = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var separator = def.Label.IndexOf('|');
        var symbolPair = def.Label.Contains('\n');
        var subLabel = separator > 0 && !symbolPair;

        if (subLabel)
        {
            var main = def.Label[..separator];
            var sub = def.Label[(separator + 1)..];

            content.Children.Add(MakeText(main, MainFontSize, TextDark));
            content.Children.Add(MakeText(sub, SubFontSize, SubLabelBrush));
        }
        else if (symbolPair)
        {
            var parts = def.Label.Split('\n');
            content.Children.Add(MakeText(parts[0], MainFontSize, TextDark));
            if (parts.Length > 1)
            {
                content.Children.Add(MakeText(parts[1], MainFontSize, TextDark));
            }
        }
        else
        {
            content.Children.Add(MakeText(def.Label, MainFontSize, TextDark));
        }

        var border = new Border
        {
            Margin = new Thickness(1.5),
            CornerRadius = new CornerRadius(4),
            Background = KeyBackground,
            BorderBrush = KeyBorder,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            SnapsToDevicePixels = true,
            Child = content
        };

        if (def.Scan == 0)
        {
            border.ToolTip = "Fn 组合直接按上方功能键的蓝色小字使用，这个键本身在 RDP 里没有对应按键";
        }

        var texts = content.Children.OfType<TextBlock>()
            .Select(t => (Block: t, Foreground: t.Foreground))
            .ToList();
        var info = new KeyVisual(def, texts);
        _keyVisuals[border] = info;

        border.MouseLeftButtonDown += OnKeyDown;
        border.MouseLeftButtonUp += OnKeyUp;
        border.MouseLeave += OnKeyLeave;

        return border;
    }

    private TextBlock MakeText(string text, double size, Brush foreground)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = size,
            Foreground = foreground,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.NoWrap
        };

        _texts.Add((block, size));
        return block;
    }

    /// <summary>
    /// 键面文字随尺寸等比缩放：高度决定纵向比例（拖高拖矮时与 Android 版一致），
    /// 宽度决定横向比例——键盘被拖窄之后，功能键那 17 个窄键靠这一项把标签缩进去。
    /// </summary>
    private void ApplyFontScale()
    {
        if (ActualHeight <= 0 || ActualWidth <= 0)
        {
            return;
        }

        var byHeight = Math.Clamp(ActualHeight / DefaultHeight, 0.82, 1.8);
        var byWidth = Math.Clamp(ActualWidth / FontShrinkWidth, 0.62, 1.0);
        var scale = Math.Min(byHeight, byWidth);

        foreach (var (block, baseSize) in _texts)
        {
            block.FontSize = baseSize * scale;
        }
    }

    // ==================== 按键交互 ====================

    private void OnKeyDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border border || !_keyVisuals.TryGetValue(border, out var info))
        {
            return;
        }

        border.CaptureMouse();
        _pressed = border;

        if (!_held.Contains(border))
        {
            border.Background = KeyPressed;
        }

        e.Handled = true;
    }

    private void OnKeyUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border border || !_keyVisuals.TryGetValue(border, out var info))
        {
            return;
        }

        border.ReleaseMouseCapture();
        e.Handled = true;

        if (!ReferenceEquals(_pressed, border))
        {
            return;
        }

        _pressed = null;

        if (info.Def.Modifier)
        {
            var nowHeld = !_held.Contains(border);
            if (nowHeld)
            {
                _held.Add(border);
            }
            else
            {
                _held.Remove(border);
            }

            Held?.Invoke(info.Def.Scan, info.Def.Extended, nowHeld);
            Paint(border, info, nowHeld);
            return;
        }

        Paint(border, info, held: false);

        if (info.Def.Scan != 0)
        {
            Tapped?.Invoke(info.Def.Scan, info.Def.Extended);
        }
    }

    private void OnKeyLeave(object sender, MouseEventArgs e)
    {
        if (sender is not Border border || !_keyVisuals.TryGetValue(border, out var info))
        {
            return;
        }

        // 拖到键外松手（鼠标已释放捕获但没触发 Up）时恢复外观，不触发按键
        if (ReferenceEquals(_pressed, border) && e.LeftButton == MouseButtonState.Released)
        {
            _pressed = null;
            Paint(border, info, held: _held.Contains(border));
        }
    }

    private void Paint(Border border, KeyVisual info, bool held)
    {
        border.Background = held ? KeyHeld : KeyBackground;
        border.BorderBrush = held ? KeyHeld : KeyBorder;

        foreach (var (block, foreground) in info.Texts)
        {
            // 按住时统一白字，否则蓝底上蓝字看不见
            block.Foreground = held ? TextOnHeld : foreground;
        }
    }

    // ==================== 拖动改高度 ====================

    private void OnHandleMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        _dragging = true;
        _dragStartY = ScreenDip(e).Y;
        _dragStartHeight = ActualHeight > 0 ? ActualHeight : DefaultHeight;
        Grip.Background = GripActive;
        GripHit.CaptureMouse();
        e.Handled = true;
    }

    private void OnHandleMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        // 底边固定：往上拖则变高
        var screenY = ScreenDip(e).Y;
        var maxHeight = MaxKeyboardHeight();
        var target = Math.Clamp(_dragStartHeight - (screenY - _dragStartY), MinKeyboardHeight, maxHeight);
        Height = target;
    }

    private void OnHandleMouseLeftUp(object sender, MouseButtonEventArgs e) => EndDrag();

    private void OnHandleMouseLeave(object sender, MouseEventArgs e) => EndDrag();

    private void EndDrag()
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        GripHit.ReleaseMouseCapture();
        Grip.Background = GripIdle;
        HeightChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>上限取主窗口高度的 72%，与 Android 版一致，避免键盘把画面全遮住。</summary>
    private double MaxKeyboardHeight()
    {
        var windowHeight = AvailableHeight?.Invoke() ?? SystemParameters.WorkArea.Height;
        return Math.Max(MinKeyboardHeight + 40, windowHeight * 0.72);
    }

    // ==================== 拖动整体位置 ====================
    // 顶部把手条整条都是拖动热区：按住移动整块键盘（四向箭头光标），
    // 逐帧把位移交给宿主窗口，由它按远程画面的边界夹住后 SetWindowPos。

    private void OnMoveMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        _moving = true;
        _moveAnchor = ScreenDip(e);
        HandleRow.CaptureMouse();
        e.Handled = true;
    }

    private void OnMoveMouseMove(object sender, MouseEventArgs e)
    {
        if (!_moving)
        {
            return;
        }

        var now = ScreenDip(e);
        var dx = now.X - _moveAnchor.X;
        var dy = now.Y - _moveAnchor.Y;

        if (Math.Abs(dx) < 0.01 && Math.Abs(dy) < 0.01)
        {
            return;
        }

        _moveAnchor = now;
        Moved?.Invoke(dx, dy);
    }

    private void OnMoveMouseLeftUp(object sender, MouseButtonEventArgs e) => EndMove();

    private void OnMoveMouseLeftUp(object sender, MouseEventArgs e) => EndMove();

    private void EndMove()
    {
        if (!_moving)
        {
            return;
        }

        _moving = false;
        HandleRow.ReleaseMouseCapture();
        PositionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>屏幕坐标（物理像素）换算成 DIP：多显示器不同缩放下位移才不会打滑。</summary>
    private Point ScreenDip(MouseEventArgs e)
    {
        var point = PointToScreen(e.GetPosition(this));
        var dpi = VisualTreeHelper.GetDpi(this);
        return new Point(point.X / dpi.DpiScaleX, point.Y / dpi.DpiScaleY);
    }

    private static Brush Frozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    private sealed record KeyDef(string Label, int Scan, bool Extended, double Weight, bool Modifier = false);

    private sealed record KeyVisual(KeyDef Def, List<(TextBlock Block, Brush Foreground)> Texts);
}
