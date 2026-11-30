using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using RemoteDesk.Core.Models;

namespace RemoteDesk.App.Views;

/// <summary>
/// 启动首页：把已配置的远程主机按三列九宫格摆开，单击卡片直接连接。
/// 只负责「点了谁」，连接与标签页的事都交给主窗口。
/// </summary>
public partial class HomeView : UserControl
{
    public HomeView()
    {
        InitializeComponent();

        DataContextChanged += (_, _) => HookProfiles();
        Loaded += (_, _) =>
        {
            HookProfiles();
            RefreshCount();
        };
    }

    private INotifyCollectionChanged? _hooked;

    /// <summary>点了某台主机要连接。</summary>
    public event EventHandler<ConnectionProfile>? ConnectRequested;

    /// <summary>「最大化连接」：连接后直接切到最大化布局。</summary>
    public event EventHandler<ConnectionProfile>? ConnectMaximizedRequested;

    /// <summary>右键菜单「测试连通性」：只探通路，不发起 RDP 连接。</summary>
    public event EventHandler<ConnectionProfile>? TestRequested;

    /// <summary>右键菜单「唤醒主机」：经中继发一次开机魔包，不发起 RDP 连接。</summary>
    public event EventHandler<ConnectionProfile>? WakeRequested;

    /// <summary>右键菜单「编辑」：在配置页打开这台主机。</summary>
    public event EventHandler<ConnectionProfile>? EditRequested;

    /// <summary>要求断开某台主机。</summary>
    public event EventHandler<ConnectionProfile>? DisconnectRequested;

    /// <summary>要求重连某台主机。</summary>
    public event EventHandler<ConnectionProfile>? ReconnectRequested;

    /// <summary>点了「新建连接」。</summary>
    public event EventHandler? CreateRequested;

    private void HookProfiles()
    {
        if (DataContext is not ViewModels.MainViewModel vm)
        {
            return;
        }

        if (ReferenceEquals(_hooked, vm.Profiles))
        {
            return;
        }

        if (_hooked is not null)
        {
            _hooked.CollectionChanged -= OnProfilesChanged;
        }

        _hooked = vm.Profiles;
        _hooked.CollectionChanged += OnProfilesChanged;
        RefreshCount();
    }

    /// <summary>自检用：当前展示了多少台主机。</summary>
    internal int CardCount => (DataContext as ViewModels.MainViewModel)?.Profiles.Count ?? 0;

    private void OnProfilesChanged(object? sender, NotifyCollectionChangedEventArgs e) => RefreshCount();

    private void RefreshCount()
    {
        var count = (DataContext as ViewModels.MainViewModel)?.Profiles.Count ?? 0;
        CountLabel.Text = count == 0 ? "尚未配置" : $"{count} 台";
        EmptyHint.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Cards.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // ================= 单击 =================

    /// <summary>单击卡片：以常规模式连上（想直接铺满就走右键的「最大化连接」）。</summary>
    private void OnCardsMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || FindProfile(e.OriginalSource) is not { } profile)
        {
            return;
        }

        ConnectCard(profile);
        e.Handled = true;
    }

    /// <summary>卡片单击的统一入口：只发「常规连接」事件，模式由主窗口决定。</summary>
    private void ConnectCard(ConnectionProfile profile) => ConnectRequested?.Invoke(this, profile);

    /// <summary>自检用：等价于单击一张卡片（走的是 OnCardsMouseUp 里同一段逻辑）。</summary>
    internal void ClickCardForTest(ConnectionProfile profile) => ConnectCard(profile);

    /// <summary>
    /// 右键要先把该卡片设成「选中的主机」，否则主窗口的断开/重连会作用在别的配置上。
    /// </summary>
    private void OnCardsMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (FindProfile(e.OriginalSource) is { } profile
            && DataContext is ViewModels.MainViewModel vm)
        {
            vm.SelectedProfile = profile;
        }
    }

    /// <summary>从被点中的视觉元素往上找，直到找到带 ConnectionProfile 的卡片。</summary>
    private static ConnectionProfile? FindProfile(object? source)
    {
        var node = source as DependencyObject;
        while (node is not null)
        {
            if (node is FrameworkElement { DataContext: ConnectionProfile profile })
            {
                return profile;
            }

            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }

        return null;
    }

    // ================= 右键菜单 =================

    private static ConnectionProfile? MenuProfile(object sender) =>
        (sender as FrameworkElement)?.DataContext as ConnectionProfile;

    private void OnMenuConnect(object sender, RoutedEventArgs e)
    {
        if (MenuProfile(sender) is { } profile)
        {
            ConnectRequested?.Invoke(this, profile);
        }
    }

    private void OnMenuConnectMaximized(object sender, RoutedEventArgs e)
    {
        if (MenuProfile(sender) is { } profile)
        {
            ConnectMaximizedRequested?.Invoke(this, profile);
        }
    }

    private void OnMenuTest(object sender, RoutedEventArgs e)
    {
        if (MenuProfile(sender) is { } profile)
        {
            TestRequested?.Invoke(this, profile);
        }
    }

    private void OnMenuWake(object sender, RoutedEventArgs e)
    {
        if (MenuProfile(sender) is { } profile)
        {
            WakeRequested?.Invoke(this, profile);
        }
    }

    private void OnMenuEdit(object sender, RoutedEventArgs e)
    {
        if (MenuProfile(sender) is { } profile)
        {
            EditRequested?.Invoke(this, profile);
        }
    }

    private void OnMenuDisconnect(object sender, RoutedEventArgs e)
    {
        if (MenuProfile(sender) is { } profile)
        {
            DisconnectRequested?.Invoke(this, profile);
        }
    }

    private void OnMenuReconnect(object sender, RoutedEventArgs e)
    {
        if (MenuProfile(sender) is { } profile)
        {
            ReconnectRequested?.Invoke(this, profile);
        }
    }

    // ================= 卡片颜色 =================

    /// <summary>预设色块：Tag 是 #RRGGBB，空 Tag 表示回到「自动」。</summary>
    private void OnMenuCardColor(object sender, RoutedEventArgs e)
    {
        if (MenuProfile(sender) is not { } profile || sender is not MenuItem item)
        {
            return;
        }

        var hex = item.Tag as string ?? string.Empty;
        profile.CardColor = CardColors.TryNormalize(hex, out var normalized) ? normalized : string.Empty;
        SaveProfiles();
    }

    /// <summary>「更多颜色…」：走系统的取色对话框，选完照样写回 CardColor。</summary>
    private void OnMenuCardColorMore(object sender, RoutedEventArgs e)
    {
        if (MenuProfile(sender) is not { } profile)
        {
            return;
        }

        using var dialog = new System.Windows.Forms.ColorDialog
        {
            FullOpen = true,
            AnyColor = true,
        };

        if (CardColors.TryNormalize(profile.CardColorHex, out var current))
        {
            dialog.Color = System.Drawing.ColorTranslator.FromHtml(current);
        }

        if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK)
        {
            return;
        }

        profile.CardColor = $"#{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}";
        SaveProfiles();
    }

    private void SaveProfiles()
    {
        if (DataContext is ViewModels.MainViewModel vm)
        {
            vm.Save();
        }
    }

    private void OnNewClick(object sender, RoutedEventArgs e) => CreateRequested?.Invoke(this, EventArgs.Empty);

    // ================= 自检钩子 =================

    /// <summary>
    /// 自检用：弹出第一张卡片的右键菜单，并走一遍「卡片颜色 → 绿」，最后把颜色还原。
    /// 颜色是真的写回配置的，所以结束时必须恢复成原值，别把自检的绿色留在用户数据里。
    /// </summary>
    internal string TestCardColorMenu()
    {
        if (Cards.Items.Count == 0
            || Cards.ItemContainerGenerator.ContainerFromIndex(0) is not DependencyObject container
            || FindDescendant<Border>(container) is not { } card
            || card.ContextMenu is not { } menu)
        {
            return "CARD_MENU=false";
        }

        var colorMenu = menu.Items.OfType<MenuItem>()
            .FirstOrDefault(m => (m.Header as string) == "卡片颜色");
        var presets = colorMenu?.Items.OfType<MenuItem>().Count(m => m.Tag is string { Length: > 0 }) ?? 0;

        // 菜单得先真的展开：子菜单项在独立弹出树里，没展开时拿不到 DataContext，
        // 直接 RaiseEvent 会走到「找不到主机」的分支，等于什么都没改。
        OpenMenu(card, menu, colorMenu);

        var profile = card.DataContext as ConnectionProfile;
        var before = profile?.CardColor ?? string.Empty;
        var applied = "skipped";
        var hexAfter = string.Empty;

        if (profile is not null
            && colorMenu?.Items.OfType<MenuItem>()
                .FirstOrDefault(m => (m.Tag as string) == "#15803D") is { } green)
        {
            // 等价于用户点了这一项：走的是同一个 Click 处理器
            green.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            applied = profile.CardColor;
            hexAfter = profile.CardColorHex;

            profile.CardColor = before;
            SaveProfiles();
        }

        // 点完菜单会被关掉，重新展开一次，方便截图确认色块长什么样
        OpenMenu(card, menu, colorMenu);

        return string.Join('\n',
            "CARD_MENU=True",
            $"CARD_MENU_ITEMS={menu.Items.Count}",
            $"CARD_COLOR_PRESETS={presets}",
            $"CARD_COLOR_APPLIED={applied}",
            $"CARD_COLOR_HEX={hexAfter}");
    }

    /// <summary>自检用：把首页卡片上的右键菜单（含子菜单）收起来。</summary>
    internal void CloseMenusForTest()
    {
        if (Cards.Items.Count == 0
            || Cards.ItemContainerGenerator.ContainerFromIndex(0) is not DependencyObject container
            || FindDescendant<Border>(container) is not { } card
            || card.ContextMenu is not { } menu)
        {
            return;
        }

        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            item.IsSubmenuOpen = false;
        }

        menu.IsOpen = false;
    }

    private static void OpenMenu(FrameworkElement card, ContextMenu menu, MenuItem? submenu)    {
        menu.PlacementTarget = card;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
        menu.UpdateLayout();

        if (submenu is not null)
        {
            submenu.IsSubmenuOpen = true;
            menu.UpdateLayout();
        }
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }

            if (FindDescendant<T>(child) is { } deeper)
            {
                return deeper;
            }
        }

        return null;
    }
}
