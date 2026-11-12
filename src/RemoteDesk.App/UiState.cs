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
