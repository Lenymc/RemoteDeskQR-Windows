using System.Windows.Input;

namespace RemoteDesk.App;

/// <summary>RegisterHotKey 用的修饰键位（值直接对应 Win32 的 MOD_*）。</summary>
[Flags]
internal enum HotkeyModifiers : uint
{
    None = 0,
    Alt = 0x0001,
    Control = 0x0002,
    Shift = 0x0004,
    Win = 0x0008
}

/// <summary>
/// 一条全局快捷键（修饰键 + 主键），负责「显示成人能看的字符串」和「从字符串读回来」。
/// 存进 ui.json 的是 <c>Ctrl+Alt+M</c> 这种形式，换机器也认；空串表示这条功能不设热键。
/// </summary>
internal sealed class HotkeyBinding
{
    public HotkeyModifiers Modifiers { get; init; } = HotkeyModifiers.None;

    public Key Key { get; init; } = Key.None;

    public bool IsEmpty => Modifiers == HotkeyModifiers.None || Key == Key.None;

    /// <summary>
    /// 必须带 Ctrl / Alt / Win 之一。只按 Shift+字母、或者干脆单键，会把正常输入抢走，
    /// 这里直接判为无效，免得用户录出一个「打字就最小化」的键。
    /// </summary>
    public bool IsUsable =>
        !IsEmpty && (Modifiers & (HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Win)) != 0;

    public uint VirtualKey => Key == Key.None ? 0u : (uint)KeyInterop.VirtualKeyFromKey(Key);

    public uint ModifierBits => (uint)Modifiers;

    /// <summary>写进配置的形态：没设就是空串（空串代表「这条功能不要热键」）。</summary>
    public string ToSettingString() => IsEmpty ? string.Empty : ToString();

    public override string ToString()
    {
        if (IsEmpty)
        {
            return "未设置";
        }

        var parts = new List<string>(4);
        if (Modifiers.HasFlag(HotkeyModifiers.Control))
        {
            parts.Add("Ctrl");
        }

        if (Modifiers.HasFlag(HotkeyModifiers.Alt))
        {
            parts.Add("Alt");
        }

        if (Modifiers.HasFlag(HotkeyModifiers.Shift))
        {
            parts.Add("Shift");
        }

        if (Modifiers.HasFlag(HotkeyModifiers.Win))
        {
            parts.Add("Win");
        }

        parts.Add(KeyName(Key));
        return string.Join('+', parts);
    }

    /// <summary>解析 "Ctrl+Alt+M"；认不出来就返回 null（调用方回落到默认值）。</summary>
    public static HotkeyBinding? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var pieces = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (pieces.Length < 2)
        {
            return null;
        }

        var modifiers = HotkeyModifiers.None;
        for (var i = 0; i < pieces.Length - 1; i++)
        {
            switch (pieces[i].ToLowerInvariant())
            {
                case "ctrl":
                case "control":
                    modifiers |= HotkeyModifiers.Control;
                    break;
                case "alt":
                    modifiers |= HotkeyModifiers.Alt;
                    break;
                case "shift":
                    modifiers |= HotkeyModifiers.Shift;
                    break;
                case "win":
                case "meta":
                    modifiers |= HotkeyModifiers.Win;
                    break;
                default:
                    return null;
            }
        }

        var key = ParseKey(pieces[^1]);
        return key == Key.None ? null : new HotkeyBinding { Modifiers = modifiers, Key = key };
    }

    /// <summary>从当前键盘状态拼一条：录制时用，小键盘和主键盘上同一个字符算不同键，按各自的 VK 区分。</summary>
    public static HotkeyBinding FromKeyboard(Key key, ModifierKeys modifiers)
    {
        var mods = HotkeyModifiers.None;
        if (modifiers.HasFlag(ModifierKeys.Control))
        {
            mods |= HotkeyModifiers.Control;
        }

        if (modifiers.HasFlag(ModifierKeys.Alt))
        {
            mods |= HotkeyModifiers.Alt;
        }

        if (modifiers.HasFlag(ModifierKeys.Shift))
        {
            mods |= HotkeyModifiers.Shift;
        }

        if (modifiers.HasFlag(ModifierKeys.Windows))
        {
            mods |= HotkeyModifiers.Win;
        }

        return new HotkeyBinding { Modifiers = mods, Key = key };
    }

    private static string KeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        >= Key.NumPad0 and <= Key.NumPad9 => "Num" + (key - Key.NumPad0),
        Key.OemPlus => "=",
        Key.OemMinus => "-",
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.OemQuestion => "/",
        Key.OemSemicolon => ";",
        Key.OemOpenBrackets => "[",
        Key.OemCloseBrackets => "]",
        Key.OemPipe => "\\",
        Key.OemQuotes => "'",
        Key.OemTilde => "`",
        Key.PageUp => "PgUp",
        Key.PageDown => "PgDn",
        Key.Space => "Space",
        // WPF 的 Key 枚举里没有 Break，那个键叫 Cancel（VK_CANCEL = 0x03）。
        // 对外还是显示成 Break，和 mstsc 的习惯一致。
        Key.Cancel => "Break",
        _ => key.ToString()
    };

    private static Key ParseKey(string text)
    {
        if (text.Length == 1)
        {
            if (char.IsDigit(text[0]))
            {
                return Key.D0 + (text[0] - '0');
            }

            return text switch
            {
                "=" => Key.OemPlus,
                "-" => Key.OemMinus,
                "," => Key.OemComma,
                "." => Key.OemPeriod,
                "/" => Key.OemQuestion,
                ";" => Key.OemSemicolon,
                "[" => Key.OemOpenBrackets,
                "]" => Key.OemCloseBrackets,
                "\\" => Key.OemPipe,
                "'" => Key.OemQuotes,
                "`" => Key.OemTilde,
                _ => Enum.TryParse<Key>(text, true, out var one) ? one : Key.None
            };
        }

        if (text.StartsWith("Num", StringComparison.OrdinalIgnoreCase)
            && int.TryParse(text[3..], out var pad) && pad is >= 0 and <= 9)
        {
            return Key.NumPad0 + pad;
        }

        return text.ToLowerInvariant() switch
        {
            "pgup" => Key.PageUp,
            "pgdn" => Key.PageDown,
            "space" => Key.Space,
            "break" => Key.Cancel,
            _ => Enum.TryParse<Key>(text, true, out var named) ? named : Key.None
        };
    }
}
