using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using RemoteDesk.App.ViewModels;
using RemoteDesk.Core.Models;

namespace RemoteDesk.App.Views;

/// <summary>连接配置表单（目标〔含代理〕/ 显示 / 重定向 / 高级）。</summary>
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

    /// <summary>点「保存」：由主窗口落盘并收起配置页。</summary>
    public event EventHandler? SaveRequested;

    /// <summary>点「取消」：由主窗口把配置恢复成进入编辑时的样子并收起配置页。</summary>
    public event EventHandler? CancelRequested;

    /// <summary>配置对象被整体换过值（例如「取消」恢复快照）后，把不走绑定的控件刷新一遍。</summary>
    public void RefreshFromModel() => SyncPasswordBoxes();

    private void OnSaveClick(object sender, RoutedEventArgs e)
        => SaveRequested?.Invoke(this, EventArgs.Empty);

    private void OnCancelClick(object sender, RoutedEventArgs e)
        => CancelRequested?.Invoke(this, EventArgs.Empty);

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
            var targetPwd = _vm?.SelectedProfile?.Password ?? string.Empty;
            var proxyPwd = _vm?.SelectedProfile?.Proxy.Password ?? string.Empty;
            TargetPasswordBox.Password = targetPwd;
            ProxyPasswordBox.Password = proxyPwd;

            // 换配置时一律回到密码态，避免上一条的明文残留
            TargetPasswordReveal.Text = targetPwd;
            TargetPasswordReveal.Visibility = Visibility.Collapsed;
            TargetPasswordBox.Visibility = Visibility.Visible;
            TargetEyeToggle.IsChecked = false;
            TargetEyeToggle.ToolTip = "显示密码";

            ProxyPasswordReveal.Text = proxyPwd;
            ProxyPasswordReveal.Visibility = Visibility.Collapsed;
            ProxyPasswordBox.Visibility = Visibility.Visible;
            ProxyEyeToggle.IsChecked = false;
            ProxyEyeToggle.ToolTip = "显示密码";
        }
        finally
        {
            _syncingPassword = false;
        }

        SyncProxySource();
        SyncWakeRelay();
    }

    // ================= 唤醒中继 =================

    /// <summary>重建中继下拉项并按主机里记的 RelayId 反推选中项（不留旧下标）。</summary>
    private void SyncWakeRelay()
    {
        var profile = _vm?.SelectedProfile;
        if (profile is null)
        {
            return;
        }

        var relays = WakeRelaySettings.GlobalRelays;
        WakeRelayBox.ItemsSource = relays.ToList();
        var id = string.IsNullOrWhiteSpace(profile.WakeOnLan.RelayId)
            ? relays.FirstOrDefault()?.Id ?? string.Empty
            : profile.WakeOnLan.RelayId;
        WakeRelayBox.SelectedValue = id;

        var relay = WakeRelaySettings.FindRelay(id);
        WakeRelayReadonlyPanel.Visibility = relay is null ? Visibility.Collapsed : Visibility.Visible;
        WakeRelayText.Text = relay?.Summary ?? "未配置唤醒中继，请先到「全局设置」添加";
    }

    /// <summary>中继列表增删或字段改动后由主窗口调用，刷新下拉与只读摘要。</summary>
    public void RefreshWakeRelays()
    {
        if (!WakeRelayBox.IsDropDownOpen)
        {
            SyncWakeRelay();
        }
    }

    private void OnWakeRelayChanged(object sender, SelectionChangedEventArgs e)
    {
        var profile = _vm?.SelectedProfile;
        if (profile is null || WakeRelayBox.SelectedValue is not string id)
        {
            return;
        }

        profile.WakeOnLan.RelayId = id;
        var relay = WakeRelaySettings.FindRelay(id);
        WakeRelayText.Text = relay?.Summary ?? "未配置唤醒中继，请先到「全局设置」添加";
    }

    // ================= 代理来源（全局 / 自定义） =================

    /// <summary>把表单同步成当前主机的代理来源：全局模式下自定义配置整体收起。</summary>
    private void SyncProxySource()
    {
        _syncingProxySource = true;
        try
        {
            RebuildProxySourceItems();
            UpdateProxySourceUi();
        }
        finally
        {
            _syncingProxySource = false;
        }
    }

    /// <summary>
    /// 全局代理增删、或名称 / 类型 / 地址改过之后由主窗口调用：重建下拉项与只读展示。
    /// 选中项一律按主机里记的 UseGlobalProxy / GlobalProxyId 反推，不留旧下标
    /// （删掉一条之后旧下标会指到别的代理上）。下拉正展开时跳过，免得用户点一半被抽走。
    /// </summary>
    public void RefreshProxySources()
    {
        if (ProxySourceBox.IsDropDownOpen)
        {
            return;
        }

        SyncProxySource();
    }

    /// <summary>
    /// 下拉项：第一项「自定义代理配置」，后面按 UiState.GlobalProxies 逐条列出来
    /// （标签 = 全局代理名称 + 摘要）。选中项由主机的 UseGlobalProxy / GlobalProxyId 反推。
    /// </summary>
    private void RebuildProxySourceItems()
    {
        var globals = ProxySettings.GlobalProxies;

        ProxySourceBox.Items.Clear();
        ProxySourceBox.Items.Add(new ComboBoxItem { Content = "自定义代理配置", Tag = "custom" });

        for (var i = 0; i < globals.Count; i++)
        {
            var proxy = globals[i];
            ProxySourceBox.Items.Add(new ComboBoxItem
            {
                // 名称优先（留空时 DisplayName 自动退回「全局代理 N」）
                Content = $"{proxy.DisplayName}（{proxy.Summary}）",
                Tag = proxy.Id
            });
        }

        var profile = _vm?.SelectedProfile;
        if (profile is not { UseGlobalProxy: true })
        {
            ProxySourceBox.SelectedIndex = 0;
            return;
        }

        // 用实际生效的那条反推下标：Id 为空或已失效时 FindGlobal 会退回第一条
        var effective = ProxySettings.FindGlobal(profile.GlobalProxyId);
        var index = 0;
        for (var i = 0; i < globals.Count; i++)
        {
            if (ReferenceEquals(globals[i], effective))
            {
                index = i + 1;
                break;
            }
        }

        ProxySourceBox.SelectedIndex = index;
    }

    /// <summary>自检用：读出「代理来源」下拉里每一行的文字（确认显示的是全局代理名称，而不是序号）。</summary>
    internal IReadOnlyList<string> ProxySourceTexts =>
        ProxySourceBox.Items.OfType<ComboBoxItem>()
            .Select(item => item.Content?.ToString() ?? string.Empty)
            .ToList();

    /// <summary>自检用：展开 / 收起「代理来源」下拉，便于截图核对。</summary>
    internal void SetProxySourceDropDown(bool open) => ProxySourceBox.IsDropDownOpen = open;

    private void UpdateProxySourceUi()
    {
        var useGlobal = ProxySourceBox.SelectedIndex > 0;
        CustomProxyPanel.Visibility = useGlobal ? Visibility.Collapsed : Visibility.Visible;
        GlobalProxyPanel.Visibility = useGlobal ? Visibility.Visible : Visibility.Collapsed;

        if (!useGlobal)
        {
            return;
        }

        // 走全局代理时展示选中的那条（只读）：真正要改去顶栏「全局设置」
        var profile = _vm?.SelectedProfile;
        if (profile is null || ProxySettings.FindGlobal(profile.GlobalProxyId) is not { } g)
        {
            GlobalProxyNameText.Text = "全局代理配置";
            GlobalProxyTypeText.Text = "全局代理配置暂不可读，请打开顶栏「全局设置」查看。";
            GlobalProxyAddressText.Text = string.Empty;
            GlobalProxyAccountText.Text = string.Empty;
            return;
        }

        GlobalProxyNameText.Text = $"{g.DisplayName}（只读，在「全局设置」里修改）";

        var typeLabel = _vm?.ProxyTypeOptions?.FirstOrDefault(o => Equals(o.Value, g.Type))?.Label ?? g.Type.ToString();
        GlobalProxyTypeText.Text = "代理类型：" + (g.IsProxyEnabled ? typeLabel : "不使用代理（直连）");
        GlobalProxyAddressText.Text = g.IsProxyEnabled
            ? $"代理服务器：{g.Host}:{g.Port}"
            : "代理服务器：—";
        GlobalProxyAccountText.Text = g.IsProxyEnabled
            ? "账号：" + (string.IsNullOrEmpty(g.UserName) ? "（空）" : g.UserName)
                + "；密码：" + (string.IsNullOrEmpty(g.Password) ? "未设置" : "已设置")
            : "账号 / 密码：—";
    }

    private void OnProxySourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingProxySource || _vm?.SelectedProfile is not { } profile)
        {
            return;
        }

        var index = ProxySourceBox.SelectedIndex;
        var useGlobal = index > 0;
        var globals = ProxySettings.GlobalProxies;
        var proxyId = useGlobal && index - 1 < globals.Count ? globals[index - 1].Id : string.Empty;

        if (profile.UseGlobalProxy != useGlobal || profile.GlobalProxyId != proxyId)
        {
            profile.UseGlobalProxy = useGlobal;
            profile.GlobalProxyId = proxyId;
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

    // ================= 密码明文切换（小眼睛） =================

    private void OnTargetEyeClicked(object sender, RoutedEventArgs e)
        => TogglePasswordVisibility(TargetPasswordBox, TargetPasswordReveal, TargetEyeToggle);

    private void OnProxyEyeClicked(object sender, RoutedEventArgs e)
        => TogglePasswordVisibility(ProxyPasswordBox, ProxyPasswordReveal, ProxyEyeToggle);

    /// <summary>点小眼睛：明文态与密码态互相切换，两边内容保持同步。</summary>
    private void TogglePasswordVisibility(PasswordBox box, TextBox reveal, ToggleButton toggle)
    {
        _syncingPassword = true;
        try
        {
            if (toggle.IsChecked == true)
            {
                reveal.Text = box.Password;
                reveal.Visibility = Visibility.Visible;
                box.Visibility = Visibility.Collapsed;
                toggle.ToolTip = "隐藏密码";
            }
            else
            {
                box.Password = reveal.Text;
                box.Visibility = Visibility.Visible;
                reveal.Visibility = Visibility.Collapsed;
                toggle.ToolTip = "显示密码";
            }
        }
        finally
        {
            _syncingPassword = false;
        }
    }

    private void OnTargetPasswordRevealChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingPassword)
        {
            return;
        }

        if (_vm?.SelectedProfile is { } profile)
        {
            profile.Password = TargetPasswordReveal.Text;
        }
    }

    private void OnProxyPasswordRevealChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingPassword)
        {
            return;
        }

        if (_vm?.SelectedProfile is { } profile)
        {
            profile.Proxy.Password = ProxyPasswordReveal.Text;
        }
    }

    private void OnOpenExternalClick(object sender, RoutedEventArgs e)
        => OpenExternalRequested?.Invoke(this, EventArgs.Empty);
}
