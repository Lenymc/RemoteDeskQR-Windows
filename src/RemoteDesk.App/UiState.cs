using System.IO;
using System.Text.Json;

namespace RemoteDesk.App;

/// <summary>
/// 界面状态（目前只有侧栏宽度）。与连接配置分开存，避免把纯外观偏好混进 profiles.json。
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

    /// <summary>气泡不透明度（0.2 ~ 1.0），在气泡面板里可调。</summary>
    public double BubbleOpacity { get; set; } = 0.5;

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
