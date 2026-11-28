using System.Text.Json.Serialization;

namespace RemoteDesk.App;

/// <summary>
/// 气泡手势可以绑定的动作。三种手势（单击 / 双击 / 右键）在「全局设置」里各自选一个，
/// 由主窗口统一分派执行；None 表示这个手势什么都不做。
/// 存进 ui.json 时用文本，方便手改，也避免以后往中间插动作时旧配置错位。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum BubbleAction
{
    /// <summary>不执行任何动作。</summary>
    None,

    /// <summary>最小化主窗口。</summary>
    Minimize,

    /// <summary>退出全屏 / 最大化布局，回到常态窗口。</summary>
    Restore,

    /// <summary>在最小化与恢复之间切换。</summary>
    ToggleMinimize,

    /// <summary>切到这颗气泡对应的主机画面。</summary>
    Switch,

    /// <summary>打开这颗气泡的功能面板。</summary>
    Menu,

    /// <summary>把当前会话进入全屏。</summary>
    Fullscreen,

    /// <summary>打开 / 关闭系统屏幕键盘（对齐 Android 气泡的「打开/关闭虚拟键盘」）。</summary>
    Keyboard,
}

/// <summary>气泡「会话」二级菜单里的三种操作，由主窗口执行。</summary>
public enum BubbleSessionAction
{
    Reconnect,
    Disconnect,
    CopyEndpoint,
}
