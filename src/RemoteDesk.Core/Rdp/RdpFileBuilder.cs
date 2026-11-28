using System.Text;
using RemoteDesk.Core.Models;

namespace RemoteDesk.Core.Rdp;

/// <summary>
/// 生成 mstsc 使用的 .rdp 文件内容。
/// 所有键名与取值都遵循 Windows 远程桌面客户端的官方 .rdp 配置项，
/// 因此行为与在系统「远程桌面连接」里手动勾选完全一致。
/// </summary>
public static class RdpFileBuilder
{
    /// <summary>
    /// 构造 .rdp 内容。localHost/localPort 是本地隧道入口（该连接专属的回环地址 + 端口）。
    /// userName 建议传 <c>DOMAIN\user</c> 或 UPN 形式，与写入凭据管理器的账户保持一致。
    /// </summary>
    public static string Build(RdpOptions o, string localHost, int localPort, string? userName = null)
    {
        ArgumentNullException.ThrowIfNull(o);

        var sb = new StringBuilder(1024);

        // .rdp 的行格式固定为 key:type:value，冒号后直接跟值，不能有空白
        void Add(string key, string value) => sb.Append(key).Append(value).Append("\r\n");

        // ---- 显示 ----
        Add("screen mode id:i:", o.FullScreen ? "2" : "1");
        Add("use multimon:i:", o.UseMultiMon ? "1" : "0");
        if (o.UseMultiMon && !string.IsNullOrWhiteSpace(o.SelectedMonitors))
        {
            Add("selectedmonitors:s:", o.SelectedMonitors.Replace(" ", string.Empty));
        }

        if (!o.FullScreen)
        {
            Add("desktopwidth:i:", o.DesktopWidth.ToString());
            Add("desktopheight:i:", o.DesktopHeight.ToString());
            Add("smart sizing:i:", "1");
        }

        Add("session bpp:i:", o.ColorDepth.ToString());
        Add("dynamic resolution:i:", o.DynamicResolution ? "1" : "0");
        Add("displayconnectionbar:i:", "1");
        Add("compression:i:", "1");
        Add("keyboardhook:i:", "2");
        Add("videoplaybackmode:i:", "1");

        // ---- 性能/体验 ----
        Add("connection type:i:", o.ConnectionType.ToString());
        Add("networkautodetect:i:", "1");
        Add("bandwidthautodetect:i:", "1");
        Add("disable wallpaper:i:", o.Wallpaper ? "0" : "1");
        Add("allow font smoothing:i:", o.FontSmoothing ? "1" : "0");
        Add("allow desktop composition:i:", o.DesktopComposition ? "1" : "0");
        Add("disable full window drag:i:", o.ShowFullWindowDrag ? "0" : "1");
        Add("disable menu anims:i:", o.MenuAnimations ? "0" : "1");
        Add("disable themes:i:", o.Themes ? "0" : "1");
        Add("disable cursor setting:i:", "0");
        Add("bitmapcachepersistenable:i:", "1");

        // ---- 目标地址（关键：指向本地隧道）----
        Add("full address:s:", $"{localHost}:{localPort}");

        // ---- 身份与安全 ----
        Add("authentication level:i:", o.IgnoreServerCertificate ? "0" : "2");
        Add("prompt for credentials:i:", "0");
        Add("promptcredentialonce:i:", "0");
        Add("negotiate security layer:i:", o.EnableNla ? "1" : "0");
        Add("enablecredsspsupport:i:", o.EnableNla ? "1" : "0");
        Add("autoreconnection enabled:i:", o.AutoReconnect ? "1" : "0");

        if (!string.IsNullOrWhiteSpace(userName))
        {
            Add("username:s:", userName);
        }

        // ---- 重定向 ----
        Add("audiomode:i:", ((int)o.Audio).ToString());
        Add("audiocapturemode:i:", o.AudioCapture ? "1" : "0");
        Add("redirectclipboard:i:", o.RedirectClipboard ? "1" : "0");
        Add("redirectprinters:i:", o.RedirectPrinters ? "1" : "0");
        Add("redirectsmartcards:i:", o.RedirectSmartCards ? "1" : "0");
        Add("redirectcomports:i:", o.RedirectComPorts ? "1" : "0");
        Add("redirectposdevices:i:", o.RedirectPosDevices ? "1" : "0");

        if (o.RedirectDrives)
        {
            var drives = string.IsNullOrWhiteSpace(o.DriveList)
                ? "*"
                : string.Join(';', o.DriveList
                    .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(NormalizeDrive));
            Add("drivestoredirect:s:", drives);
        }
        else
        {
            Add("drivestoredirect:s:", string.Empty);
        }

        Add("usbdevicestoredirect:s:", string.Empty);
        Add("devicestoredirect:s:", string.Empty);
        Add("camerastoredirect:s:", string.Empty);

        // ---- RemoteApp / 替代外壳 ----
        if (!string.IsNullOrWhiteSpace(o.AlternateShell))
        {
            Add("remoteapplicationmode:i:", "0");
            Add("alternate shell:s:", o.AlternateShell);
            if (!string.IsNullOrWhiteSpace(o.ShellWorkingDirectory))
            {
                Add("shell working directory:s:", o.ShellWorkingDirectory);
            }
        }

        // ---- 网关一律不用（我们走的是自己的代理隧道）----
        Add("gatewayhostname:s:", string.Empty);
        Add("gatewayusagemethod:i:", "0");
        Add("gatewaycredentialssource:i:", "4");
        Add("gatewayprofileusagemethod:i:", "0");
        Add("gatewaybrokeringtype:i:", "0");
        Add("use redirection server name:i:", "0");
        Add("rdgiskdcproxy:i:", "0");
        Add("kdcproxyname:s:", string.Empty);

        return sb.ToString();
    }

    /// <summary>把 "C" / "C:" / "C:\" 统一成 .rdp 需要的 "C:\"；通配符原样保留。</summary>
    private static string NormalizeDrive(string raw)
    {
        var d = raw.Trim();
        if (d is "*" or "DynamicDrives")
        {
            return d;
        }

        if (!d.EndsWith(':'))
        {
            d += ":";
        }

        if (!d.EndsWith('\\'))
        {
            d += "\\";
        }

        return d;
    }

    /// <summary>写盘。mstsc 要求 .rdp 为 UTF-16 LE（带 BOM）。</summary>
    public static void WriteFile(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(path, content, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
    }
}
