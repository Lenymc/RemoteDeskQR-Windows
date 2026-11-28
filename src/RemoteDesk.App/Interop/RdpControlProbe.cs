using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace RemoteDesk.App.Interop;

/// <summary>
/// 本机找不到任何可以实例化的内嵌 RDP 控件。
/// <see cref="Report"/> 带完整探测报告（每个 CLSID 的 HRESULT、DLL 路径与位数），
/// 用于写日志和 --rdp-probe 输出，避免只给用户一句 COM 错误码。
/// </summary>
internal sealed class RdpControlUnavailableException : InvalidOperationException
{
    public RdpControlUnavailableException(string message, string report) : base(message)
        => Report = report;

    public string Report { get; }
}

internal sealed record RdpControlProbeResult(string? Clsid, string? Label, string Report);

/// <summary>
/// 挑选一个「真的能用」的 MsRdpClient CLSID。
///
/// 为什么不能只查注册表：Type.GetTypeFromCLSID 只证明 HKCR\CLSID 下有这个键，
/// 并不证明 mstscax.dll 的类工厂支持它。系统升级残留、精简镜像、第三方 RDP
/// 客户端覆盖注册等情况下，v12 的键可能还在，但 DLL 是旧版，DllGetClassObject
/// 会返回 CLASS_E_CLASSNOTAVAILABLE (0x80040111) —— 也就是「ClassFactory 无法供应请求的类」。
/// 由于 AxHost 是在挂进窗口、创建句柄时才真正 CoCreateInstance，这个错误过去会
/// 从 UI 线程直接冒到「连接失败」，而且不会回退到旧版本。
///
/// 这里的做法是：按版本从新到旧，对每个候选做一次真实的 CoCreateInstance，
/// 并 QueryInterface(IOleObject) 确认它是可就地激活的控件；第一个通过的就是要用的版本。
/// </summary>
internal static class RdpControlProbe
{
    private static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IidIOleObject = new("00000112-0000-0000-C000-000000000046");

    // CLSCTX_INPROC_SERVER | CLSCTX_INPROC_HANDLER | CLSCTX_LOCAL_SERVER
    private const uint ClsctxServer = 0x1 | 0x2 | 0x4;

    private static readonly Lazy<RdpControlProbeResult> Cached =
        new(Run, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// 自检开关：在候选列表最前面塞一个必然失败的 CLSID，用来验证
    /// 「某个版本不可用时会继续回退到下一个版本」，正常启动永远是 false。
    /// </summary>
    internal static bool SimulateUnavailableFirst { get; set; }

    /// <summary>自检开关：模拟「本机一个可用控件都没有」，验证失败提示与降级入口。</summary>
    internal static bool SimulateAllUnavailable { get; set; }

    private const string BogusClsid = "{DEADBEEF-0000-0000-0000-000000000001}";

    [DllImport("ole32.dll", PreserveSig = true)]
    private static extern int CoCreateInstance(
        ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);

    /// <summary>返回一个已通过实际激活验证的 CLSID；全部失败则抛带诊断报告的异常。</summary>
    public static string RequireClsid()
    {
        var result = Cached.Value;
        if (result.Clsid is { } clsid)
        {
            return clsid;
        }

        throw new RdpControlUnavailableException(
            "本机无法加载内嵌的远程桌面控件（mstscax.dll）：所有已注册的控件版本都无法创建。"
            + "可点下方「用系统远程桌面打开」改用系统自带 mstsc。",
            result.Report);
    }

    /// <summary>完整探测报告（含本机环境、每个候选的 HRESULT）。</summary>
    public static string Report => Cached.Value.Report;

    /// <summary>当前选中的控件版本，供日志显示；没有可用版本时返回 null。</summary>
    public static string? SelectedClsid => Cached.Value.Clsid;

    /// <summary>选中控件的 ProgID / 标题，超时诊断里用来判断是不是选到了过旧版本。</summary>
    public static string? SelectedLabel => Cached.Value.Label;

    private sealed record Candidate(string Clsid, int Version, string Label, int Order);

    private static RdpControlProbeResult Run()
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== RemoteDeskQR / 内嵌 RDP 控件探测报告 ===");
        sb.AppendLine($"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"系统：{Environment.OSVersion.VersionString}");
        sb.AppendLine($"进程：{(IntPtr.Size == 8 ? "x64" : "x86")} / {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"System32\\mstscax.dll：{DescribeDll(Environment.ExpandEnvironmentVariables(@"%WINDIR%\System32\mstscax.dll"))}");
        sb.AppendLine($"SysWOW64\\mstscax.dll：{DescribeDll(Environment.ExpandEnvironmentVariables(@"%WINDIR%\SysWOW64\mstscax.dll"))}");
        sb.AppendLine();

        if (SimulateAllUnavailable)
        {
            sb.AppendLine("自检：模拟所有 CLSID 均不可用（跳过真实探测），用于验证界面的降级路径。");
            sb.AppendLine("SELECTED=(none)");
            return new RdpControlProbeResult(null, null, sb.ToString());
        }

        var candidates = BuildPrimaryCandidates();
        string? selected = null;
        string? selectedLabel = null;
        var tried = 0;

        for (var pass = 0; pass < 2 && selected is null; pass++)
        {
            if (pass == 1)
            {
                // 常规候选全军覆没时才扫一遍 CLSID 全表（数千个键，慢），
                // 用于找出系统里注册过、但不在已知列表里的版本。
                var extra = BuildRegistryClsidCandidates(candidates);
                sb.AppendLine($"--- 补充扫描：注册表里另有 {extra.Count} 个 RDP 控件 CLSID ---");
                candidates.AddRange(extra);
            }

            sb.AppendLine(pass == 0 ? "--- 候选（按版本从新到旧） ---" : "--- 补充候选 ---");

            foreach (var item in candidates.Skip(tried))
            {
                tried++;
                var (hr, ole, detail) = TryActivate(item.Clsid);
                sb.AppendLine($"[{tried}] {item.Clsid}  {item.Label}");
                sb.AppendLine($"     {detail}");
                sb.AppendLine($"     CoCreateInstance=0x{hr:X8}  IOleObject={(ole ? "支持" : "不支持")}"
                              + $"  => {(hr == 0 && ole ? "可用" : "跳过")}");

                if (hr == 0 && ole)
                {
                    selected = item.Clsid;
                    selectedLabel = item.Label;
                    break;
                }
            }
        }

        sb.AppendLine();
        sb.AppendLine(selected is null
            ? "SELECTED=(none)：本机没有任何可实例化的内嵌 RDP 控件，须改用系统 mstsc。"
            : $"SELECTED={selected}  {selectedLabel}");
        sb.AppendLine();
        sb.AppendLine("说明：0x80040111 = CLASS_E_CLASSNOTAVAILABLE（注册表里有 CLSID，但 mstscax.dll");
        sb.AppendLine("的类工厂不支持该版本，常见于系统升级残留 / 精简镜像 / 第三方客户端覆盖注册）；");
        sb.AppendLine("0x80040154 = 未注册类；0x8007007E = 找不到指定模块（多为 DLL 位数不匹配）。");
        sb.AppendLine("程序会自动跳过失败版本与非 mstscax.dll 控件；若一个都不可用，请用");
        sb.AppendLine("「用系统远程桌面打开」降级，或在管理员命令行执行");
        sb.AppendLine("regsvr32 %WINDIR%\\System32\\mstscax.dll 后重试。");
        sb.AppendLine("若 SELECTED 是 version 10 以下的旧控件，它通常无法连上现代 RDP 服务，");
        sb.AppendLine("连接超时后同样请改用「用系统远程桌面打开」。");

        return new RdpControlProbeResult(selected, selectedLabel, sb.ToString());
    }

    /// <summary>硬编码的三代 CLSID + 注册表里所有 MsRdpClient / MsTsc ProgID。</summary>
    private static List<Candidate> BuildPrimaryCandidates()
    {
        var list = new List<Candidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string clsid, int version, string label)
        {
            if (!Guid.TryParse(clsid, out _) || !seen.Add(clsid))
            {
                return;
            }

            list.Add(new Candidate(clsid, version, label, list.Count));
        }

        if (SimulateUnavailableFirst)
        {
            Add(BogusClsid, 99, "自检注入：未注册的假 CLSID（验证失败后继续回退）");
        }

        Add(RdpActiveXHost.ClsidV12, 12, "Microsoft RDP Client Control - version 12");
        Add(RdpActiveXHost.ClsidV11, 11, "Microsoft RDP Client Control - version 11");
        Add(RdpActiveXHost.ClsidV10, 10, "Microsoft RDP Client Control (redistributable) - version 10");

        try
        {
            foreach (var progId in Registry.ClassesRoot.GetSubKeyNames())
            {
                if (!progId.StartsWith("MsRdpClient.", StringComparison.OrdinalIgnoreCase)
                    && !progId.StartsWith("MsTsc.", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                using var key = Registry.ClassesRoot.OpenSubKey(progId + @"\CLSID");
                if (key?.GetValue("") is not string clsid)
                {
                    continue;
                }

                Add(clsid, ParseVersion(progId), $"ProgID {progId}");
            }
        }
        catch (Exception ex)
        {
            list.Add(new Candidate(string.Empty, 0, $"ProgID 枚举失败：{ex.Message}", list.Count));
        }

        return Sort(list);
    }

    /// <summary>
    /// 扫 HKCR\CLSID，挑出 InprocServer32 指向 mstscax.dll 且标题像 RDP 控件的 CLSID。
    /// 这一步较慢，只在主候选全部失败时执行；主要用来兜住未来新版本（v13+）。
    /// </summary>
    private static List<Candidate> BuildRegistryClsidCandidates(List<Candidate> existing)
    {
        var list = new List<Candidate>();
        var seen = existing.Select(c => c.Clsid).ToHashSet(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var root = Registry.ClassesRoot.OpenSubKey("CLSID");
            if (root is null)
            {
                return list;
            }

            foreach (var clsid in root.GetSubKeyNames())
            {
                if (!clsid.StartsWith('{') || !seen.Add(clsid))
                {
                    continue;
                }

                using var serverKey = root.OpenSubKey(clsid + @"\InprocServer32");
                if (serverKey?.GetValue("") is not string server
                    || !server.EndsWith("mstscax.dll", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                using var classKey = root.OpenSubKey(clsid);
                var title = classKey?.GetValue("") as string ?? string.Empty;
                if (!title.Contains("RDP Client", StringComparison.OrdinalIgnoreCase)
                    && !title.Contains("Terminal Services", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                list.Add(new Candidate(clsid, ParseVersion(title), title, list.Count));
            }
        }
        catch (Exception ex)
        {
            list.Add(new Candidate(string.Empty, 0, $"CLSID 扫描失败：{ex.Message}", list.Count));
        }

        return Sort(list);
    }

    private static List<Candidate> Sort(List<Candidate> source) =>
        source.Where(c => !string.IsNullOrEmpty(c.Clsid))
              // version < 10 的老控件（MsTsc.MsTscAx.1 之类）连现代 RDP 服务基本无望，
              // 即使能实例化也排到最后，只有在没有新版本时才轮到它。
              .OrderByDescending(c => c.Version >= 10 ? 1 : 0)
              .ThenByDescending(c => c.Version)
              .ThenBy(c => c.Order)
              .ToList();

    private static int ParseVersion(string text)
    {
        var match = Regex.Match(text, @"version\s*\.?\s*(\d+)", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            match = Regex.Match(text, @"\.(\d+)\s*$");
        }

        return match.Success && int.TryParse(match.Groups[1].Value, out var value) ? value : 0;
    }

    /// <summary>真实激活一次：CoCreateInstance + IOleObject 检查，随后立即释放。</summary>
    private static (int Hr, bool OleObject, string Detail) TryActivate(string clsid)
    {
        if (!Guid.TryParse(clsid, out var guid))
        {
            return (-1, false, "CLSID 格式无效");
        }

        var server = ReadInprocServer(clsid);

        // 只认 Windows 自带 mstscax.dll。能 CoCreateInstance + 支持 IOleObject 的 COM
        // 控件不一定是 RDP 客户端：第三方客户端也可能注册 MsRdpClient.* ProgID。
        // 挑中那种控件的表现恰恰是「不报错，但 Connect 之后一直白屏」。
        if (!server.Contains("mstscax.dll", StringComparison.OrdinalIgnoreCase)
            || server.Contains("文件缺失", StringComparison.OrdinalIgnoreCase)
            || server.Contains("无 InprocServer32", StringComparison.OrdinalIgnoreCase))
        {
            return (-1, false, $"注册：{server}（非系统 mstscax.dll，跳过）");
        }

        var iid = IidIUnknown;
        IntPtr unknown;

        int hr;
        try
        {
            hr = CoCreateInstance(ref guid, IntPtr.Zero, ClsctxServer, ref iid, out unknown);
        }
        catch (Exception ex)
        {
            return (-1, false, $"注册：{server}；调用异常：{ex.Message}");
        }

        if (hr != 0 || unknown == IntPtr.Zero)
        {
            return (hr, false, $"注册：{server}");
        }

        var ole = false;
        try
        {
            var oleIid = IidIOleObject;
            var oleHr = Marshal.QueryInterface(unknown, in oleIid, out var olePtr);
            ole = oleHr == 0;
            if (olePtr != IntPtr.Zero)
            {
                Marshal.Release(olePtr);
            }
        }
        finally
        {
            Marshal.Release(unknown);
        }

        return (0, ole, $"注册：{server}");
    }

    private static string ReadInprocServer(string clsid)
    {
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid}\InprocServer32");
            var value = key?.GetValue("") as string;
            if (string.IsNullOrWhiteSpace(value))
            {
                return "无 InprocServer32";
            }

            var full = Environment.ExpandEnvironmentVariables(value);
            return File.Exists(full) ? $"{full}（存在）" : $"{full}（文件缺失）";
        }
        catch (Exception ex)
        {
            return $"读取失败：{ex.Message}";
        }
    }

    private static string DescribeDll(string path)
    {
        if (!File.Exists(path))
        {
            return "文件缺失";
        }

        string arch = "未知";
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream);
            stream.Position = 0x3C;
            var peOffset = reader.ReadInt32();
            stream.Position = peOffset + 4;
            arch = reader.ReadUInt16() switch
            {
                0x8664 => "x64",
                0x014C => "x86",
                0xAA64 => "ARM64",
                var other => $"0x{other:X4}"
            };
        }
        catch (Exception)
        {
            // 读不出 PE 头不影响探测结论
        }

        string version;
        try
        {
            version = FileVersionInfo.GetVersionInfo(path).FileVersion ?? "?";
        }
        catch (Exception)
        {
            version = "?";
        }

        return $"{arch}, ver={version}, {new FileInfo(path).Length} bytes";
    }
}
