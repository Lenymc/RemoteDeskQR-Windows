using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using RemoteDesk.App.ViewModels;
using RemoteDesk.Core.Models;
using RemoteDesk.Core.Security;
using RemoteDesk.Core.Tunnel;

namespace RemoteDesk.App.Views;

/// <summary>连接配置表单（目标 / 代理 / 显示 / 重定向 / 高级）。</summary>
public partial class ProfileEditor : UserControl
{
    private MainViewModel? _vm;
    private bool _syncingPassword;
    private bool _syncingProxySource;

    public ProfileEditor()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>请求用系统 mstsc 在新窗口打开当前连接（备选方案）。</summary>
    public event EventHandler? OpenExternalRequested;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _vm = DataContext as MainViewModel;

        if (_vm is not null)
        {
            _vm.PropertyChanged += OnViewModelPropertyChanged;
        }

        SyncPasswordBoxes();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedProfile))
        {
            SyncPasswordBoxes();
        }
    }

    private void SyncPasswordBoxes()
    {
        _syncingPassword = true;
        try
        {
            TargetPasswordBox.Password = _vm?.SelectedProfile?.Password ?? string.Empty;
            ProxyPasswordBox.Password = _vm?.SelectedProfile?.Proxy.Password ?? string.Empty;
        }
        finally
        {
            _syncingPassword = false;
        }

        SyncProxySource();
    }

    // ================= 代理来源（全局 / 自定义） =================

    /// <summary>把表单同步成当前主机的代理来源：全局模式下自定义配置整体收起。</summary>
    private void SyncProxySource()
    {
        _syncingProxySource = true;
        try
        {
            ProxySourceBox.SelectedIndex = _vm?.SelectedProfile is { UseGlobalProxy: true } ? 1 : 0;
            UpdateProxySourceUi();
        }
        finally
        {
            _syncingProxySource = false;
        }
    }

    private void UpdateProxySourceUi()
    {
        var useGlobal = ProxySourceBox.SelectedIndex == 1;
        CustomProxyPanel.Visibility = useGlobal ? Visibility.Collapsed : Visibility.Visible;
        GlobalProxyHint.Visibility = useGlobal ? Visibility.Visible : Visibility.Collapsed;
        GlobalProxyPanel.Visibility = useGlobal ? Visibility.Visible : Visibility.Collapsed;

        if (!useGlobal)
        {
            return;
        }

        // 走全局代理时展示全局配置（只读）：真正要改去顶栏「全局设置」
        if (ProxySettings.GlobalFallback is not { } g)
        {
            GlobalProxyHint.Text = "全局代理配置暂不可读，请打开顶栏「全局设置」查看。";
            return;
        }

        var typeLabel = _vm?.ProxyTypeOptions?.FirstOrDefault(o => Equals(o.Value, g.Type))?.Label ?? g.Type.ToString();
        GlobalProxyTypeText.Text = "代理类型：" + (g.IsProxyEnabled ? typeLabel : "不使用代理（直连）");
        GlobalProxyAddressText.Text = g.IsProxyEnabled
            ? $"代理服务器：{g.Host}:{g.Port}"
            : "代理服务器：—";
        GlobalProxyAccountText.Text = g.IsProxyEnabled
            ? "账号：" + (string.IsNullOrEmpty(g.UserName) ? "（空）" : g.UserName)
                + "；密码：" + (string.IsNullOrEmpty(g.Password) ? "未设置" : "已设置")
            : "账号 / 密码：—";
        GlobalProxyRemoteDnsText.Text = g.IsProxyEnabled
            ? "由代理解析目标域名：" + (g.RemoteDns ? "开" : "关")
            : "由代理解析目标域名：—";
        GlobalProxyTimeoutText.Text = $"连接超时：{g.ConnectTimeoutSeconds} 秒";
    }

    private void OnProxySourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingProxySource || _vm?.SelectedProfile is not { } profile)
        {
            return;
        }

        var useGlobal = ProxySourceBox.SelectedIndex == 1;
        if (profile.UseGlobalProxy != useGlobal)
        {
            profile.UseGlobalProxy = useGlobal;
            _vm.Save();
        }

        UpdateProxySourceUi();
    }

    private void OnTargetPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingPassword)
        {
            return;
        }

        if (_vm?.SelectedProfile is { } profile)
        {
            profile.Password = TargetPasswordBox.Password;
        }
    }

    private void OnProxyPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingPassword)
        {
            return;
        }

        if (_vm?.SelectedProfile is { } profile)
        {
            profile.Proxy.Password = ProxyPasswordBox.Password;
        }
    }

    private void OnClearCredentialClick(object sender, RoutedEventArgs e)
    {
        if (_vm?.SelectedProfile is not { } profile)
        {
            return;
        }

        var target = profile.CredentialTarget;

        if (!WindowsCredentialStore.RdpCredentialExists(profile.EffectiveLoopbackAddress))
        {
            MessageBox.Show($"本机没有找到凭据条目 {target}。", "清除凭据",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show(
                $"要删除本机保存的凭据 {target} 吗？\n\n删除后用系统 mstsc 打开时会重新提示输入密码。",
                "清除凭据", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        if (WindowsCredentialStore.DeleteRdpCredential(profile.EffectiveLoopbackAddress))
        {
            _vm.Log(TunnelLogLevel.Info, $"已删除 Windows 凭据 {target}。");
        }
        else
        {
            _vm.Log(TunnelLogLevel.Error, $"删除 Windows 凭据 {target} 失败。");
        }
    }

    private void OnOpenExternalClick(object sender, RoutedEventArgs e)
        => OpenExternalRequested?.Invoke(this, EventArgs.Empty);
}
