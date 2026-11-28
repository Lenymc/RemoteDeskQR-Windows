using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using RemoteDesk.Core;
using RemoteDesk.Core.Models;
using RemoteDesk.Core.Tunnel;

namespace RemoteDesk.App.ViewModels;

public sealed record ProxyTypeOption(ProxyType Value, string Label);

public sealed record AudioOption(AudioRedirection Value, string Label);

public sealed record IntOption(int Value, string Label);

public sealed class MainViewModel : ObservableObject
{
    private readonly ProfileStore _store = new();
    private ConnectionProfile? _selectedProfile;
    private string _statusText = "就绪";
    private bool _isBusy;

    public MainViewModel()
    {
        Profiles = new ObservableCollection<ConnectionProfile>();
        Logs = new ObservableCollection<LogEntry>();

        ProxyTypeOptions = new[]
        {
            new ProxyTypeOption(ProxyType.None, "不使用代理（直连）"),
            new ProxyTypeOption(ProxyType.HttpConnect, "HTTP 代理（CONNECT 隧道）"),
            new ProxyTypeOption(ProxyType.Socks5, "SOCKS5 代理"),
            new ProxyTypeOption(ProxyType.Socks4, "SOCKS4 / SOCKS4a 代理")
        };

        AudioOptions = new[]
        {
            new AudioOption(AudioRedirection.PlayOnClient, "在本机播放"),
            new AudioOption(AudioRedirection.PlayOnRemote, "在远程计算机播放"),
            new AudioOption(AudioRedirection.None, "不播放")
        };

        ColorDepthOptions = new[]
        {
            new IntOption(32, "32 位（最高质量）"),
            new IntOption(24, "24 位"),
            new IntOption(16, "16 位"),
            new IntOption(15, "15 位")
        };

        ConnectionTypeOptions = new[]
        {
            new IntOption(7, "自动检测"),
            new IntOption(6, "LAN（10 Mbps 或更高）"),
            new IntOption(4, "高速宽带"),
            new IntOption(5, "WAN"),
            new IntOption(2, "低速宽带"),
            new IntOption(1, "调制解调器（56 kbps）"),
            new IntOption(3, "卫星")
        };
    }

    public ObservableCollection<ConnectionProfile> Profiles { get; }

    public ObservableCollection<LogEntry> Logs { get; }

    public IReadOnlyList<ProxyTypeOption> ProxyTypeOptions { get; }

    public IReadOnlyList<AudioOption> AudioOptions { get; }

    public IReadOnlyList<IntOption> ColorDepthOptions { get; }

    public IReadOnlyList<IntOption> ConnectionTypeOptions { get; }

    public ConnectionProfile? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (Set(ref _selectedProfile, value))
            {
                Raise(nameof(HasSelection));
            }
        }
    }

    public bool HasSelection => _selectedProfile is not null;

    public string StatusText
    {
        get => _statusText;
        set => Set(ref _statusText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (Set(ref _isBusy, value))
            {
                Raise(nameof(IsNotBusy));
            }
        }
    }

    public bool IsNotBusy => !_isBusy;

    public string ConfigFilePath => _store.FilePath;

    public void Load()
    {
        var list = _store.Load();
        Profiles.Clear();
        foreach (var profile in list)
        {
            Profiles.Add(profile);
        }

        if (Profiles.Count == 0)
        {
            var fresh = CreateNewProfile("我的远程主机");
            Profiles.Add(fresh);
        }

        // 兼容旧配置：没有回环地址的补一个，避免所有连接挤在 127.0.0.1 上共用一份凭据
        EnsureLoopbackAddresses();

        SelectedProfile = Profiles[0];
    }

    /// <summary>给尚未分配回环地址的连接补分配，保证条目唯一。</summary>
    private void EnsureLoopbackAddresses()
    {
        var assigned = new List<string?>();
        foreach (var profile in Profiles)
        {
            if (LoopbackAddressPool.IsValid(profile.LoopbackAddress))
            {
                assigned.Add(profile.LoopbackAddress);
            }
        }

        foreach (var profile in Profiles)
        {
            if (LoopbackAddressPool.IsValid(profile.LoopbackAddress))
            {
                continue;
            }

            var address = LoopbackAddressPool.Allocate(assigned);
            profile.LoopbackAddress = address;
            assigned.Add(address);
        }
    }

    /// <summary>为新建/复制的连接分配一个未被占用的回环地址。</summary>
    public string AllocateLoopbackAddress()
        => LoopbackAddressPool.Allocate(Profiles.Select(p => p.LoopbackAddress));

    public void Save()
    {
        try
        {
            _store.Save(Profiles);
        }
        catch (Exception ex)
        {
            Log(TunnelLogLevel.Error, $"保存配置失败：{ex.Message}");
        }
    }

    public ConnectionProfile CreateNewProfile(string? name = null)
    {
        var index = Profiles.Count + 1;
        return new ConnectionProfile
        {
            Name = name ?? $"连接 {index}",
            Host = string.Empty,
            Port = 3389,
            LoopbackAddress = AllocateLoopbackAddress(),
            Proxy = new ProxySettings
            {
                Type = ProxyType.None,
                Host = "127.0.0.1",
                Port = 1080,
                ConnectTimeoutSeconds = 15
            },
            Options = new RdpOptions()
        };
    }

    private readonly object _logFileLock = new();

    /// <summary>
    /// 界面日志只在内存里，另一台电脑出现「白屏 / 一直正在连接」时拿不到证据。
    /// 这里同步落一份到 %APPDATA%\RemoteDesk\logs\yyyy-MM-dd.log，
    /// 点状态栏「打开配置目录」即可取回；写失败不影响主流程。
    /// </summary>
    public void Log(TunnelLogLevel level, string message)
    {
        var stamp = DateTime.Now;

        OnUi(() =>
        {
            Logs.Add(new LogEntry { Level = level, Message = message });
            while (Logs.Count > 800)
            {
                Logs.RemoveAt(0);
            }

            StatusText = message;
        });

        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "RemoteDesk", "logs");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, $"{stamp:yyyy-MM-dd}.log");
            var line = $"{stamp:HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}";

            lock (_logFileLock)
            {
                File.AppendAllText(file, line, Encoding.UTF8);
            }
        }
        catch (Exception)
        {
            // 只读目录 / 磁盘满等都不该让连接流程崩掉
        }
    }

    public void ClearLogs() => OnUi(() => Logs.Clear());

    private static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.Invoke(action);
        }
    }
}
