using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoteDesk.Core.Models;

/// <summary>
/// 连接配置的持久化：%APPDATA%\RemoteDesk\profiles.json。
/// 写入采用「临时文件 + 原子替换」，避免半写坏文件。
/// </summary>
public sealed class ProfileStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        PropertyNameCaseInsensitive = true
    };

    public ProfileStore(string? filePath = null)
    {
        FilePath = filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "RemoteDesk",
            "profiles.json");
    }

    public string FilePath { get; }

    public List<ConnectionProfile> Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return new List<ConnectionProfile>();
            }

            var json = File.ReadAllText(FilePath);
            var doc = JsonSerializer.Deserialize<StoreDocument>(json, JsonOptions);
            var list = doc?.Connections ?? new List<ConnectionProfile>();
            foreach (var p in list)
            {
                p.AfterLoad();
            }

            return list;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // 配置损坏不应导致程序起不来：备份坏文件后返回空列表
            TryBackupCorruptFile();
            return new List<ConnectionProfile>();
        }
    }

    public void Save(IEnumerable<ConnectionProfile> profiles)
    {
        var dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var doc = new StoreDocument { Connections = profiles.ToList() };
        var json = JsonSerializer.Serialize(doc, JsonOptions);

        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, json);

        if (File.Exists(FilePath))
        {
            File.Replace(tmp, FilePath, null);
        }
        else
        {
            File.Move(tmp, FilePath);
        }
    }

    private void TryBackupCorruptFile()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return;
            }

            var backup = FilePath + $".corrupt-{DateTime.Now:yyyyMMddHHmmss}";
            File.Move(FilePath, backup);
        }
        catch (IOException)
        {
            // 备份失败就放弃，不影响主流程
        }
    }

    private sealed class StoreDocument
    {
        public int Version { get; set; } = 1;
        public List<ConnectionProfile> Connections { get; set; } = new();
    }
}
