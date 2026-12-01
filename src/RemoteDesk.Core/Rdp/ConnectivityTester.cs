using System.Diagnostics;
using System.Net.Sockets;
using RemoteDesk.Core.Models;
using RemoteDesk.Core.Proxy;
using RemoteDesk.Core.Tunnel;

namespace RemoteDesk.Core.Rdp;

/// <summary>代理 + 目标可达性探测，用于界面上的「测试连通性」。</summary>
public static class ConnectivityTester
{
    /// <param name="Steps">分阶段明细。出问题时能一眼看出断在「本机→代理」还是「代理→目标」。</param>
    /// <param name="ConnectMilliseconds">
    /// 一次完整建链的耗时（连代理 → 代理认证/CONNECT → 到达目标），失败时为 null。
    /// 气泡上的「建链 xx ms」用它，而不是 <see cref="Elapsed"/>——后者还包含阶段一那次
    /// 单独探代理端口的连接，会把同一段网络耗时算两遍，数字偏大。
    /// </param>
    public sealed record Result(bool Success, string Message, TimeSpan Elapsed,
        IReadOnlyList<string> Steps, int? ConnectMilliseconds = null)
    {
        public string ElapsedText => $"{Elapsed.TotalMilliseconds:F0} ms";
    }

    /// <summary>
    /// 完整走一遍「连代理 → CONNECT/握手 → 到达目标 → 断开」。
    /// 只验证 TCP 层（以及代理认证）是否通，不验证 RDP 凭据。
    /// </summary>
    public static async Task<Result> TestAsync(ProxySettings proxy, string host, int port,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var steps = new List<string>();

        try
        {
            if (proxy.Type != ProxyType.None)
            {
                // 阶段一：只连代理端口。把「本机 → 代理」这一段单独拎出来，
                // 否则 SOCKS/HTTP 握手失败会盖住更底层的 TCP 失败，用户无从判断该改哪里。
                var stageSw = Stopwatch.StartNew();
                try
                {
                    using var probe = await ProxySocket.ConnectAsync(proxy.Host, proxy.Port,
                        proxy.ConnectTimeoutSeconds, "代理", cancellationToken).ConfigureAwait(false);

                    stageSw.Stop();
                    steps.Add($"① 代理端口 {proxy.Host}:{proxy.Port} 可达（{stageSw.ElapsedMilliseconds} ms）");
                }
                catch (ProxyException ex)
                {
                    stageSw.Stop();
                    steps.Add($"① 代理端口 {proxy.Host}:{proxy.Port} 不可达");
                    return Failure(sw, steps,
                        $"卡在第一步「本机 → 代理」：\n{ex.Message}");
                }
            }

            // 阶段二：完整握手 + 到达目标
            var connector = ProxyConnectorFactory.Create(proxy);
            var handshakeSw = Stopwatch.StartNew();

            await using (var conn = await connector.ConnectAsync(host, port, cancellationToken)
                             .ConfigureAwait(false))
            {
                handshakeSw.Stop();
            }

            var via = proxy.Type == ProxyType.None ? "直连" : $"经 {connector.DisplayName}";
            steps.Add(proxy.Type == ProxyType.None
                ? $"① 目标 {host}:{port} TCP 可达（{handshakeSw.ElapsedMilliseconds} ms）"
                : $"② {connector.DisplayName} 握手完成，已打通到 {host}:{port}（{handshakeSw.ElapsedMilliseconds} ms）");

            sw.Stop();
            return new Result(true,
                $"成功：{via} → {host}:{port} 通道可用\n" + string.Join('\n', steps),
                sw.Elapsed, steps, (int)Math.Round(handshakeSw.Elapsed.TotalMilliseconds));
        }
        catch (ProxyException ex)
        {
            sw.Stop();
            steps.Add($"② {(proxy.Type == ProxyType.None ? "目标" : "代理握手")}失败");

            var scope = proxy.Type == ProxyType.None
                ? $"卡在「本机 → 目标 {host}:{port}」："
                : $"代理端口是通的，卡在「代理 → 目标 {host}:{port}」或代理握手：";

            return Failure(sw, steps, scope + "\n" + ex.Message);
        }
        catch (Exception ex)
        {
            sw.Stop();
            steps.Add($"探测异常：{ex.GetType().Name}");
            return Failure(sw, steps, $"探测失败：{ex.Message}");
        }
    }

    private static Result Failure(Stopwatch sw, List<string> steps, string message)
    {
        sw.Stop();
        return new Result(false, message + "\n\n" + string.Join('\n', steps), sw.Elapsed, steps);
    }

    /// <summary>
    /// 端到端连通性结果。四个阶段全通才算 <see cref="Success"/>：
    /// 本机 → 隧道 → 代理（认证 / CONNECT）→ 远程主机的 RDP 服务。
    /// </summary>
    /// <param name="RttMilliseconds">客户端 ↔ 远程主机的往返时延（X.224 握手往返），失败为 null。</param>
    /// <param name="SetupMilliseconds">建链耗时（本机连隧道 → 经代理到达目标），失败为 null。</param>
    public sealed record EndToEndResult(bool Success, string Message, IReadOnlyList<string> Steps,
        int? RttMilliseconds, int? SetupMilliseconds)
    {
        public string Summary =>
            Success
                ? $"延时 {RttMilliseconds} ms · 建链 {SetupMilliseconds} ms"
                : "未通过";
    }

    // 与 App 侧 RdpSecurityNegotiation 里那份完全一致：TPKT(4) + X.224 CR(7) + RDP_NEG_REQ(8)。
    // X.224 的 class 字节必须是 0x00（写 0x01 会被服务器 RST）。
    private static readonly byte[] X224ConnectionRequest =
    {
        0x03, 0x00, 0x00, 0x13,
        0x0E, 0xE0, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x01, 0x00, 0x08, 0x00,
        0x0B, 0x00, 0x00, 0x00
    };

    /// <summary>
    /// 端到端探测：本机 → 隧道 → 代理 → 远程主机，四段都通才算通。
    /// 传了 pveHost/pvePort 时再加一道 PVE 宿主机在线校验（⑤），
    /// 避免"RDP 端口有回应但 PVE 没开机"被误判成主机可用。
    ///
    /// 与 <see cref="TestAsync"/> 的差别正是「准不准」的关键：
    /// 1) 走的是真正给 RDP 控件用的那条隧道（TunnelServer），代理认证、CONNECT 全部按实际路径执行；
    /// 2) 通道建立后还要和远端做一次 X.224 握手——只有 RDP 服务真的回话才判通，
    ///    「端口开着但服务没起来 / 端口上不是 RDP」不会再被误判成可用；
    /// 3) 延时取这次握手的往返时间，是客户端 ↔ 远程主机的 RTT；建链耗时单独给，
    ///    两者分开报，不会把代理拨号的时间混进时延里。
    /// </summary>
    public static async Task<EndToEndResult> TestEndToEndAsync(ProxySettings proxy, string host, int port,
        string? bindAddress = null, CancellationToken cancellationToken = default,
        string? pveHost = null, int pvePort = 0)
    {
        var steps = new List<string>();
        var channelReady = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialFailed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialErrors = new List<string>();
        TunnelServer? tunnel = null;

        try
        {
            IProxyConnector connector;
            try
            {
                connector = ProxyConnectorFactory.Create(proxy);
            }
            catch (Exception ex)
            {
                return EndFail(steps, $"代理配置无效：{ex.Message}");
            }

            var setupSw = Stopwatch.StartNew();
            try
            {
                tunnel = TunnelServer.Start(connector, host, port, 0, bindAddress);
            }
            catch (Exception ex)
            {
                return EndFail(steps, $"本机隧道启动失败：{ex.Message}");
            }

            tunnel.Log += (_, e) =>
            {
                if (e.Level != TunnelLogLevel.Error)
                {
                    return;
                }

                lock (dialErrors)
                {
                    dialErrors.Add(e.Message);
                }

                // 建链一失败就立刻收工，不要干等满超时
                dialFailed.TrySetResult(e.Message);
            };

            tunnel.ChannelEstablished += (_, index) => channelReady.TrySetResult(index);
            steps.Add($"① 本机隧道已就绪：{tunnel.BindAddress}:{tunnel.LocalPort}");

            using var client = new TcpClient();
            try
            {
                await client.ConnectAsync(System.Net.IPAddress.Parse(tunnel.BindAddress), tunnel.LocalPort,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return EndFail(steps, $"卡在「本机 → 隧道」：{ex.Message}");
            }

            steps.Add("② 本机 → 隧道 已接通");

            // 等隧道把这条本地连接经代理打通到目标；建立失败会在这里暴露
            var dialTimeoutMs = Math.Max(5000, proxy.ConnectTimeoutSeconds * 1000 + 4000);
            var ready = await Task.WhenAny(channelReady.Task, dialFailed.Task,
                Task.Delay(dialTimeoutMs, cancellationToken)).ConfigureAwait(false);

            if (ready == dialFailed.Task)
            {
                steps.Add("③ 隧道 → 代理 → 目标 未建立");
                return EndFail(steps,
                    $"卡在「隧道 → 代理 → 远程主机 {host}:{port}」：\n{StripDialPrefix(dialFailed.Task.Result)}");
            }

            if (ready != channelReady.Task)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string detail;
                lock (dialErrors)
                {
                    detail = dialErrors.Count > 0 ? dialErrors[^1] : string.Empty;
                }

                if (string.IsNullOrEmpty(detail) && tunnel.LastDialError is { } last)
                {
                    detail = last;
                }

                steps.Add("③ 隧道 → 代理 → 目标 未建立");
                return EndFail(steps,
                    $"卡在「隧道 → 代理 → 远程主机 {host}:{port}」："
                    + (string.IsNullOrEmpty(detail) ? "通道在超时时间内没有建立" : detail));
            }

            setupSw.Stop();
            var channelIndex = channelReady.Task.Result;
            steps.Add(proxy.Type == ProxyType.None
                ? $"③ 隧道 → 目标 {host}:{port} TCP 已打通（#{channelIndex}，{setupSw.ElapsedMilliseconds} ms）"
                : $"③ 隧道 → {connector.DisplayName} → {host}:{port} 已打通（#{channelIndex}，{setupSw.ElapsedMilliseconds} ms）");

            // 只有 RDP 服务回话才算通：发一次 X.224 连接请求，等它的连接确认
            var stream = client.GetStream();

            var rttSw = Stopwatch.StartNew();
            await stream.WriteAsync(X224ConnectionRequest, cancellationToken).ConfigureAwait(false);
            var buffer = new byte[64];
            var filled = await ReadUpToAsync(stream, buffer, 11, 8000, cancellationToken).ConfigureAwait(false);
            rttSw.Stop();

            if (filled < 11)
            {
                steps.Add($"④ 目标 {host}:{port} 没有回应 RDP 握手（收到 {filled} 字节）");
                return EndFail(steps,
                    $"通道已建立，但远程主机 {host}:{port} 上的 RDP 服务没有回应握手——"
                    + "端口可能是通的，但服务没起来、被中间设备截断，或该端口不是远程桌面。");
            }

            if (buffer[5] != 0xD0)
            {
                steps.Add($"④ 目标 {host}:{port} 有响应，但 X.224 代码是 0x{buffer[5]:X2}");
                return EndFail(steps,
                    $"通道已建立，但 {host}:{port} 回的不是 RDP 连接确认（X.224 代码 0x{buffer[5]:X2}），"
                    + "该端口上跑的可能不是远程桌面服务。");
            }

            var rtt = (int)Math.Round(rttSw.Elapsed.TotalMilliseconds);
            steps.Add($"④ 远程主机的 RDP 服务已回应握手，往返 {rtt} ms");

            // ⑤ 配了开机唤醒的主机：PVE 宿主机必须在线。否则即使 RDP 端口上有东西回话，
            //    也说明请求被代理/转发引到了别处，不能算这台主机真的可用。
            if (!string.IsNullOrWhiteSpace(pveHost) && pvePort is > 0 and <= 65535)
            {
                var pve = await TestAsync(proxy, pveHost, pvePort, cancellationToken).ConfigureAwait(false);
                if (!pve.Success)
                {
                    steps.Add($"⑤ PVE 管理端口 {pveHost}:{pvePort} 不可达");
                    return new EndToEndResult(false,
                        $"RDP 通道已通，但 PVE 管理端口 {pveHost}:{pvePort} 不可达——"
                        + "这台主机按配置应在 PVE 上，宿主机未上线时不应判为连通。\n"
                        + pve.Message,
                        steps, rtt, (int)Math.Round(setupSw.Elapsed.TotalMilliseconds));
                }

                steps.Add($"⑤ PVE 管理端口 {pveHost}:{pvePort} 可达");
            }

            return new EndToEndResult(true,
                $"成功：本机 → 隧道 → {(proxy.Type == ProxyType.None ? "直连" : connector.DisplayName)} → {host}:{port} 全链路可用\n"
                + string.Join('\n', steps),
                steps, rtt, (int)Math.Round(setupSw.Elapsed.TotalMilliseconds));
        }
        catch (OperationCanceledException)
        {
            return EndFail(steps, "探测已取消");
        }
        catch (Exception ex)
        {
            return EndFail(steps, $"探测失败：{ex.Message}");
        }
        finally
        {
            if (tunnel is not null)
            {
                await tunnel.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static EndToEndResult EndFail(List<string> steps, string message)
        => new(false, message + "\n\n" + string.Join('\n', steps), steps.ToArray(), null, null);

    /// <summary>隧道日志是「#1 建立通道失败：原因」，界面上只留原因。</summary>
    private static string StripDialPrefix(string message)
    {
        var index = message.IndexOf('：');
        return message.StartsWith('#') && index >= 0 && index + 1 < message.Length
            ? message[(index + 1)..].Trim()
            : message;
    }

    /// <summary>按长度读满；超时就把已收到的字节交回去，由调用方判断是「没回应」还是「回的不对」。</summary>
    private static async Task<int> ReadUpToAsync(NetworkStream stream, byte[] buffer, int wanted,
        int timeoutMs, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeoutMs);

        var filled = 0;
        try
        {
            while (filled < wanted)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(filled, wanted - filled), cts.Token)
                    .ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                filled += read;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // 读超时：把已有的字节带回去
        }

        return filled;
    }
}
