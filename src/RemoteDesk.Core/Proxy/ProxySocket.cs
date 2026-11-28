using System.Net;
using System.Net.Sockets;

namespace RemoteDesk.Core.Proxy;

/// <summary>
/// 建立到「下一跳」（代理服务器或直连目标）的 TCP 连接。
/// 统一解决四件事，避免每个连接器各写一遍还写错：
///   1. 地址族显式指定 —— IPv4 字面量就用 AF_INET，不走双栈映射（双栈在部分 WFP 策略下会被判成异类流量）；
///   2. 多地址回退 —— 域名解析出多个 A/AAAA 时逐个尝试，IPv4 优先；
///   3. 硬超时 —— Socket.ConnectAsync 传取消令牌时，取消有时并不能及时中止挂起的 SYN，
///      实测会出现「配置 10 秒却卡 30 秒」。这里用 Task.WhenAny 自己掐表；
///   4. 错误码中文化 + 瞬时失败重试。
/// </summary>
internal static class ProxySocket
{
    /// <summary>同一地址的重试次数。WSAEACCES 这类失败具有偶发性，值得立刻重试一次。</summary>
    private const int MaxAttemptsPerAddress = 2;

    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(250);

    public static async Task<TcpClient> ConnectAsync(string host, int port, int timeoutSeconds,
        string roleDescription, CancellationToken cancellationToken)
    {
        EndpointUtil.EnsureTarget(host, port);

        var bareHost = EndpointUtil.StripBrackets(host);
        var endpoints = await ResolveAsync(bareHost, roleDescription, cancellationToken).ConfigureAwait(false);
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        SocketException? lastFailure = null;

        foreach (var endpoint in endpoints)
        {
            for (var attempt = 1; attempt <= MaxAttemptsPerAddress; attempt++)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.FromMilliseconds(80))
                {
                    throw BuildTimeout(roleDescription, host, port, timeoutSeconds, lastFailure);
                }

                var client = new TcpClient(endpoint.AddressFamily) { NoDelay = true };

                try
                {
                    // 不用带 CancellationToken 的那个重载：它对「已经发出 SYN 但没回应」的连接中止不及时
                    // （实测配 10 秒超时也要等 30 秒才返回）。改为自己掐表，超时后直接关闭 socket。
                    var connectTask = client.ConnectAsync(endpoint, port);
                    var winner = await Task.WhenAny(connectTask, Task.Delay(remaining, cancellationToken))
                        .ConfigureAwait(false);

                    if (winner != connectTask)
                    {
                        client.Dispose();
                        Observe(connectTask);
                        cancellationToken.ThrowIfCancellationRequested();
                        throw BuildTimeout(roleDescription, host, port, timeoutSeconds, lastFailure);
                    }

                    await connectTask.ConfigureAwait(false);
                    return client;
                }
                catch (SocketException ex)
                {
                    client.Dispose();
                    lastFailure = ex;

                    if (attempt < MaxAttemptsPerAddress && IsTransient(ex.SocketErrorCode))
                    {
                        await Task.Delay(RetryDelay, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    break; // 换下一个地址再试
                }
                catch
                {
                    client.Dispose();
                    throw;
                }
            }
        }

        throw new ProxyException(
            $"{roleDescription} {host}:{port} 连接失败：{Describe(lastFailure)}", lastFailure);
    }

    private static async Task<IPAddress[]> ResolveAsync(string host, string roleDescription,
        CancellationToken cancellationToken)
    {
        if (IPAddress.TryParse(host, out var literal))
        {
            return new[] { literal };
        }

        IPAddress[] list;
        try
        {
            list = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
        }
        catch (SocketException ex)
        {
            throw new ProxyException(
                $"{roleDescription} 地址 {host} 解析失败（{ex.SocketErrorCode}）。"
                + "请检查拼写、DNS 设置，或改填 IP 地址。", ex);
        }

        if (list.Length == 0)
        {
            throw new ProxyException($"{roleDescription} 地址 {host} 没有解析到任何 IP。");
        }

        return list.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).ToArray();
    }

    /// <summary>只对「偶发、可能自愈」的错误重试；连接被拒绝之类重试也是白费。</summary>
    private static bool IsTransient(SocketError error) => error switch
    {
        SocketError.AccessDenied => true,     // WSAEACCES：本地策略/过滤驱动偶发拦截
        SocketError.Interrupted => true,      // WSAEINTR：被信号打断
        _ => false
    };

    private static ProxyException BuildTimeout(string roleDescription, string host, int port,
        int timeoutSeconds, SocketException? last)
    {
        var extra = last is null ? string.Empty : $"（最后一次错误：{last.SocketErrorCode}）";
        return new ProxyException(
            $"{roleDescription} {host}:{port} 在 {timeoutSeconds} 秒内没有完成 TCP 连接{extra}。"
            + "常见原因：地址写错、主机不在线、中间防火墙静默丢包、或本机流量被安全软件拦下。");
    }

    private static string Describe(SocketException? ex)
    {
        if (ex is null)
        {
            return "没有可用的目标地址";
        }

        var hint = ex.SocketErrorCode switch
        {
            SocketError.ConnectionRefused =>
                "目标端口没有服务在监听（或对端防火墙直接回了 RST）。请确认代理/远程主机端口填对了，服务确实在跑。",

            SocketError.AccessDenied =>
                "本机安全策略不允许这次出站连接（WSAEACCES 10013）。这不是网络不通，而是被本机拦了。"
                + "常见来源：① 安全软件/EDR 的进程规则拦了本程序；② VPN 或代理客户端的 TUN/驱动级拦截；"
                + "③ 端口落在系统保留段。验证办法：在命令行执行 "
                + "\"curl -v --connect-timeout 5 http://<同样的地址>:<同样的端口>\"，"
                + "若 curl 能连上而本程序不能，基本可确定是「按进程拦截」，把 RemoteDesk.exe 加进白名单即可。",

            SocketError.TimedOut =>
                "连接超时，SYN 没有收到回应。多为中间防火墙静默丢包，或目标主机已关机。",

            SocketError.HostUnreachable or SocketError.NetworkUnreachable =>
                "网络或主机不可达。请检查本机是否和目标在同一网段、路由/VPN 是否已连上。",

            SocketError.HostNotFound or SocketError.NoData =>
                "域名解析不到地址。",

            SocketError.ConnectionReset =>
                "连接被对端重置（RST）。可能是目标端口未开放，或中间设备主动阻断。",

            _ => "系统返回的套接字错误。"
        };

        return $"{hint}（{(int)ex.SocketErrorCode} {ex.SocketErrorCode}）";
    }

    /// <summary>超时后挂起的连接任务仍可能迟到失败，这里把异常吃掉，避免 UnobservedTaskException。</summary>
    private static void Observe(Task task) =>
        _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
}
