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

    private void OnCardsMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || FindProfile(e.OriginalSource) is not { } profile)
        {
            return;
        }

        ConnectRequested?.Invoke(this, profile);
        e.Handled = true;
    }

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

    private void OnNewClick(object sender, RoutedEventArgs e) => CreateRequested?.Invoke(this, EventArgs.Empty);
}
