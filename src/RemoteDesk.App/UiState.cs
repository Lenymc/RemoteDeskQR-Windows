using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using RemoteDesk.Core.Models;

namespace RemoteDesk.App;

/// <summary>
/// 界面状态：侧栏宽度、悬浮气泡位置/透明度、主窗口位置与尺寸、全局代理。
/// 与连接配置分开存，避免把纯外观偏好混进 profiles.json。
/// 文件：%APPDATA%\RemoteDesk\ui.json。读写失败一律静默降级，不影响启动。
/// </summary>
internal sealed class UiState
{
    public const double DefaultSidebarWidth = 272;

    public double SidebarWidth { get; set; } = DefaultSidebarWidth;

    /// <summary>全屏气泡贴哪条边（默认右边）。只作为新气泡的默认值。</summary>
    public bool BubbleOnLeft { get; set; }

    /// <summary>全屏气泡竖直位置，按屏幕高度的比例存，换显示器也能落在相对位置。
    /// 只作为新气泡（没拖过）的默认值；拖过的气泡各自记住自己的位置。</summary>
    public double BubbleTopRatio { get; set; } = 0.5;

    /// <summary>气泡直径（DIP）：小 30 / 中 36 / 大 42，在「全局设置」里选。</summary>
    public double BubbleDiameter { get; set; } = 30;

    /// <summary>气泡边框颜色（#RRGGBB）。空串 = 默认白。在「全局设置」里选。</summary>
    public string BubbleBorderColorHex { get; set; } = string.Empty;

    /// <summary>边框颜色最近使用记录（#RRGGBB，空串 = 默认白），最新在前、去重、最多 6 条。
    /// 「全局设置」的色卡按这份记录动态生成。老版本 ui.json 没有该字段时反序列化为 null，由视图补种子。</summary>
    public List<string>? BubbleRecentColors { get; set; }

    // ---- 气泡手势 ----
    // 三个手势各自可配动作，悬停时长单位是毫秒；0 表示「悬停不自动弹面板」。
    // 默认值等于改造前的行为：单击最小化、双击切主机、右键弹菜单。

    /// <summary>气泡单击（短按）执行的动作。</summary>
    public BubbleAction BubbleClickAction { get; set; } = BubbleAction.Minimize;

    /// <summary>气泡双击执行的动作。</summary>
    public BubbleAction BubbleDoubleClickAction { get; set; } = BubbleAction.Switch;

    /// <summary>气泡右键执行的动作。</summary>
    public BubbleAction BubbleRightClickAction { get; set; } = BubbleAction.Menu;

    /// <summary>悬停多久弹出功能面板（毫秒，0 = 关闭悬停弹出，上限 10000）。</summary>
    public int BubbleHoverDelayMs { get; set; } = 1500;

    /// <summary>
    /// 屏幕键盘高度（DIP）。默认 262 ≈ Android 版的 244dp（桌面窗口更宽，留一点余量给键面）。
    /// 拖动键盘顶部把手改高度，松手即落盘。
    /// </summary>
    public double KeyboardHeight { get; set; } = 262;

    /// <summary>
    /// 屏幕键盘宽度（DIP）。0 = 铺满远程画面宽度（默认），也是「不超过画面宽度」的保证。
    /// 拖键盘左右边缘改宽度，松手即落盘；画面变小的时候读取会再夹回画面宽度。
    /// </summary>
    public double KeyboardWidth { get; set; }

    /// <summary>键盘左上角相对远程画面的偏移（DIP）。null = 没动过，按「水平居中 + 贴底」摆放。</summary>
    public double? KeyboardLeft { get; set; }

    /// <summary>同上，竖直方向。</summary>
    public double? KeyboardTop { get; set; }

    /// <summary>每颗气泡记住自己的竖直位置（key = 主机 Id，value = 高度比例）。
    /// 多颗气泡互相独立，拖哪颗只有哪颗动。没有记录的用 BubbleTopRatio 兜底。</summary>
    public Dictionary<string, double> BubbleTopRatios { get; set; } = new();

    /// <summary>每颗气泡记住自己贴哪条边（key = 主机 Id，value = 是否贴左）。
    /// 没有记录的用 BubbleOnLeft 兜底。</summary>
    public Dictionary<string, bool> BubbleSides { get; set; } = new();

    /// <summary>透明度语义版本：1 起字段存「透明程度」而非旧版的不透明度 alpha。</summary>
    public const int BubbleOpacitySchemaVersion = 1;

    public const double DefaultBubbleOpacity = 0.5;

    /// <summary>
    /// 气泡透明程度：0 = 完全不透明，0.9 = 最透明（仍保留 10% 底色便于定位）。
    /// 与 Android 版 ui.json 同名同义，气泡面板「气泡 → 透明度」和全局设置滑杆共用这一份。
    /// </summary>
    public double BubbleOpacity { get; set; } = DefaultBubbleOpacity;

    /// <summary>旧 ui.json 没有这个字段（=0），Load 时据此把 alpha 反转成透明程度。</summary>
    public int BubbleOpacityVersion { get; set; }

    /// <summary>
    /// 全局代理列表：勾了「使用全局代理」的主机按 Id 选其中一条。
    /// 密码随 ProxySettings 的 DPAPI 逻辑落盘；Type=None 表示这条代理未启用（直连）。
    /// 至少保留一条（界面上的 + / ✕ 负责增减）。
    /// </summary>
    public List<ProxySettings> GlobalProxies { get; set; } = new();

    /// <summary>
    /// 旧版单条全局代理字段，只用于升级迁移：Load 时并进 GlobalProxies 再清空，
    /// 之后再落盘就不会写回这个字段了。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProxySettings? GlobalProxy { get; set; }

    /// <summary>
    /// 唤醒中继列表：连接前自动唤醒主机时，经主机当前用的代理请求这些中继发开机魔包。
    /// 老版本 ui.json 没有这个字段，Load 时补一条默认中继（广播地址取默认有限广播）。
    /// </summary>
    public List<WakeRelaySettings> WakeRelays { get; set; } = new();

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
    // 空串 = 这条功能不设热键；老版本 ui.json 里没有这些字段时保持下面的默认值。

    public const string DefaultMinimizeHotkey = "Ctrl+Alt+M";

    public const string DefaultEscapeHotkey = "Ctrl+Alt+Break";

    /// <summary>全屏下在已连接的多台主机之间轮询切换，默认 Ctrl+Alt+Right。</summary>
    public const string DefaultCycleHostHotkey = "Ctrl+Alt+Right";

    /// <summary>最小化 / 恢复主窗口（全局，全屏里也管用）。</summary>
    public string MinimizeHotkey { get; set; } = DefaultMinimizeHotkey;

    /// <summary>退出全屏 / 退出最大化布局（默认沿用 mstsc 的 Ctrl+Alt+Break）。</summary>
    public string EscapeHotkey { get; set; } = DefaultEscapeHotkey;

    /// <summary>多主机轮询切换（默认 Ctrl+Alt+Right；空串 = 不设热键）。</summary>
    public string CycleHostHotkey { get; set; } = DefaultCycleHostHotkey;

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
            if (state is null)
            {
                return new UiState();
            }

            // 老版本 ui.json 只有单条 GlobalProxy：并进列表后清空旧字段，至少留一条可编辑的
            state.GlobalProxies ??= new List<ProxySettings>();
            if (state.GlobalProxies.Count == 0 && state.GlobalProxy is { } legacy)
            {
                state.GlobalProxies.Add(legacy);
            }

            state.GlobalProxy = null;
            if (state.GlobalProxies.Count == 0)
            {
                state.GlobalProxies.Add(new ProxySettings());
            }

            // 老版本 ui.json 没有唤醒中继：补一条默认项（用户仍需填 Host）
            state.WakeRelays ??= new List<WakeRelaySettings>();
            if (state.WakeRelays.Count == 0)
            {
                state.WakeRelays.Add(new WakeRelaySettings());
            }

            // Id 不需要补：老配置没有该字段时，反序列化前属性初始化器已生成 GUID，
            // 显式写空的值也会被 setter 拒掉。

            // 手改过界的值收敛一下，避免计时器拿到负数或超大数
            state.BubbleHoverDelayMs = Math.Clamp(state.BubbleHoverDelayMs, 0, 10000);
            state.KeyboardHeight = Math.Clamp(state.KeyboardHeight, 220, 900);
            state.KeyboardWidth = Math.Clamp(state.KeyboardWidth, 0, 8000);

            // 旧版 ui.json 存的是「不透明度 alpha」(0.1~1.0)，新版统一存「透明程度」(0~0.9)。
            // 反转后视觉观感保持不变（0.5 尤其对称）。
            var migrated = state.BubbleOpacityVersion < BubbleOpacitySchemaVersion;
            if (migrated)
            {
                state.BubbleOpacity = 1.0 - state.BubbleOpacity;
            }

            state.BubbleOpacityVersion = BubbleOpacitySchemaVersion;
            state.BubbleOpacity = ClampTransparency(state.BubbleOpacity);

            // 必须当场落盘一次：只在内存里改的话，非 0.5 的值会在每次启动时来回反转。
            // 写出去的是等价的新语义，气泡观感不变。
            if (migrated)
            {
                state.Save();
            }

            return state;
        }
        catch (Exception)
        {
            return new UiState();
        }
    }

    /// <summary>透明程度上限 90%：完全透明会让气泡找不着，始终留 10% 底色。</summary>
    public static double ClampTransparency(double value) => Math.Clamp(value, 0, 0.9);

    public void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            // 写出去的一律是新版语义，避免「新建对象 version 还是 0」被下次 Load 误判成旧配置
            BubbleOpacityVersion = BubbleOpacitySchemaVersion;
            BubbleOpacity = ClampTransparency(BubbleOpacity);

            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch (Exception)
        {
            // 记不住宽度不算故障
        }
    }
}
