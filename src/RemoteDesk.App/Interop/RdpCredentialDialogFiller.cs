using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace RemoteDesk.App.Interop;

/// <summary>
/// 自动填写 RDP 控件弹出的「Windows 安全中心 / 输入你的凭据」对话框。
///
/// 背景：部分服务器（实测 OMC-215，自签证书 + 协商 HYBRID_EX）在 NLA 阶段会让
/// mstscax 弹凭据框。控件给出的用户名是对的、密码框为空——即使已经通过
/// IMsTscNonScriptable::put_ClearTextPassword 交过密码，控件也不会用它填框，
/// 凭据管理器里的条目它同样不读。既然控件不认，就直接替用户把这个框填掉。
///
/// 两种形态都处理：
///   • Win10 新版 XAML CredUI（本机实测就是这个）：顶层窗口下只有一个类名为
///     「Credential Dialog Xaml Host」的子窗口，里面全是 XAML 控件，不存在 EDIT。
///     这种只能用 UI Automation 定位密码框 → SetFocus → 逐字符 SendInput → 回车。
///   • 经典 CredUI：#32770 + EDIT(ES_PASSWORD)，直接 WM_SETTEXT + BM_CLICK。
///
/// 只处理本进程的窗口，且必须同时具备「凭据框特征 + 确定按钮」才动手，
/// 避免误填用户自己的其它对话框。
/// </summary>
internal sealed class RdpCredentialDialogFiller : IDisposable
{
    private const int GwlStyle = -16;
    private const int EsPassword = 0x0020;
    private const uint WmSetText = 0x000C;
    private const uint WmGetText = 0x000D;
    private const uint BmClick = 0x00F5;
    private const int IdOk = 1;
    private const int PollIntervalMs = 300;
    private const int DefaultTimeoutMs = 120000;
    private const int MaxAttemptsPerDialog = 2;

    /// <summary>
    /// 全程最多尝试几次。密码错时系统会再弹一次框，若无上限会一直填下去，
    /// 可能触发域账户锁定策略，所以这里卡得很死。
    /// </summary>
    private const int MaxTotalAttempts = 3;
    private const uint InputKeyboard = 1;
    private const uint KeyeventfKeyup = 0x0002;
    private const uint KeyeventfUnicode = 0x0004;
    private const ushort VkReturn = 0x0D;
    private const ushort VkControl = 0x11;
    private const ushort VkA = 0x41;

    /// <summary>XAML 版凭据框的宿主窗口类名。</summary>
    private const string XamlCredentialHostClass = "Credential Dialog Xaml Host";

    private readonly string _password;
    private readonly Action<string>? _log;
    private readonly Timer _timer;
    private readonly int _startedAt;
    private readonly int _timeoutMs;
    private readonly int _ownPid = Environment.ProcessId;

    private readonly Dictionary<IntPtr, int> _attemptsByDialog = new();
    private bool _disposed;
    private int _busy;
    private int _totalAttempts;
    private int _filledTotal;

    private RdpCredentialDialogFiller(string password, Action<string>? log, int timeoutMs)
    {
        _password = password;
        _log = log;
        _timeoutMs = timeoutMs;
        _startedAt = Environment.TickCount;
        _timer = new Timer(_ => PollOnce(), null, PollIntervalMs, PollIntervalMs);
    }

    /// <summary>密码为空时返回 null（没有可填的东西，不安装）。</summary>
    public static RdpCredentialDialogFiller? Install(
        string? password, Action<string>? log = null, int timeoutMs = DefaultTimeoutMs)
    {
        if (string.IsNullOrEmpty(password))
        {
            return null;
        }

        return new RdpCredentialDialogFiller(password, log, timeoutMs);
    }

    public int FilledCount => Volatile.Read(ref _filledTotal);

    private void PollOnce()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        if (Environment.TickCount - _startedAt > _timeoutMs
            || Volatile.Read(ref _totalAttempts) >= MaxTotalAttempts)
        {
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            return;
        }

        // 填一次要几十毫秒，防止定时器重入造成重复输入。
        if (Interlocked.Exchange(ref _busy, 1) == 1)
        {
            return;
        }

        try
        {
            NativeMethods.EnumWindows((hwnd, _) =>
            {
                TryHandle(hwnd);
                return true;
            }, IntPtr.Zero);
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
        }
    }

    private void TryHandle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid != _ownPid || !NativeMethods.IsWindowVisible(hwnd))
        {
            return;
        }

        _attemptsByDialog.TryGetValue(hwnd, out var attempts);
        if (attempts >= MaxAttemptsPerDialog)
        {
            return;
        }

        var className = new StringBuilder(64);
        NativeMethods.GetClassName(hwnd, className, className.Capacity);
        var cls = className.ToString();

        // XAML 版有两种可能：宿主本身是顶层窗口，或者宿主是顶层窗口的子窗口。
        var xamlHost = cls.Equals(XamlCredentialHostClass, StringComparison.Ordinal)
            ? hwnd
            : NativeMethods.FindWindowEx(hwnd, IntPtr.Zero, XamlCredentialHostClass, null);

        if (xamlHost != IntPtr.Zero)
        {
            _attemptsByDialog[hwnd] = attempts + 1;
            Interlocked.Increment(ref _totalAttempts);
            FillXamlDialog(hwnd, attempts + 1);
            return;
        }

        if (!cls.Equals("#32770", StringComparison.Ordinal))
        {
            return;
        }

        // 经典 CredUI 分支
        var passwordBox = FindPasswordEdit(hwnd, out var okButton);
        if (passwordBox == IntPtr.Zero || okButton == IntPtr.Zero)
        {
            return;
        }

        _attemptsByDialog[hwnd] = attempts + 1;
        Interlocked.Increment(ref _totalAttempts);

        if (!WriteText(passwordBox, _password))
        {
            return;
        }

        Interlocked.Increment(ref _filledTotal);
        _log?.Invoke("检测到「输入你的凭据」对话框（经典样式），已自动填入密码并确认。");
        NativeMethods.PostMessage(okButton, BmClick, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>
    /// XAML 版：UI Automation 找到密码框并聚焦，然后逐字符发送 Unicode 按键，最后回车。
    /// 密码框禁用了 ValuePattern.SetValue（系统安全策略），只能走键盘。
    /// </summary>
    private void FillXamlDialog(IntPtr dialog, int attempt)
    {
        try
        {
            NativeMethods.SetForegroundWindow(dialog);
            Thread.Sleep(60);

            var root = AutomationElement.FromHandle(dialog);
            var pwd = root.FindFirst(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.IsPasswordProperty, true));

            if (pwd is null)
            {
                _log?.Invoke("检测到 XAML 凭据框，但没有找到密码输入框（第 " + attempt + " 次）。");
                return;
            }

            pwd.SetFocus();
            Thread.Sleep(60);

            // 先全选再输入，避免上一次尝试的残留内容拼在一起。
            SendVirtualKeyDown(VkControl);
            SendVirtualKeyDown(VkA);
            SendVirtualKeyUp(VkA);
            SendVirtualKeyUp(VkControl);
            Thread.Sleep(30);

            SendUnicode(_password);
            Thread.Sleep(30);
            SendVirtualKey(VkReturn);

            Interlocked.Increment(ref _filledTotal);
            _log?.Invoke("检测到「输入你的凭据」对话框（XAML 样式），已自动填入密码并回车（第 "
                + attempt + " 次）。");
        }
        catch (Exception ex)
        {
            _log?.Invoke("自动填写凭据框失败：" + ex.GetType().Name + " - " + ex.Message);
        }
    }

    /// <summary>发送一串 Unicode 字符（不依赖键盘布局，中文/符号都安全）。</summary>
    private static void SendUnicode(string text)
    {
        var inputs = new NativeMethods.Input[text.Length * 2];
        for (var i = 0; i < text.Length; i++)
        {
            var down = new NativeMethods.Input
            {
                Type = InputKeyboard,
                Union = new NativeMethods.InputUnion
                {
                    Keyboard = new NativeMethods.KeyboardInput
                    {
                        Scan = text[i],
                        Flags = KeyeventfUnicode
                    }
                }
            };

            var up = down;
            up.Union.Keyboard.Flags = KeyeventfUnicode | KeyeventfKeyup;

            inputs[i * 2] = down;
            inputs[i * 2 + 1] = up;
        }

        NativeMethods.SendInput((uint)inputs.Length, inputs,
            Marshal.SizeOf<NativeMethods.Input>());
    }

    private static void SendVirtualKey(ushort vk)
    {
        SendVirtualKeyDown(vk);
        SendVirtualKeyUp(vk);
    }

    private static void SendVirtualKeyDown(ushort vk)
    {
        var inputs = new NativeMethods.Input[1];
        inputs[0].Type = InputKeyboard;
        inputs[0].Union.Keyboard = new NativeMethods.KeyboardInput { VirtualKey = vk };
        NativeMethods.SendInput(1, inputs, Marshal.SizeOf<NativeMethods.Input>());
    }

    private static void SendVirtualKeyUp(ushort vk)
    {
        var inputs = new NativeMethods.Input[1];
        inputs[0].Type = InputKeyboard;
        inputs[0].Union.Keyboard = new NativeMethods.KeyboardInput
        {
            VirtualKey = vk,
            Flags = KeyeventfKeyup
        };
        NativeMethods.SendInput(1, inputs, Marshal.SizeOf<NativeMethods.Input>());
    }

    /// <summary>经典 CredUI：找带 ES_PASSWORD 的 EDIT 与确定按钮。</summary>
    private static IntPtr FindPasswordEdit(IntPtr hwnd, out IntPtr okButton)
    {
        okButton = NativeMethods.GetDlgItem(hwnd, IdOk);
        IntPtr found = IntPtr.Zero;

        NativeMethods.EnumChildWindows(hwnd, (child, _) =>
        {
            var cls = new StringBuilder(64);
            NativeMethods.GetClassName(child, cls, cls.Capacity);
            if (!cls.ToString().Equals("Edit", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if ((NativeMethods.GetWindowLong(child, GwlStyle) & EsPassword) != 0)
            {
                found = child;
                return false;
            }

            return true;
        }, IntPtr.Zero);

        return found;
    }

    private static string ReadText(IntPtr hwnd)
    {
        var length = (int)NativeMethods.SendMessage(hwnd, WmGetText, IntPtr.Zero, IntPtr.Zero);
        if (length <= 0)
        {
            return string.Empty;
        }

        var buffer = new StringBuilder(length + 2);
        NativeMethods.SendMessage(hwnd, WmGetText, (IntPtr)buffer.Capacity, buffer);
        return buffer.ToString();
    }

    private static bool WriteText(IntPtr hwnd, string text)
    {
        NativeMethods.SendMessage(hwnd, WmSetText, IntPtr.Zero, text);
        if (ReadText(hwnd) == text)
        {
            return true;
        }

        NativeMethods.SetWindowText(hwnd, text);
        return ReadText(hwnd) == text;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Change(Timeout.Infinite, Timeout.Infinite);
        _timer.Dispose();
    }

    private static class NativeMethods
    {
        internal delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        internal struct MouseInput
        {
            public int Dx;
            public int Dy;
            public uint MouseData;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct KeyboardInput
        {
            public ushort VirtualKey;
            public ushort Scan;
            public uint Flags;
            public uint Time;
            public IntPtr ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct HardwareInput
        {
            public uint Msg;
            public ushort ParamL;
            public ushort ParamH;
        }

        // 联合体按最大的 MouseInput 对齐，保证 sizeof(INPUT) 与系统一致（x64 为 40 字节）。
        [StructLayout(LayoutKind.Explicit, Size = 32)]
        internal struct InputUnion
        {
            [FieldOffset(0)] public MouseInput Mouse;
            [FieldOffset(0)] public KeyboardInput Keyboard;
            [FieldOffset(0)] public HardwareInput Hardware;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Input
        {
            public uint Type;
            public InputUnion Union;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetWindowText(IntPtr hWnd, string lpString);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string? className, string? windowTitle);

        [DllImport("user32.dll")]
        internal static extern IntPtr GetDlgItem(IntPtr hDlg, int nIDDlgItem);

        [DllImport("user32.dll")]
        internal static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, string lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, StringBuilder lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);
    }
}
