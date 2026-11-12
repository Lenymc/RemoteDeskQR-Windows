using System.Diagnostics;
using RemoteDesk.Core.Models;
using RemoteDesk.Core.Proxy;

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
}
