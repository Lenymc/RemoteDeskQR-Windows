using System.Runtime.InteropServices;
using System.Text;

namespace RemoteDesk.App.Interop;

/// <summary>
/// 自动确认 RDP 控件在 Connect() 之前弹出的「重定向安全警告」对话框。
///
/// 为什么需要它：控件（mstscax.dll）在启动会话前会显示一个标题为「远程桌面连接」的
/// 提示框，正文是「网站正在尝试启动远程连接…」，要人工点「连接(N)」并勾选剪贴板等资源
/// 才能继续。官方把这个行为的开关放在 IMsRdpClientNonScriptable3::ShowRedirectionWarningDialog
/// 和 MsRdpClient5/6 的 TrustedZoneSite 上，但本机实测 v10 控件（CLSID 301B94BA）只暴露
/// IMsRdpClient2 时代的 API 面，这两个属性根本不存在——写入会直接失败。
/// 系统级还有策略键 RedirectionWarningDialogVersion，但需要管理员写 HKLM，不能随程序走。
///
/// 所以这里在进程内解决：Connect() 期间挂一个 WH_CBT 钩子，捕获本线程的对话框激活事件，
/// 识别出目标对话框后直接给它发 IDOK，等于替用户点了「连接」。
/// 另配一个轮询兜底：某些版本的控件会把对话框放在自己的线程上，线程钩子抓不到。
/// </summary>
internal sealed class ConnectionWarningDialogGuard : IDisposable
{
    private const int WhCbt = 5;
    private const int HcbtActivate = 5;
    private const uint WmCommand = 0x0111;
    private const int IdOk = 1;
    private const int PollIntervalMs = 300;
    private const int PollTimeoutMs = 20000;

    /// <summary>对话框标题（中英文）。只按标题精确匹配，避免误伤别的提示框。</summary>
    private static readonly string[] Titles = ["远程桌面连接", "Remote Desktop Connection"];

    private readonly NativeMethods.HookProc _callback;
    private readonly IntPtr _hook;
    private readonly Timer? _timer;
    private readonly int _startedAt;
    private bool _disposed;

    private ConnectionWarningDialogGuard()
    {
        _callback = OnCbtEvent;
        _hook = NativeMethods.SetWindowsHookEx(WhCbt, _callback, IntPtr.Zero, NativeMethods.GetCurrentThreadId());

        // 钩子是线程级的：控件若在别的线程弹框就抓不到，用轮询兜住。
        _startedAt = Environment.TickCount;
        _timer = new Timer(_ => PollOnce(), null, PollIntervalMs, PollIntervalMs);
    }

    public static ConnectionWarningDialogGuard Install() => new();

    private IntPtr OnCbtEvent(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code == HcbtActivate && TryConfirm(wParam))
        {
            // 已处理，不再往下传（对话框已经被点掉）
            return IntPtr.Zero;
        }

        return NativeMethods.CallNextHookEx(_hook, code, wParam, lParam);
    }

    private void PollOnce()
    {
        if (Volatile.Read(ref _disposed)
            || Environment.TickCount - _startedAt > PollTimeoutMs)
        {
            _timer?.Change(Timeout.Infinite, Timeout.Infinite);
            return;
        }

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (TryConfirm(hwnd))
            {
                return false;
            }

            return true;
        }, IntPtr.Zero);
    }

    /// <summary>
    /// 判断是否是目标对话框，是则发 IDOK。返回是否命中。
    /// 判定条件：窗口类 #32770 + 标题匹配 + 存在 IDOK 按钮。三者同时满足才动手，
    /// 避免误点用户自己的其它对话框。
    /// </summary>
    private static bool TryConfirm(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        var className = new StringBuilder(64);
        NativeMethods.GetClassName(hwnd, className, className.Capacity);
        if (!className.ToString().Equals("#32770", StringComparison.Ordinal))
        {
            return false;
        }

        var title = new StringBuilder(256);
        NativeMethods.GetWindowText(hwnd, title, title.Capacity);
        var text = title.ToString();
        if (!Titles.Contains(text))
        {
            return false;
        }

        if (NativeMethods.GetDlgItem(hwnd, IdOk) == IntPtr.Zero)
        {
            return false;
        }

        // 对话框可能还没初始化完，稍等一拍再发，避免消息被丢弃。
        NativeMethods.PostMessage(hwnd, WmCommand, IdOk, IntPtr.Zero);
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        _timer?.Dispose();

        if (_hook != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_hook);
        }
    }

    private static class NativeMethods
    {
        internal delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, int dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        internal static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll")]
        internal static extern int GetCurrentThreadId();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        internal static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        internal static extern IntPtr GetDlgItem(IntPtr hDlg, int nIDDlgItem);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        internal delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    }
}
