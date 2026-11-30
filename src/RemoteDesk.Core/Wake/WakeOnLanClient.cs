using System.Diagnostics;
using System.Text;
using RemoteDesk.Core.Models;
using RemoteDesk.Core.Proxy;

namespace RemoteDesk.Core.Wake;

/// <summary>
/// 经现有代理（SOCKS5 / HTTP CONNECT / 直连）向 Debian 上的 wol-server 发一次唤醒请求。
///
/// 不引入 HttpClient：当前项目零 NuGet 依赖，而且 HttpClient 不会走我们自己的
/// IProxyConnector。这里直接复用隧道那套连接器打通到中继，再在裸流上写一个最小的
/// HTTP/1.1 GET —— 与「测试连通性」复用同一条代理链路，DNS 也交给代理端解析。
///
/// daltonbr/wol-server 的接口是 GET /wake?mac=..&amp;ip=..，ip（广播地址）必填。
/// </summary>
public static class WakeOnLanClient
{
    public sealed record Result(bool Success, string Message, IReadOnlyList<string> Steps,
        int? StatusCode = null)
    {
        public string StatusText => StatusCode is { } code ? $"HTTP {code}" : "无响应";
    }

    /// <param name="proxy">唤醒请求走的代理，取主机当前用的那条（与 RDP 相同）。</param>
    /// <param name="relay">Debian 唤醒中继配置。</param>
    /// <param name="macAddress">目标网卡 MAC，三种写法都收，内部规范化。</param>
    public static async Task<Result> WakeAsync(ProxySettings proxy, WakeRelaySettings relay,
        string macAddress, CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var steps = new List<string>();

        if (WakeOnLanSettings.NormalizeMac(macAddress) is not { } mac)
        {
            return Fail(steps, "MAC 地址格式不对，应形如 AA:BB:CC:DD:EE:FF");
        }

        if (relay.Validate() is { } configError)
        {
            return Fail(steps, $"唤醒中继配置不完整：{configError}");
        }

        IProxyConnector connector;
        try
        {
            connector = ProxyConnectorFactory.Create(proxy);
        }
        catch (Exception ex)
        {
            return Fail(steps, $"代理配置无效：{ex.Message}");
        }

        try
        {
            await using var connection = await connector
                .ConnectAsync(relay.Host, relay.Port, cancellationToken).ConfigureAwait(false);

            steps.Add($"① 经 {connector.DisplayName} 打通到唤醒中继 {relay.Host}:{relay.Port}");

            var path = relay.ServicePath.StartsWith('/') ? relay.ServicePath : "/" + relay.ServicePath;
            var query = $"mac={Uri.EscapeDataString(mac)}&ip={Uri.EscapeDataString(relay.BroadcastAddress.Trim())}";
            var request =
                $"GET {path}?{query} HTTP/1.1\r\n" +
                $"Host: {EndpointUtil.ToAuthority(relay.Host, relay.Port)}\r\n" +
                "User-Agent: RemoteDeskQR\r\n" +
                "Accept: */*\r\n" +
                "Connection: close\r\n\r\n";

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(relay.HttpTimeoutSeconds));

            await ProxyIo.WriteAsync(connection.Stream, Encoding.ASCII.GetBytes(request), timeout.Token)
                .ConfigureAwait(false);

            var head = await ProxyIo.ReadHttpHeadAsync(connection.Stream, timeout.Token).ConfigureAwait(false);
            var statusLine = head.Split('\r', '\n')[0];
            var parts = statusLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var code = parts.Length >= 2 && int.TryParse(parts[1], out var parsed) ? parsed : 0;

            sw.Stop();
            if (code is >= 200 and < 300)
            {
                steps.Add($"② 中继已接受唤醒请求（{statusLine}，{sw.ElapsedMilliseconds} ms）");
                return new Result(true,
                    $"已请求唤醒 {mac}：{statusLine}\n" + string.Join('\n', steps), steps, code);
            }

            steps.Add($"② 中继返回 {statusLine}");
            return new Result(false,
                $"唤醒请求失败：中继返回 {statusLine}\n" + string.Join('\n', steps), steps, code);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            steps.Add($"② 等待中继响应超时（{relay.HttpTimeoutSeconds} 秒）");
            return new Result(false, "唤醒请求超时：中继在规定时间内没有响应\n" + string.Join('\n', steps), steps);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            steps.Add("② 唤醒已取消");
            return new Result(false, "唤醒已取消\n" + string.Join('\n', steps), steps);
        }
        catch (ProxyException ex)
        {
            sw.Stop();
            steps.Add($"② 到中继的链路不通：{ex.Message}");
            return new Result(false, "唤醒失败：无法连到唤醒中继\n" + string.Join('\n', steps), steps);
        }
        catch (Exception ex)
        {
            sw.Stop();
            steps.Add($"② 唤醒异常：{ex.GetType().Name} {ex.Message}");
            return new Result(false, $"唤醒失败：{ex.Message}\n" + string.Join('\n', steps), steps);
        }
    }

    private static Result Fail(List<string> steps, string message)
    {
        return new Result(false, message, steps);
    }
}
