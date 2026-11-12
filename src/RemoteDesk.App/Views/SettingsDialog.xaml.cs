using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace RemoteDesk.App.Views;

/// <summary>
/// 设置窗口：目前只放全局快捷键。快捷键录制走 PreviewKeyDown——
/// 按键在窗口层面先被截住，不会漏给里面的输入控件，也不会误触发「保存」默认按钮。
/// </summary>
internal partial class SettingsDialog : Window
{
    private const string CapturePrompt = "按下快捷键…";

    private HotkeyBinding? _minimize;
    private HotkeyBinding? _escape;

    /// <summary>正在录制的那个按钮；null 表示当前不在录制态。</summary>
    private Button? _capturing;

    public SettingsDialog(HotkeyBinding? minimize, HotkeyBinding? escape)
    {
        InitializeComponent();
        _minimize = minimize;
        _escape = escape;
        RefreshButtons();
    }

    public HotkeyBinding? MinimizeHotkey => _minimize;

    public HotkeyBinding? EscapeHotkey => _escape;

    public bool Saved { get; private set; }

    // ================= 录制 =================

    private void BeginCapture(Button button)
    {
        _capturing = button;
        button.Content = CapturePrompt;
        HintText.Foreground = System.Windows.Media.Brushes.Gray;
        HintText.Text = "现在按下组合键：Esc 取消录制，Backspace 清除这条热键。";
        button.Focus();
    }

    private void OnCaptureMinimizeClick(object sender, RoutedEventArgs e) => BeginCapture(MinimizeHotkeyButton);

    private void OnCaptureEscapeClick(object sender, RoutedEventArgs e) => BeginCapture(EscapeHotkeyButton);

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (_capturing is null)
        {
            base.OnPreviewKeyDown(e);
            return;
        }

        e.Handled = true;

        // Alt 组合在 WPF 里会以 Key.System 出现，真正的按键在 SystemKey 上
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            StopCapture();
            RefreshButtons();
            return;
        }

        // 只按住修饰键时继续等主键，别把 Ctrl 本身录成热键
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return;
        }

        var target = _capturing;

        if (key is Key.Back or Key.Delete)
        {
            Assign(target, null);
            StopCapture();
            RefreshButtons();
            return;
        }

        var binding = HotkeyBinding.FromKeyboard(key, Keyboard.Modifiers);
        if (!binding.IsUsable)
        {
            HintText.Foreground = System.Windows.Media.Brushes.OrangeRed;
            HintText.Text = "这个组合不行：至少要带上 Ctrl、Alt 或 Win 之一，否则会和正常打字冲突。";
            return;
        }

        Assign(target, binding);
        StopCapture();
        RefreshButtons();
    }

    private void Assign(Button target, HotkeyBinding? binding)
    {
        if (ReferenceEquals(target, MinimizeHotkeyButton))
        {
            _minimize = binding;
        }
        else
        {
            _escape = binding;
        }
    }

    private void StopCapture() => _capturing = null;

    private void RefreshButtons()
    {
        MinimizeHotkeyButton.Content = _minimize?.ToString() ?? "未设置";
        EscapeHotkeyButton.Content = _escape?.ToString() ?? "未设置";
    }

    // ================= 底部按钮 =================

    private void OnClearMinimizeClick(object sender, RoutedEventArgs e)
    {
        _minimize = null;
        StopCapture();
        RefreshButtons();
        HintText.Foreground = System.Windows.Media.Brushes.Gray;
        HintText.Text = "已清除：这条功能不再占用任何热键。";
    }

    private void OnClearEscapeClick(object sender, RoutedEventArgs e)
    {
        _escape = null;
        StopCapture();
        RefreshButtons();
        HintText.Foreground = System.Windows.Media.Brushes.Gray;
        HintText.Text = "已清除：这条功能不再占用任何热键。";
    }

    private void OnResetDefaultsClick(object sender, RoutedEventArgs e)
    {
        _minimize = HotkeyBinding.Parse(RemoteDesk.App.UiState.DefaultMinimizeHotkey);
        _escape = HotkeyBinding.Parse(RemoteDesk.App.UiState.DefaultEscapeHotkey);
        StopCapture();
        RefreshButtons();
        HintText.Foreground = System.Windows.Media.Brushes.Gray;
        HintText.Text = "已恢复默认：Ctrl+Alt+M 最小化 / 恢复，Ctrl+Alt+Break 退出全屏。";
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        Saved = true;
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        Saved = false;
        _capturing = null;
        DialogResult = false;
    }

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            DragMove();
        }
    }
}
