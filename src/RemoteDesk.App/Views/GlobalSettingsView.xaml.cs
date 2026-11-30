using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RemoteDesk.Core.Models;
using RemoteDesk.Core.Wake;

namespace RemoteDesk.App.Views;

/// <summary>快捷键改动事件参数。</summary>
internal sealed class HotkeysChangedEventArgs : EventArgs
{
    public HotkeyBinding? Minimize { get; init; }
    public HotkeyBinding? Escape { get; init; }
    public HotkeyBinding? CycleHost { get; init; }
}

/// <summary>手势下拉项：Value 存进 ui.json，Label 只给用户看。</summary>
internal sealed record GestureOption(BubbleAction Value, string Label);

/// <summary>
/// 全局设置页（标签页，不再弹窗）：全局代理、悬浮气泡（大小 / 边框颜色 / 手势 / 悬停时长）、全局快捷键。
/// 全局代理直接绑定 UiState.GlobalProxies 里选中的那一条（Property 改变即落盘，主窗口已挂监听）；
/// 气泡大小、边框颜色、快捷键变化通过事件交给主窗口即时应用。
/// 快捷键录制走 PreviewKeyDown——按键在控件层面先被截住，不会漏给里面的输入控件。
/// </summary>
internal partial class GlobalSettingsView : UserControl
{
    private const string CapturePrompt = "按下快捷键…";

    /// <summary>最近使用色卡的种子：首次使用（还没有任何记录）时先摆这 6 个。空串 = 默认白。</summary>
    private static readonly string[] RecentColorSeeds =
    {
        "",
        "#7DD3FC",
        "#86EFAC",
        "#FCD34D",
        "#F9A8D4",
        "#CBD5E1",
    };

    private const int RecentColorLimit = 6;

    /// <summary>三种手势都能选的动作，文案对齐 Android 版 ACTIONS。
    /// 额外的「最小化窗口」是 Windows 版原有能力，保留以免旧 ui.json 里的配置选不中。</summary>
    private static readonly GestureOption[] GestureOptions =
    {
        new(BubbleAction.None, "无动作"),
        new(BubbleAction.ToggleMinimize, "最小化 / 恢复"),
        new(BubbleAction.Minimize, "最小化窗口"),
        new(BubbleAction.Switch, "切换主机"),
        new(BubbleAction.Menu, "打开面板"),
        new(BubbleAction.Fullscreen, "全屏"),
        new(BubbleAction.Restore, "恢复常态"),
        new(BubbleAction.Keyboard, "打开/关闭虚拟键盘"),
    };

    private readonly UiState _state;
    private HotkeyBinding? _minimize;
    private HotkeyBinding? _escape;
    private HotkeyBinding? _cycleHost;
    private Button? _capturing;
    private bool _loadingSizes;
    private bool _loadingGestures;
    private bool _loadingOpacity;
    private bool _syncingProxyPassword;

    /// <summary>全局代理标签里当前选中的那一条（表单绑它）。</summary>
    private ProxySettings _selectedProxy = new();

    /// <summary>正在监听 Name 变化的那条代理（换选中项时换订阅）。</summary>
    private ProxySettings? _nameWatched;

    /// <summary>唤醒中继表单绑「当前选中的那一条」。</summary>
    private WakeRelaySettings _selectedRelay = new();

    /// <summary>正在监听 Name 变化的那条唤醒中继。</summary>
    private WakeRelaySettings? _relayNameWatched;

    /// <summary>开始录制快捷键：主窗口要先撤掉已注册热键，否则系统把组合键吞掉录不到。</summary>
    public event EventHandler? CaptureStarted;

    /// <summary>快捷键改动（含恢复默认），主窗口负责落盘并重新注册。</summary>
    public event EventHandler<HotkeysChangedEventArgs>? HotkeysChosen;

    /// <summary>气泡大小三档（30 / 36 / 42）。</summary>
    public event EventHandler<double>? BubbleSizeChosen;

    /// <summary>气泡边框颜色（空串 = 默认白）。</summary>
    public event EventHandler<string>? BorderColorChosen;

    /// <summary>气泡手势 / 悬停时长改动，主窗口负责落盘并灌给所有气泡。</summary>
    public event EventHandler? BubbleGesturesChanged;

    /// <summary>透明度滑杆改动（传出透明程度 0 ~ 0.9），与气泡菜单共用一份配置。</summary>
    public event EventHandler<double>? BubbleOpacityChosen;

    /// <summary>全局代理增删（列表结构变了）：主窗口要重新挂监听、落盘，并刷新主机的只读展示。</summary>
    public event EventHandler? GlobalProxiesChanged;

    /// <summary>点了「保存」：落盘并关闭设置标签回主页（对齐 Android 版）。</summary>
    public event EventHandler? SaveRequested;

    /// <summary>点了「取消」：不落盘直接关页回主页（已即时生效的改动保留）。</summary>
    public event EventHandler? CancelRequested;

    /// <summary>唤醒中继增删：主窗口要重新挂监听、落盘，并刷新配置页下拉。</summary>
    public event EventHandler? WakeRelaysChanged;

    public GlobalSettingsView(ViewModels.MainViewModel vm, UiState state)
    {
        InitializeComponent();

        _state = state;

        // 代理表单绑「当前选中的那一条」全局代理：改一处 = 改 UiState，落盘由主窗口的监听完成
        ProxyTypeBox.ItemsSource = vm.ProxyTypeOptions;
        BuildProxyTabs();
        BuildWakeRelayTabs();

        _minimize = HotkeyBinding.Parse(state.MinimizeHotkey);
        _escape = HotkeyBinding.Parse(state.EscapeHotkey);
        _cycleHost = HotkeyBinding.Parse(state.CycleHostHotkey);
        RefreshHotkeyButtons();

        BuildBorderSwatches();

        _loadingSizes = true;
        switch (state.BubbleDiameter)
        {
            case 42: SizeLarge.IsChecked = true; break;
            case 36: SizeMedium.IsChecked = true; break;
            default: SizeSmall.IsChecked = true; break;
        }

        _loadingSizes = false;

        LoadGestureSettings();
        SyncOpacity(state.BubbleOpacity);
    }

    /// <summary>自检用：滚到底，好把快捷键区拍进截图。</summary>
    internal void ScrollToEndForTest() => SettingsScroll.ScrollToEnd();

    // ================= 气泡透明度 =================

    /// <summary>回写滑杆（构造时、以及气泡菜单里改过之后），不触发事件避免来回打架。</summary>
    public void SyncOpacity(double transparency)
    {
        _loadingOpacity = true;
        try
        {
            var value = UiState.ClampTransparency(transparency) * 100;
            OpacitySlider.Value = Math.Round(value);
            OpacityValue.Text = $"{Math.Round(value):0}%";
        }
        finally
        {
            _loadingOpacity = false;
        }
    }

    private void OnOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loadingOpacity)
        {
            return;
        }

        var value = UiState.ClampTransparency(e.NewValue / 100.0);
        OpacityValue.Text = $"{Math.Round(value * 100):0}%";
        _state.BubbleOpacity = value;
        BubbleOpacityChosen?.Invoke(this, value);
    }

    // ================= 气泡手势 / 悬停时长 =================

    private void LoadGestureSettings()
    {
        _loadingGestures = true;
        try
        {
            ClickActionBox.ItemsSource = GestureOptions;
            DoubleClickActionBox.ItemsSource = GestureOptions;
            RightClickActionBox.ItemsSource = GestureOptions;

            ClickActionBox.SelectedValue = _state.BubbleClickAction;
            DoubleClickActionBox.SelectedValue = _state.BubbleDoubleClickAction;
            RightClickActionBox.SelectedValue = _state.BubbleRightClickAction;
            HoverDelayBox.Text = _state.BubbleHoverDelayMs.ToString();
        }
        finally
        {
            _loadingGestures = false;
        }
    }

    private void OnGestureChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingGestures)
        {
            return;
        }

        _state.BubbleClickAction = ClickActionBox.SelectedValue as BubbleAction? ?? BubbleAction.None;
        _state.BubbleDoubleClickAction = DoubleClickActionBox.SelectedValue as BubbleAction? ?? BubbleAction.None;
        _state.BubbleRightClickAction = RightClickActionBox.SelectedValue as BubbleAction? ?? BubbleAction.None;
        BubbleGesturesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnHoverDelayCommit(object sender, RoutedEventArgs e) => CommitHoverDelay();

    private void OnHoverDelayKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitHoverDelay();
            e.Handled = true;
        }
    }

    /// <summary>悬停时长：只收 0 ~ 10000 的整数，非法输入回退到当前值并回写文本框。</summary>
    private void CommitHoverDelay()
    {
        if (_loadingGestures)
        {
            return;
        }

        var ms = int.TryParse(HoverDelayBox.Text.Trim(), out var parsed)
            ? Math.Clamp(parsed, 0, 10000)
            : _state.BubbleHoverDelayMs;

        HoverDelayBox.Text = ms.ToString();
        if (ms == _state.BubbleHoverDelayMs)
        {
            return;
        }

        _state.BubbleHoverDelayMs = ms;
        BubbleGesturesChanged?.Invoke(this, EventArgs.Empty);
    }

    // ================= 气泡大小 =================

    private void OnBubbleSizeChecked(object sender, RoutedEventArgs e)
    {
        if (_loadingSizes)
        {
            return;
        }

        var d = ReferenceEquals(sender, SizeLarge) ? 42.0
            : ReferenceEquals(sender, SizeMedium) ? 36.0
            : 30.0;

        if (_state.BubbleDiameter != d)
        {
            _state.BubbleDiameter = d;
            BubbleSizeChosen?.Invoke(this, d);
        }
    }

    // ================= 气泡边框颜色 =================

    private void BuildBorderSwatches() => RebuildBorderSwatches();

    /// <summary>按最近使用记录重建色卡：最新在前、不重复、最多 6 个，末尾固定一个「自定义…」。</summary>
    private void RebuildBorderSwatches()
    {
        BorderColorSwatches.Children.Clear();

        foreach (var hex in NormalizeRecent(_state.BubbleRecentColors))
        {
            BorderColorSwatches.Children.Add(MakeSwatch(hex));
        }

        var custom = new Button
        {
            Content = "自定义…",
            Style = (Style)FindResource("SecondaryButton"),
            Padding = new Thickness(10, 3, 10, 3),
            FontSize = 12,
            Margin = new Thickness(10, 0, 0, 0),
            ToolTip = "从系统取色器里选任意颜色"
        };
        custom.Click += OnBorderColorMore;
        BorderColorSwatches.Children.Add(custom);

        MarkSelectedSwatch(_state.BubbleBorderColorHex);
    }

    /// <summary>规范化最近使用列表：统一大写 #RRGGBB（空串 = 白）、按序去重、截到 6 条；空列表补种子。</summary>
    private static List<string> NormalizeRecent(List<string>? raw)
    {
        var result = new List<string>();
        foreach (var item in raw ?? [])
        {
            var hex = NormalizeHex(item);
            if (!result.Contains(hex))
            {
                result.Add(hex);
            }
        }

        if (result.Count == 0)
        {
            result.AddRange(RecentColorSeeds);
        }

        return result.Take(RecentColorLimit).ToList();
    }

    private static string NormalizeHex(string? hex)
    {
        var raw = hex?.Trim() ?? string.Empty;
        if (raw.Length == 0)
        {
            return string.Empty;
        }

        raw = raw.TrimStart('#');
        return raw.Length == 6 ? "#" + raw.ToUpperInvariant() : string.Empty;
    }

    /// <summary>把刚用过的颜色提到最近使用最前面并重建色卡。</summary>
    private static List<string> RecordRecentColor(List<string>? raw, string hex)
    {
        var result = NormalizeRecent(raw);
        result.RemoveAll(h => string.Equals(h, hex, StringComparison.OrdinalIgnoreCase));
        result.Insert(0, hex);
        return result.Take(RecentColorLimit).ToList();
    }

    private Button MakeSwatch(string hex)
    {
        var color = ParseHex(hex);
        var button = new Button
        {
            Tag = hex,
            ToolTip = hex.Length == 0 ? "默认白" : hex,
            Margin = new Thickness(0, 0, 10, 0),
            Padding = new Thickness(0),
            Cursor = Cursors.Hand,
            Focusable = false,
            Content = new Border
            {
                Width = 30,
                Height = 20,
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(color),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x6B, 0x72, 0x80))
            }
        };
        button.Click += (_, _) => ApplyBorderColor(hex);
        return button;
    }

    private void ApplyBorderColor(string hex)
    {
        _state.BubbleBorderColorHex = hex;
        _state.BubbleRecentColors = RecordRecentColor(_state.BubbleRecentColors, hex);
        RebuildBorderSwatches();
        MarkSelectedSwatch(hex);
        BorderColorChosen?.Invoke(this, hex);
    }

    private void MarkSelectedSwatch(string hex)
    {
        foreach (var child in BorderColorSwatches.Children.OfType<Button>())
        {
            if (child.Content is Border border)
            {
                var selected = string.Equals((string)child.Tag, hex, StringComparison.OrdinalIgnoreCase);
                border.BorderThickness = new Thickness(selected ? 2 : 1);
                border.BorderBrush = new SolidColorBrush(selected
                    ? Color.FromRgb(0x25, 0x63, 0xEB)
                    : Color.FromRgb(0x6B, 0x72, 0x80));
            }
        }
    }

    /// <summary>「自定义…」：走系统取色对话框，选完写回并应用。</summary>
    private void OnBorderColorMore(object sender, RoutedEventArgs e)
    {
        using var dialog = new System.Windows.Forms.ColorDialog
        {
            FullOpen = true,
            AnyColor = true,
            Color = System.Drawing.ColorTranslator.FromHtml(
                CardColorOr(_state.BubbleBorderColorHex, "#FFFFFF"))
        };

        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK)
        {
            return;
        }

        var hex = $"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}";
        ApplyBorderColor(hex);
    }

    private static string CardColorOr(string? hex, string fallback)
    {
        try
        {
            System.Drawing.ColorTranslator.FromHtml(string.IsNullOrWhiteSpace(hex) ? fallback : hex);
            return hex!;
        }
        catch (Exception)
        {
            return fallback;
        }
    }

    private static Color ParseHex(string? hex)
    {
        var raw = hex?.Trim().TrimStart('#');
        if (raw is not { Length: 6 })
        {
            return Colors.White;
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
            return Colors.White;
        }
    }

    // ================= 全局代理（多条） =================

    /// <summary>按 UiState.GlobalProxies 重建「全局代理 1 / 2 …＋」标签行，并把表单绑到选中项。</summary>
    private void BuildProxyTabs()
    {
        var list = _state.GlobalProxies;
        if (list.Count == 0)
        {
            list.Add(new ProxySettings());
        }

        if (!list.Contains(_selectedProxy))
        {
            _selectedProxy = list[0];
        }

        ProxyTabs.Children.Clear();
        _proxyTabLabels.Clear();

        for (var i = 0; i < list.Count; i++)
        {
            ProxyTabs.Children.Add(MakeProxyTab(list[i]));
        }

        ProxyTabs.Children.Add(MakeAddProxyButton());
        BindProxyForm(_selectedProxy);
    }

    /// <summary>标签上的文字控件，按代理记下来：改了名称要就地刷新，不必整行重建。</summary>
    private readonly Dictionary<ProxySettings, TextBlock> _proxyTabLabels = new();

    /// <summary>一条代理的标签：选中态高亮；选中的那条右侧多一个「✕」用来删除。</summary>
    private Border MakeProxyTab(ProxySettings proxy)
    {
        var selected = ReferenceEquals(proxy, _selectedProxy);
        var content = new StackPanel { Orientation = Orientation.Horizontal };

        var label = new TextBlock
        {
            // 自定义名称优先，留空才显示「全局代理 N」
            Text = proxy.DisplayName,
            FontSize = 12.5,
            MaxWidth = 160,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = selected
                ? (Brush)FindResource("AccentDarkBrush")
                : (Brush)FindResource("TextBrush")
        };

        _proxyTabLabels[proxy] = label;
        content.Children.Add(label);

        if (selected)
        {
            var remove = new TextBlock
            {
                Text = "✕",
                FontSize = 11,
                Margin = new Thickness(8, 0, 0, 0),
                Cursor = Cursors.Hand,
                ToolTip = DeleteProxyTip,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource("SubTextBrush")
            };
            remove.MouseEnter += (_, _) => remove.Foreground = (Brush)FindResource("DangerBrush");
            remove.MouseLeave += (_, _) => remove.Foreground = (Brush)FindResource("SubTextBrush");
            remove.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;   // 别让外层的「选中」再处理一次
                RemoveProxy(proxy);
            };
            content.Children.Add(remove);
        }

        var border = new Border
        {
            Child = content,
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 6, 6),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Background = new SolidColorBrush(selected
                ? Color.FromRgb(0xE8, 0xF0, 0xFE)
                : Color.FromRgb(0xF7, 0xF9, 0xFC)),
            BorderBrush = selected
                ? (Brush)FindResource("AccentBrush")
                : (Brush)FindResource("LineBrush"),
            ToolTip = proxy.Summary
        };

        border.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (!ReferenceEquals(proxy, _selectedProxy))
            {
                _selectedProxy = proxy;
                BuildProxyTabs();
            }
        };

        return border;
    }

    private const string DeleteProxyTip = "删除这条全局代理";

    private Button MakeAddProxyButton()
    {
        var add = new Button
        {
            Content = "＋",
            Style = (Style)FindResource("SecondaryButton"),
            Padding = new Thickness(9, 2, 9, 2),
            Margin = new Thickness(0, 0, 0, 6),
            FontSize = 13,
            ToolTip = "增加一条全局代理"
        };
        add.Click += OnAddProxyClick;
        return add;
    }

    private void OnAddProxyClick(object sender, RoutedEventArgs e)
    {
        var proxy = new ProxySettings();
        _state.GlobalProxies.Add(proxy);
        _selectedProxy = proxy;
        BuildProxyTabs();
        GlobalProxiesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>删除当前这条：至少保留一条（删光了就补一条空的），选中项顺移到相邻的一条。</summary>
    private void RemoveProxy(ProxySettings proxy)
    {
        var list = _state.GlobalProxies;
        var index = list.IndexOf(proxy);
        if (index < 0)
        {
            return;
        }

        list.RemoveAt(index);

        if (list.Count == 0)
        {
            list.Add(new ProxySettings());
        }

        _selectedProxy = list[Math.Min(index, list.Count - 1)];
        BuildProxyTabs();
        GlobalProxiesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>把表单绑到选中的那条代理（密码框不走绑定，手动灌一次）。</summary>
    private void BindProxyForm(ProxySettings proxy)
    {
        ProxyForm.DataContext = proxy;

        // 名称是即时输入的：标签上的文字要跟着变，不用等切页
        if (!ReferenceEquals(_nameWatched, proxy))
        {
            if (_nameWatched is not null)
            {
                _nameWatched.PropertyChanged -= OnProxyNameChanged;
            }

            _nameWatched = proxy;
            proxy.PropertyChanged += OnProxyNameChanged;
        }

        _syncingProxyPassword = true;
        try
        {
            ProxyPasswordBox.Password = proxy.Password;
        }
        finally
        {
            _syncingProxyPassword = false;
        }
    }

    private void OnProxyPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingProxyPassword)
        {
            return;
        }

        // PasswordBox 不走双向绑定，直接把明文写进选中的代理对象（落盘时由 DPAPI 加密）
        _selectedProxy.Password = ProxyPasswordBox.Password;
    }

    /// <summary>名称边输边生效：标签文字就地刷新（重建整行会让输入框丢焦点）。</summary>
    private void OnProxyNameChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ProxySettings.Name) || sender is not ProxySettings proxy)
        {
            return;
        }

        if (_proxyTabLabels.TryGetValue(proxy, out var label))
        {
            label.Text = proxy.DisplayName;
        }
    }

    // ================= 唤醒中继（多条） =================

    private readonly Dictionary<WakeRelaySettings, TextBlock> _relayTabLabels = new();

    private void BuildWakeRelayTabs()
    {
        var list = _state.WakeRelays;
        if (list.Count == 0)
        {
            list.Add(new WakeRelaySettings());
        }

        if (!list.Contains(_selectedRelay))
        {
            _selectedRelay = list[0];
        }

        WakeRelayTabs.Children.Clear();
        _relayTabLabels.Clear();

        for (var i = 0; i < list.Count; i++)
        {
            WakeRelayTabs.Children.Add(MakeWakeRelayTab(list[i]));
        }

        WakeRelayTabs.Children.Add(MakeAddWakeRelayButton());
        BindWakeRelayForm(_selectedRelay);
    }

    private Border MakeWakeRelayTab(WakeRelaySettings relay)
    {
        var selected = ReferenceEquals(relay, _selectedRelay);
        var content = new StackPanel { Orientation = Orientation.Horizontal };

        var label = new TextBlock
        {
            Text = relay.DisplayName,
            FontSize = 12.5,
            MaxWidth = 160,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = selected
                ? (Brush)FindResource("AccentDarkBrush")
                : (Brush)FindResource("TextBrush")
        };
        _relayTabLabels[relay] = label;
        content.Children.Add(label);

        if (selected)
        {
            var remove = new TextBlock
            {
                Text = "✕",
                FontSize = 11,
                Margin = new Thickness(8, 0, 0, 0),
                Cursor = Cursors.Hand,
                ToolTip = "删除这条唤醒中继",
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource("SubTextBrush")
            };
            remove.MouseEnter += (_, _) => remove.Foreground = (Brush)FindResource("DangerBrush");
            remove.MouseLeave += (_, _) => remove.Foreground = (Brush)FindResource("SubTextBrush");
            remove.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                RemoveWakeRelay(relay);
            };
            content.Children.Add(remove);
        }

        var border = new Border
        {
            Child = content,
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 6, 6),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Background = new SolidColorBrush(selected
                ? Color.FromRgb(0xE8, 0xF0, 0xFE)
                : Color.FromRgb(0xF7, 0xF9, 0xFC)),
            BorderBrush = selected
                ? (Brush)FindResource("AccentBrush")
                : (Brush)FindResource("LineBrush"),
            ToolTip = relay.Summary
        };
        border.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (!ReferenceEquals(relay, _selectedRelay))
            {
                _selectedRelay = relay;
                BuildWakeRelayTabs();
            }
        };
        return border;
    }

    private Button MakeAddWakeRelayButton()
    {
        var add = new Button
        {
            Content = "＋",
            Style = (Style)FindResource("SecondaryButton"),
            Padding = new Thickness(9, 2, 9, 2),
            Margin = new Thickness(0, 0, 0, 6),
            FontSize = 13,
            ToolTip = "增加一条唤醒中继"
        };
        add.Click += (_, _) =>
        {
            var relay = new WakeRelaySettings();
            _state.WakeRelays.Add(relay);
            _selectedRelay = relay;
            BuildWakeRelayTabs();
            WakeRelaysChanged?.Invoke(this, EventArgs.Empty);
        };
        return add;
    }

    private void RemoveWakeRelay(WakeRelaySettings relay)
    {
        var list = _state.WakeRelays;
        var index = list.IndexOf(relay);
        if (index < 0)
        {
            return;
        }

        list.RemoveAt(index);
        if (list.Count == 0)
        {
            list.Add(new WakeRelaySettings());
        }

        _selectedRelay = list[Math.Min(index, list.Count - 1)];
        BuildWakeRelayTabs();
        WakeRelaysChanged?.Invoke(this, EventArgs.Empty);
    }

    private void BindWakeRelayForm(WakeRelaySettings relay)
    {
        WakeRelayForm.DataContext = relay;
        if (!ReferenceEquals(_relayNameWatched, relay))
        {
            if (_relayNameWatched is not null)
            {
                _relayNameWatched.PropertyChanged -= OnWakeRelayNameChanged;
            }

            _relayNameWatched = relay;
            relay.PropertyChanged += OnWakeRelayNameChanged;
        }
    }

    private void OnWakeRelayNameChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(WakeRelaySettings.Name) || sender is not WakeRelaySettings relay)
        {
            return;
        }

        if (_relayTabLabels.TryGetValue(relay, out var label))
        {
            label.Text = relay.DisplayName;
        }
    }

    /// <summary>测试唤醒：拿当前主机配置页里的 MAC 试发一次，结果只写本页文字。</summary>
    private async void OnTestWakeRelayClick(object sender, RoutedEventArgs e)
    {
        var profile = (DataContext as ViewModels.MainViewModel)?.SelectedProfile;
        if (profile is null)
        {
            WakeRelayTestResult.Text = "请先在左侧选一台主机，并填好它的 MAC。";
            return;
        }

        var relay = _selectedRelay;
        if (relay.Validate() is { } error)
        {
            WakeRelayTestResult.Text = error;
            return;
        }

        WakeRelayTestButton.IsEnabled = false;
        WakeRelayTestResult.Text = "正在测试…";
        try
        {
            var result = await WakeOnLanClient.WakeAsync(profile.EffectiveProxy, relay,
                profile.WakeOnLan.MacAddress);
            WakeRelayTestResult.Text = result.Success
                ? $"已发出唤醒请求（{result.StatusText}）。主机是否开机请到主页点「测试连通性」。"
                : result.Message;
        }
        catch (Exception ex)
        {
            WakeRelayTestResult.Text = $"测试异常：{ex.Message}";
        }
        finally
        {
            WakeRelayTestButton.IsEnabled = true;
        }
    }

    // ================= 快捷键录制 =================

    private void BeginCapture(Button button)
    {
        _capturing = button;
        button.Content = CapturePrompt;
        HintText.Text = "现在按下组合键：Esc 取消录制，Backspace 清除这条热键。";
        button.Focus();

        // RegisterHotKey 占住的组合会被系统直接吞掉，录制期间必须先撤掉
        CaptureStarted?.Invoke(this, EventArgs.Empty);
    }

    private void OnCaptureMinimizeClick(object sender, RoutedEventArgs e) => BeginCapture(MinimizeHotkeyButton);

    private void OnCaptureEscapeClick(object sender, RoutedEventArgs e) => BeginCapture(EscapeHotkeyButton);

    private void OnCaptureCycleHostClick(object sender, RoutedEventArgs e) => BeginCapture(CycleHostHotkeyButton);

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
            _capturing = null;
            RefreshHotkeyButtons();
            return;
        }

        // 只按住修饰键时继续等主键，别把 Ctrl 本身录成热键
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return;
        }

        var target = _capturing;
        _capturing = null;

        if (key is Key.Back or Key.Delete)
        {
            Assign(target, null);
            RefreshHotkeyButtons();
            RaiseHotkeys();
            return;
        }

        var binding = HotkeyBinding.FromKeyboard(key, Keyboard.Modifiers);
        if (!binding.IsUsable)
        {
            HintText.Text = "这个组合不行：至少要带上 Ctrl、Alt 或 Win 之一，否则会和正常打字冲突。";
            return;
        }

        Assign(target, binding);
        RefreshHotkeyButtons();
        RaiseHotkeys();
    }

    private void Assign(Button target, HotkeyBinding? binding)
    {
        if (ReferenceEquals(target, MinimizeHotkeyButton))
        {
            _minimize = binding;
        }
        else if (ReferenceEquals(target, EscapeHotkeyButton))
        {
            _escape = binding;
        }
        else
        {
            _cycleHost = binding;
        }
    }

    private void RefreshHotkeyButtons()
    {
        MinimizeHotkeyButton.Content = _minimize?.ToString() ?? "未设置";
        EscapeHotkeyButton.Content = _escape?.ToString() ?? "未设置";
        CycleHostHotkeyButton.Content = _cycleHost?.ToString() ?? "未设置";
    }

    private void RaiseHotkeys() =>
        HotkeysChosen?.Invoke(this, new HotkeysChangedEventArgs
        {
            Minimize = _minimize,
            Escape = _escape,
            CycleHost = _cycleHost
        });

    private void OnClearMinimizeClick(object sender, RoutedEventArgs e)
    {
        _minimize = null;
        RefreshHotkeyButtons();
        RaiseHotkeys();
    }

    private void OnClearEscapeClick(object sender, RoutedEventArgs e)
    {
        _escape = null;
        RefreshHotkeyButtons();
        RaiseHotkeys();
    }

    private void OnClearCycleHostClick(object sender, RoutedEventArgs e)
    {
        _cycleHost = null;
        RefreshHotkeyButtons();
        RaiseHotkeys();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e) => SaveRequested?.Invoke(this, EventArgs.Empty);

    private void OnCancelClick(object sender, RoutedEventArgs e) => CancelRequested?.Invoke(this, EventArgs.Empty);

    private void OnResetDefaultsClick(object sender, RoutedEventArgs e)
    {
        _minimize = HotkeyBinding.Parse(RemoteDesk.App.UiState.DefaultMinimizeHotkey);
        _escape = HotkeyBinding.Parse(RemoteDesk.App.UiState.DefaultEscapeHotkey);
        _cycleHost = HotkeyBinding.Parse(RemoteDesk.App.UiState.DefaultCycleHostHotkey);
        RefreshHotkeyButtons();
        RaiseHotkeys();
    }
}
