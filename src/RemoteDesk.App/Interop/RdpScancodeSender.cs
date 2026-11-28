using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RemoteDesk.App.Interop;

/// <summary>
/// 把屏幕键盘的按键以「扫描码」形式直接送进远端会话（对齐 Android 版的
/// <c>RdpInputDispatcher.postKey</c>）。
///
/// 主路径是 <c>IMsRdpClientNonScriptable::SendKeys</c>：
/// 它按 lParam 的位布局收扫描码，一次调用可带多个事件（上限 20 个），
/// 并且这一串事件在会话里是原子的 —— 正好用一次调用发「按下 + 抬起」。
///
/// 不能用后期绑定：<c>SendKeys</c> 是 non-scriptable 成员，不在控件的 IDispatch
/// 类型信息里（和 <c>ClearTextPassword</c> 同一类问题），所以按 IID 取指针再走 vtable。
///
/// 兜底路径是 <c>SendInput</c>：把焦点交回 ActiveX 窗口后按扫描码注入本地键盘事件，
/// 由控件自己转发给远端。仅在 QI 失败或 SendKeys 返回错误时使用。
/// </summary>
internal static class RdpScancodeSender
{
    /// <summary>IMsRdpClientNonScriptable（Vista 起即有，控件必实现）。</summary>
    private static readonly Guid IidMsRdpClientNonScriptable =
        new("2f079c4c-87b2-4afd-97ab-20cdb43038ae");

    /// <summary>
    /// vtable 顺序必须是：IMsTscNonScriptable 的 9 个属性槽 + ResetPassword，
    /// 然后是 NotifyRedirectDeviceChange、SendKeys。前 10 个成员这里从不调用，
    /// 只为把 SendKeys 顶到第 12 个槽上，签名写错不会崩，但槽位数错一位就会调飞。
    /// </summary>
    [ComImport]
    [Guid("2f079c4c-87b2-4afd-97ab-20cdb43038ae")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMsRdpClientNonScriptable
    {
        void put_ClearTextPassword([MarshalAs(UnmanagedType.BStr)] string value);

        void get_PortablePassword([MarshalAs(UnmanagedType.BStr)] out string value);

        void put_PortablePassword([MarshalAs(UnmanagedType.BStr)] string value);

        void get_PortableSalt([MarshalAs(UnmanagedType.BStr)] out string value);

        void put_PortableSalt([MarshalAs(UnmanagedType.BStr)] string value);

        void get_BinaryPassword([MarshalAs(UnmanagedType.Struct)] out object value);

        void put_BinaryPassword([MarshalAs(UnmanagedType.Struct)] object value);

        void get_BinarySalt([MarshalAs(UnmanagedType.Struct)] out object value);

        void put_BinarySalt([MarshalAs(UnmanagedType.Struct)] object value);

        void ResetPassword();

        void NotifyRedirectDeviceChange(UIntPtr wParam, IntPtr lParam);

        /// <summary>
        /// keyUp 用 VARIANT_BOOL（2 字节，TRUE = -1），keyData 对应 WM_KEYDOWN 的 lParam。
        /// </summary>
        [PreserveSig]
        int SendKeys(
            int numKeys,
            [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0, ArraySubType = UnmanagedType.I2)]
            short[] keyUp,
            [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0, ArraySubType = UnmanagedType.I4)]
            int[] keyData);
    }

    // ---- 兜底：SendInput ----
    private const uint InputKeyboard = 1;
    private const uint KeyEventExtendedKey = 0x0001;
    private const uint KeyEventKeyUp = 0x0002;
    private const uint KeyEventScancode = 0x0008;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint Type;
        public InputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT Mouse;
        [FieldOffset(0)] public KEYBDINPUT Keyboard;
        [FieldOffset(0)] public HARDWAREINPUT Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint Msg;
        public ushort ParamL;
        public ushort ParamH;
    }

    /// <summary>最近一次解析成功的控件与其接口，避免每次按键都做一次 QI。</summary>
    private static object? _cachedOcx;
    private static IMsRdpClientNonScriptable? _cachedApi;

    /// <summary>完整一次点按：按下 + 抬起放在同一次调用里，保证远端看到的是同一条键序列。</summary>
    public static void SendTap(object? ocx, Control? host, int scan, bool extended)
    {
        var down = BuildKeyData(scan, extended, up: false);
        var up = BuildKeyData(scan, extended, up: true);

        if (TrySend(ocx, new short[] { 0, -1 }, new[] { down, up }))
        {
            return;
        }

        InjectLocal(host, scan, extended, down: true);
        InjectLocal(host, scan, extended, down: false);
    }

    /// <summary>修饰键的保持 / 松开（Ctrl+C 这类组合）。</summary>
    public static void SendHold(object? ocx, Control? host, int scan, bool extended, bool down)
    {
        if (TrySend(ocx, new[] { (short)(down ? 0 : -1) },
                new[] { BuildKeyData(scan, extended, up: !down) }))
        {
            return;
        }

        InjectLocal(host, scan, extended, down);
    }

    /// <summary>
    /// 拼 WM_KEYDOWN / WM_KEYUP 的 lParam：bit0 是抬起标志、bit16~23 是扫描码、
    /// bit24 是扩展键标志（方向键、Insert/Delete/Home/End/PgUp/PgDn、右 Ctrl/Alt、Win）。
    /// </summary>
    private static int BuildKeyData(int scan, bool extended, bool up)
    {
        var value = 1 | ((scan & 0xFF) << 16);
        if (extended)
        {
            value |= 0x0100_0000;
        }

        if (up)
        {
            value |= unchecked((int)0xC000_0000);
        }

        return value;
    }

    private static bool TrySend(object? ocx, short[] keyUp, int[] keyData)
    {
        var api = Resolve(ocx);
        if (api is null)
        {
            return false;
        }

        try
        {
            return api.SendKeys(keyUp.Length, keyUp, keyData) == 0;
        }
        catch (Exception)
        {
            // 接口在某些精简系统上可能是空壳，退回 SendInput
            _cachedOcx = null;
            _cachedApi = null;
            return false;
        }
    }

    private static IMsRdpClientNonScriptable? Resolve(object? ocx)
    {
        if (ocx is null)
        {
            return null;
        }

        if (ReferenceEquals(ocx, _cachedOcx) && _cachedApi is not null)
        {
            return _cachedApi;
        }

        _cachedOcx = null;
        _cachedApi = null;

        IntPtr unknown = IntPtr.Zero;
        IntPtr target = IntPtr.Zero;
        try
        {
            unknown = Marshal.GetIUnknownForObject(ocx);

            var iid = IidMsRdpClientNonScriptable;
            if (Marshal.QueryInterface(unknown, ref iid, out target) != 0 || target == IntPtr.Zero)
            {
                return null;
            }

            var api = (IMsRdpClientNonScriptable)Marshal.GetTypedObjectForIUnknown(
                target, typeof(IMsRdpClientNonScriptable));

            _cachedOcx = ocx;
            _cachedApi = api;
            return api;
        }
        catch (Exception)
        {
            return null;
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

    /// <summary>
    /// 兜底：先把焦点还给 ActiveX 窗口（按键只会送到焦点窗口），再按扫描码注入。
    /// 控件本体通常是 AxHost 窗口的子窗口，优先取子窗口。
    /// </summary>
    private static void InjectLocal(Control? host, int scan, bool extended, bool down)
    {
        if (host is not { IsHandleCreated: true })
        {
            return;
        }

        var hwnd = GetWindow(host.Handle, 5); // GW_CHILD
        SetFocus(hwnd != IntPtr.Zero ? hwnd : host.Handle);

        var flags = KeyEventScancode;
        if (extended)
        {
            flags |= KeyEventExtendedKey;
        }

        if (!down)
        {
            flags |= KeyEventKeyUp;
        }

        var inputs = new[]
        {
            new INPUT
            {
                Type = InputKeyboard,
                Data = new InputUnion
                {
                    Keyboard = new KEYBDINPUT
                    {
                        VirtualKey = 0,
                        ScanCode = (ushort)(scan & 0xFF),
                        Flags = flags
                    }
                }
            }
        };

        SendInput(1, inputs, Marshal.SizeOf<INPUT>());
    }
}
