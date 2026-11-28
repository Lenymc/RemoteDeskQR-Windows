using System.Text.Json.Serialization;

namespace RemoteDesk.Core.Models;

/// <summary>音频重定向方向，对应 .rdp 的 audiomode。</summary>
public enum AudioRedirection
{
    PlayOnClient = 0,
    PlayOnRemote = 1,
    None = 2
}

/// <summary>
/// 显示、重定向与高级选项，最终映射为 .rdp 文件里的配置项。
/// 这里的每一项都直接对应系统远程桌面客户端（mstsc）的原生能力，
/// 因此界面上开什么，连上去的行为就和原生 mstsc 完全一致。
/// </summary>
public sealed class RdpOptions : ObservableObject
{
    private int _desktopWidth = 1920;
    private int _desktopHeight = 1080;
    private bool _fullScreen;
    private bool _useMultiMon;
    private int _colorDepth = 32;
    private bool _dynamicResolution = true;
    private int _scalePercent = 100;
    private string _selectedMonitors = string.Empty;

    private bool _redirectClipboard = true;
    private bool _redirectPrinters;
    private bool _redirectSmartCards;
    private bool _redirectComPorts;
    private bool _redirectPosDevices;
    private bool _redirectDrives;
    private string _driveList = string.Empty;
    private AudioRedirection _audio = AudioRedirection.PlayOnClient;
    private bool _audioCapture;

    private bool _ignoreServerCertificate = true;
    private bool _enableNla = true;
    private int _connectionType = 7;
    private bool _autoReconnect = true;
    private bool _desktopComposition = true;
    private bool _fontSmoothing = true;
    private bool _wallpaper = true;
    private bool _showFullWindowDrag = true;
    private bool _menuAnimations = true;
    private bool _themes = true;
    private string _alternateShell = string.Empty;
    private string _shellWorkingDirectory = string.Empty;

    public int DesktopWidth
    {
        get => _desktopWidth;
        set => Set(ref _desktopWidth, Math.Clamp(value, 200, 16384));
    }

    public int DesktopHeight
    {
        get => _desktopHeight;
        set => Set(ref _desktopHeight, Math.Clamp(value, 200, 16384));
    }

    public bool FullScreen
    {
        get => _fullScreen;
        set => Set(ref _fullScreen, value);
    }

    public bool UseMultiMon
    {
        get => _useMultiMon;
        set => Set(ref _useMultiMon, value);
    }

    public int ColorDepth
    {
        get => _colorDepth;
        set => Set(ref _colorDepth, value is 15 or 16 or 24 or 32 ? value : 32);
    }

    /// <summary>动态分辨率：窗口缩放时远端分辨率跟着变。</summary>
    public bool DynamicResolution
    {
        get => _dynamicResolution;
        set => Set(ref _dynamicResolution, value);
    }

    /// <summary>
    /// 远程缩放档位（100 / 125 / 150 / 175）。对齐 Android 版的 desktopScale：
    /// 属于建链期协商项，连接建立后无法热切换，所以改档位要重连。
    /// 实现方式是按倍率缩小「请求的远端桌面尺寸」，控件再用 SmartSizing 铺满窗口，
    /// 视觉上即为放大；100 表示不缩放。
    /// </summary>
    public int ScalePercent
    {
        get => _scalePercent;
        set => Set(ref _scalePercent, value is 100 or 125 or 150 or 175 ? value : 100);
    }

    /// <summary>多显示器时的显示器编号，例如 "0,1"。留空表示全部。</summary>
    public string SelectedMonitors
    {
        get => _selectedMonitors;
        set => Set(ref _selectedMonitors, value ?? string.Empty);
    }

    public bool RedirectClipboard
    {
        get => _redirectClipboard;
        set => Set(ref _redirectClipboard, value);
    }

    public bool RedirectPrinters
    {
        get => _redirectPrinters;
        set => Set(ref _redirectPrinters, value);
    }

    public bool RedirectSmartCards
    {
        get => _redirectSmartCards;
        set => Set(ref _redirectSmartCards, value);
    }

    public bool RedirectComPorts
    {
        get => _redirectComPorts;
        set => Set(ref _redirectComPorts, value);
    }

    public bool RedirectPosDevices
    {
        get => _redirectPosDevices;
        set => Set(ref _redirectPosDevices, value);
    }

    public bool RedirectDrives
    {
        get => _redirectDrives;
        set => Set(ref _redirectDrives, value);
    }

    /// <summary>要重定向的盘符，例如 "C,D"；留空表示全部。</summary>
    public string DriveList
    {
        get => _driveList;
        set => Set(ref _driveList, value ?? string.Empty);
    }

    public AudioRedirection Audio
    {
        get => _audio;
        set => Set(ref _audio, value);
    }

    /// <summary>音频录制重定向（把本机麦克风带到远端）。</summary>
    public bool AudioCapture
    {
        get => _audioCapture;
        set => Set(ref _audioCapture, value);
    }

    /// <summary>
    /// 忽略服务器证书不匹配（因为隧道入口是 127.0.0.1，而证书 CN 是真实主机名，
    /// 不忽略就会每次弹证书警告）。对应 authentication level:i:0。
    /// </summary>
    public bool IgnoreServerCertificate
    {
        get => _ignoreServerCertificate;
        set => Set(ref _ignoreServerCertificate, value);
    }

    /// <summary>网络级别身份验证（CredSSP）。域环境下建议保持开启。</summary>
    public bool EnableNla
    {
        get => _enableNla;
        set => Set(ref _enableNla, value);
    }

    /// <summary>连接类型，1=Modem 2=低速宽带 3=卫星 4=高速宽带 5=WAN 6=LAN 7=自动检测。</summary>
    public int ConnectionType
    {
        get => _connectionType;
        set => Set(ref _connectionType, Math.Clamp(value, 1, 7));
    }

    public bool AutoReconnect
    {
        get => _autoReconnect;
        set => Set(ref _autoReconnect, value);
    }

    public bool DesktopComposition
    {
        get => _desktopComposition;
        set => Set(ref _desktopComposition, value);
    }

    public bool FontSmoothing
    {
        get => _fontSmoothing;
        set => Set(ref _fontSmoothing, value);
    }

    public bool Wallpaper
    {
        get => _wallpaper;
        set => Set(ref _wallpaper, value);
    }

    public bool ShowFullWindowDrag
    {
        get => _showFullWindowDrag;
        set => Set(ref _showFullWindowDrag, value);
    }

    public bool MenuAnimations
    {
        get => _menuAnimations;
        set => Set(ref _menuAnimations, value);
    }

    public bool Themes
    {
        get => _themes;
        set => Set(ref _themes, value);
    }

    /// <summary>
    /// 「桌面体验」的位掩码。
    ///
    /// 新版 mstscax 控件已经不再单独暴露 DisableWallpaper / DisableThemes /
    /// AllowFontSmoothing 这些属性，它们统一收进了 PerformanceFlags；
    /// .rdp 文件里的 performanceflags:i:0x... 也是同一个值。
    /// 位定义见 MS-RDPBCGR 2.2.1.11。
    /// </summary>
    [JsonIgnore]
    public int PerformanceFlags
    {
        get
        {
            var flags = 0;
            if (!Wallpaper) flags |= 0x0001;             // PERF_DISABLE_WALLPAPER
            if (!ShowFullWindowDrag) flags |= 0x0002;    // PERF_DISABLE_FULLWINDOWDRAG
            if (!MenuAnimations) flags |= 0x0004;        // PERF_DISABLE_MENUANIMATIONS
            if (!Themes) flags |= 0x0008;                // PERF_DISABLE_THEMING
            if (FontSmoothing) flags |= 0x0080;          // PERF_ENABLE_FONT_SMOOTHING
            if (DesktopComposition) flags |= 0x0100;     // PERF_ENABLE_DESKTOP_COMPOSITION
            return flags;
        }
    }

    /// <summary>RemoteApp 方式启动时指定的程序（留空 = 完整桌面）。</summary>
    public string AlternateShell
    {
        get => _alternateShell;
        set => Set(ref _alternateShell, value ?? string.Empty);
    }

    public string ShellWorkingDirectory
    {
        get => _shellWorkingDirectory;
        set => Set(ref _shellWorkingDirectory, value ?? string.Empty);
    }

    public RdpOptions Clone() => (RdpOptions)MemberwiseClone();

    [JsonIgnore]
    public string ResolutionText => $"{DesktopWidth} × {DesktopHeight}";
}
