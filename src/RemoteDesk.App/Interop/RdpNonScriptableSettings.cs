using System.Runtime.InteropServices;

namespace RemoteDesk.App.Interop;

/// <summary>
/// 通过 IMsTscNonScriptable 强类型接口把明文密码交给 RDP 控件。
///
/// 为什么不能用后期绑定：<c>ClearTextPassword</c> 是 non-scriptable 成员，
/// 不在控件的 IDispatch 类型信息里，<c>ocx.ClearTextPassword</c> 直接返回
/// DISP_E_UNKNOWNNAME。而 <c>AdvancedSettingsN.ClearTextPassword</c> 这类路径
/// 在本机虽不抛异常，却根本落不到凭据通道上——表现就是用户名带上了、密码没带上，
/// 远端停在登录界面等输密码。
///
/// 该接口由控件本体实现（承载后 QI 成功），所以按 IUnknown 取指针再转强类型调用。
/// </summary>
internal static class RdpNonScriptableSettings
{
    /// <summary>IMsTscNonScriptable：slot0 就是 put_ClearTextPassword。</summary>
    private static readonly Guid IidMsTscNonScriptable =
        new("C1E6743A-41C1-4A74-832A-0DD06C1C7A0E");

    [ComImport]
    [Guid("C1E6743A-41C1-4A74-832A-0DD06C1C7A0E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMsTscNonScriptable
    {
        void put_ClearTextPassword([MarshalAs(UnmanagedType.BStr)] string password);
    }

    /// <summary>
    /// 设置明文密码。成功返回 true；控件不支持该接口或调用失败返回 false
    /// （调用方应回退到其它方式并记录日志）。
    /// </summary>
    public static bool TrySetClearTextPassword(object? ocx, string? password)
    {
        if (ocx is null || string.IsNullOrEmpty(password))
        {
            return false;
        }

        IntPtr unknown = IntPtr.Zero;
        IntPtr target = IntPtr.Zero;
        try
        {
            unknown = Marshal.GetIUnknownForObject(ocx);

            var iid = IidMsTscNonScriptable;
            if (Marshal.QueryInterface(unknown, ref iid, out target) != 0 || target == IntPtr.Zero)
            {
                return false;
            }

            var settings = (IMsTscNonScriptable)Marshal.GetTypedObjectForIUnknown(
                target, typeof(IMsTscNonScriptable));
            settings.put_ClearTextPassword(password);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            if (target != IntPtr.Zero)
            {
                Marshal.Release(target);
            }

            if (unknown != IntPtr.Zero)
            {
                Marshal.Release(unknown);
            }
        }
    }
}
