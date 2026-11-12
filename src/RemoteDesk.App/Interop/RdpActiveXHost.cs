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

    private static readonly string[] Candidates = { ClsidV12, ClsidV11, ClsidV10 };

    private RdpActiveXHost(string clsid) : base(clsid) => Clsid = clsid;

    public string Clsid { get; }

    /// <summary>底层的 COM 对象；句柄建好、OLE 激活之后才非 null。</summary>
    public object? Ocx => GetOcx();

    /// <summary>控件是否已经真正活过来了（有窗口 + 有 COM 对象）。</summary>
    public bool IsReady => IsHandleCreated && GetOcx() is not null;

    /// <summary>
    /// 从新到旧挑一个「本机注册过」的版本实例化。
    ///
    /// 只查注册表判断 CLSID 是否存在，不激活控件——激活要等到挂进窗口之后。
    /// Windows 只保证「某个版本存在」，不同系统上可能是 10/11/12 之一。
    /// </summary>
    public static RdpActiveXHost Create()
    {
        foreach (var clsid in Candidates)
        {
            if (!IsRegistered(clsid))
            {
                continue;
            }

            try
            {
                return new RdpActiveXHost(clsid);
            }
            catch (Exception)
            {
                // 注册表里有但实例化不了，继续试更老的版本
            }
        }

        throw new InvalidOperationException(
            "无法加载远程桌面控件（mstscax.dll）。该组件随 Windows 自带，"
            + "若系统被精简过（如部分 LTSC/PE 镜像）可能缺失，此时请改用「系统 mstsc 打开」。");
    }

    /// <summary>CLSID 是否已注册（等价于「mstscax.dll 里有没有这个控件」）。</summary>
    private static bool IsRegistered(string clsid)
    {
        try
        {
            return Type.GetTypeFromCLSID(new Guid(clsid), throwOnError: false) is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
