using System.IO;
using System.Text.Json;

namespace RemoteDesk.App;

/// <summary>
/// 界面状态：侧栏宽度、悬浮气泡位置/透明度、主窗口位置与尺寸。
/// 与连接配置分开存，避免把纯外观偏好混进 profiles.json。
/// 文件：%APPDATA%\RemoteDesk\ui.json。读写失败一律静默降级，不影响启动。
/// </summary>
internal sealed class UiState
{
    public const double DefaultSidebarWidth = 272;

    public double SidebarWidth { get; set; } = DefaultSidebarWidth;

    /// <summary>全屏气泡贴哪条边（默认右边）。</summary>
    public bool BubbleOnLeft { get; set; }

    /// <summary>全屏气泡竖直位置，按屏幕高度的比例存，换显示器也能落在相对位置。</summary>
    public double BubbleTopRatio { get; set; } = 0.5;

    /// <summary>气泡的 alpha 系数（0.1 ~ 1.0，等于 1 - 面板上的透明度），在气泡面板里可调。</summary>
    public double BubbleOpacity { get; set; } = 0.5;

    // ---- 主窗口位置与尺寸 ----
    // 全部可空：老版本的 ui.json 里没有这几个字段，反序列化后就是 null，
    // 这时应当沿用 XAML 里的默认尺寸 + CenterScreen，而不是被 0 拽到左上角。
    // 存的永远是「还原态」矩形（最大化时存 RestoreBounds），这样下次最大化/还原都还对得上。

    public double? WindowLeft { get; set; }

    public double? WindowTop { get; set; }

    public double? WindowWidth { get; set; }

    public double? WindowHeight { get; set; }

    /// <summary>关闭时窗口是不是处于系统最大化（不是程序自己的「最大化布局」）。</summary>
    public bool WindowMaximized { get; set; }

    // ---- 全局快捷键 ----
    // 存成 "Ctrl+Alt+M" 这种文本，方便手改也方便跨机器搬。
    // 空串 = 这条功能不设热键；老版本 ui.json 里没有这两个字段时保持下面的默认值。

    public const string DefaultMinimizeHotkey = "Ctrl+Alt+M";

    public const string DefaultEscapeHotkey = "Ctrl+Alt+Break";

    /// <summary>最小化 / 恢复主窗口（全局，全屏里也管用）。</summary>
    public string MinimizeHotkey { get; set; } = DefaultMinimizeHotkey;

    /// <summary>退出全屏 / 退出最大化布局（默认沿用 mstsc 的 Ctrl+Alt+Break）。</summary>
    public string EscapeHotkey { get; set; } = DefaultEscapeHotkey;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RemoteDesk",
        "ui.json");

    public static UiState Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return new UiState();
            }

            var state = JsonSerializer.Deserialize<UiState>(File.ReadAllText(FilePath));
            return state ?? new UiState();
        }
        catch (Exception)
        {
            return new UiState();
        }
    }

    public void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch (Exception)
        {
            // 记不住宽度不算故障
        }
    }
}
