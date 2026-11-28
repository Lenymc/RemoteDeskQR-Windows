using System.Windows.Forms;

namespace RemoteDesk.App.Interop;

/// <summary>
/// mstscax.dll 里「远程桌面客户端」ActiveX 控件的宿主。
///
/// 这是 Windows 自带远程桌面用的同一个 RDP 引擎，因此画面、剪贴板、驱动器、
/// 音频、智能卡等行为与 mstsc 完全一致，区别只是它画在我们自己的窗口里。
///
/// 只用 CLSID 构造（AxHost 支持的用法），不需要预先用 aximp 生成互操作程序集。
///
/// 重要：这里刻意「只构造、不 CreateControl」。
/// AxHost 在还没有父窗口的时候被 CreateControl() 会做一次没有容器的 OLE 就地激活，
/// 之后再挂到 WindowsFormsHost 里，控件表面上活着但不会真的建窗口、也不会拨号
/// （表现就是 Handle 永远建不出来、Connect() 静默失效）。
/// 正确做法是：先把控件挂进一个真实的 WinForms 容器，让父窗口去触发句柄创建。
/// </summary>
public sealed class RdpActiveXHost : AxHost
{
    /// <summary>Microsoft RDP Client Control - version 12（Win10 2004+ 自带）。</summary>
    public const string ClsidV12 = "{1DF7C823-B2D4-4B54-975A-F2AC5D7CF8B8}";

    /// <summary>version 11（Win10 1809 前后）。</summary>
    public const string ClsidV11 = "{A0C63C30-F08D-4AB4-907C-34905D770C7D}";

    /// <summary>version 10（Win10 早期 / Server 2016）。</summary>
    public const string ClsidV10 = "{301B94BA-5D25-4A12-BFFE-3B6E7A616585}";

    private RdpActiveXHost(string clsid) : base(clsid) => Clsid = clsid;

    public string Clsid { get; }

    /// <summary>底层的 COM 对象；句柄建好、OLE 激活之后才非 null。</summary>
    public object? Ocx => GetOcx();

    /// <summary>控件是否已经真正活过来了（有窗口 + 有 COM 对象）。</summary>
    public bool IsReady => IsHandleCreated && GetOcx() is not null;

    /// <summary>
    /// 挑一个本机「真的能实例化」的版本。
    ///
    /// 不能只看注册表：HKCR\CLSID 里有键，不代表 mstscax.dll 的类工厂支持它。
    /// 系统升级残留 / 精简镜像 / 第三方 RDP 客户端覆盖注册，都可能出现「v12 键还在，
    /// 但 DLL 是旧版」，真正 CoCreateInstance 时返回 0x80040111 CLASS_E_CLASSNOTAVAILABLE。
    /// 由于 AxHost 要挂进窗口后才激活，那时再失败就来不及回退了，所以在这里先探测。
    ///
    /// 详见 <see cref="RdpControlProbe"/>。
    /// </summary>
    public static RdpActiveXHost Create()
    {
        var clsid = RdpControlProbe.RequireClsid();
        return new RdpActiveXHost(clsid);
    }
}
