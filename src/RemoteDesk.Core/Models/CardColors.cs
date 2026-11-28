namespace RemoteDesk.Core.Models;

/// <summary>
/// 首页九宫格卡片背景色的调色板，以及「按主机 Id 稳定取色」的逻辑。
/// 为什么用自带的 FNV-1a 而不是 string.GetHashCode()：后者每次进程启动都会加盐，
/// 同一台主机的颜色会跟着变；这里要的是「同一台主机永远是同一个颜色」。
/// 调色板全是中深色，卡片上的文字统一用白色才看得清。
/// </summary>
public static class CardColors
{
    /// <summary>自动取色时用的候选颜色（也是右键菜单里的预设色）。</summary>
    public static readonly string[] Palette =
    [
        "#1D4ED8", // 蓝
        "#4338CA", // 靛
        "#6D28D9", // 紫
        "#A21CAF", // 品红
        "#BE185D", // 玫红
        "#B91C1C", // 红
        "#C2410C", // 橙
        "#B45309", // 琥珀
        "#15803D", // 绿
        "#0F766E", // 青绿
        "#0E7490", // 青
        "#334155", // 石板灰
    ];

    /// <summary>把配置里的颜色算成最终要用的 #RRGGBB：自填的合法色优先，否则按 Id 取一个。</summary>
    public static string Resolve(string? custom, string? id)
    {
        if (TryNormalize(custom, out var hex))
        {
            return hex;
        }

        var hash = 2166136261u;
        foreach (var ch in id ?? string.Empty)
        {
            hash ^= ch;
            hash *= 16777619u;
        }

        return Palette[(int)(hash % (uint)Palette.Length)];
    }

    /// <summary>校验并规范成 #RRGGBB（大小写统一、可接受 #RGB 简写）。</summary>
    public static bool TryNormalize(string? text, out string hex)
    {
        hex = string.Empty;
        var raw = text?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        if (raw.StartsWith('#'))
        {
            raw = raw[1..];
        }

        if (raw.Length == 3)
        {
            raw = string.Concat(raw[0], raw[0], raw[1], raw[1], raw[2], raw[2]);
        }

        if (raw.Length != 6 || !raw.All(Uri.IsHexDigit))
        {
            return false;
        }

        hex = "#" + raw.ToUpperInvariant();
        return true;
    }
}
