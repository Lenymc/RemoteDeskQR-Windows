using System.Net.Sockets;
using System.Text;

namespace RemoteDesk.Core.Proxy;

/// <summary>
/// HTTP 代理（CONNECT 方法）。适用于 Squid / CCProxy / nginx stream / 企业正向代理等。
/// 认证方式为 Basic（Proxy-Authorization），也是绝大多数 HTTP 代理唯一支持的方式。
/// </summary>
public sealed class HttpConnectConnector : IProxyConnector
{
    private readonly string _proxyHost;
    private readonly int _proxyPort;
    private readonly string _userName;
    private readonly string _password;
    private readonly int _timeoutSeconds;

    public HttpConnectConnector(string proxyHost, int proxyPort, string? userName, string? password,
        int timeoutSeconds = 15)
    {
        if (string.IsNullOrWhiteSpace(proxyHost))
        {
            throw new ArgumentException("HTTP 代理地址不能为空", nameof(proxyHost));
        }

        if (proxyPort is < 1 or > 65535)
        {
            throw new ArgumentException($"HTTP 代理端口 {proxyPort} 非法", nameof(proxyPort));
        }

        _proxyHost = EndpointUtil.StripBrackets(proxyHost);
        _proxyPort = proxyPort;
        _userName = userName ?? string.Empty;
        _password = password ?? string.Empty;
        _timeoutSeconds = Math.Clamp(timeoutSeconds, 3, 120);
    }

    public string DisplayName => $"HTTP 代理 {_proxyHost}:{_proxyPort}";

    public async Task<ProxyConnection> ConnectAsync(string targetHost, int targetPort,
        CancellationToken cancellationToken)
    {
        EndpointUtil.EnsureTarget(targetHost, targetPort);

        var client = await ProxySocket
            .ConnectAsync(_proxyHost, _proxyPort, _timeoutSeconds, "HTTP 代理", cancellationToken)
            .ConfigureAwait(false);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
        var ct = cts.Token;
        var handshakeSucceeded = false;

        try
        {
            var stream = client.GetStream();

            var authority = EndpointUtil.ToAuthority(EndpointUtil.StripBrackets(targetHost), targetPort);
            var request = BuildConnectRequest(authority);
            await ProxyIo.WriteAsync(stream, Encoding.ASCII.GetBytes(request), ct).ConfigureAwait(false);

            var head = await ProxyIo.ReadHttpHeadAsync(stream, ct).ConfigureAwait(false);
            var statusLine = head.Split("\r\n", 2)[0];
            var code = ParseStatusCode(statusLine);

            if (code != 200)
            {
                var detail = code switch
                {
                    407 => "代理要求身份认证（407）。请填写正确的代理用户名/密码；若已填写仍失败，"
                           + "可能是代理使用了 NTLM/Negotiate 认证，本项目仅支持 Basic。",
                    403 => "代理拒绝建立隧道（403）。企业代理常按目标端口放行，请确认策略允许访问该 RDP 端口。",
                    502 or 503 or 504 => "代理无法连到目标主机（网关错误）。目标地址/端口可能不可达，或被代理策略拦截。",
                    405 => "代理不支持 CONNECT 方法（405），请确认使用的是 HTTP 正向代理而非反向代理。",
                    _ => $"代理返回异常状态：{statusLine}"
                };

                throw new ProxyException(detail);
            }

            handshakeSucceeded = true;
            return new ProxyConnection(client, stream);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ProxyException(
                $"连接 HTTP 代理 {_proxyHost}:{_proxyPort} 超时（{_timeoutSeconds} 秒）");
        }
        catch (SocketException ex)
        {
            throw new ProxyException(
                $"HTTP 与代理 {_proxyHost}:{_proxyPort} 的 CONNECT 握手被中断（{ex.SocketErrorCode}）：{ex.Message}", ex);
        }
        finally
        {
            // 只有握手成功时才把 Socket 的所有权交给 ProxyConnection，其余路径必须自己收尸
            if (!handshakeSucceeded)
            {
                client.Dispose();
            }
        }
    }

    private string BuildConnectRequest(string authority)
    {
        var sb = new StringBuilder(256);
        sb.Append("CONNECT ").Append(authority).Append(" HTTP/1.1\r\n");
        sb.Append("Host: ").Append(authority).Append("\r\n");
        sb.Append("Proxy-Connection: Keep-Alive\r\n");
        sb.Append("User-Agent: RemoteDesk/1.0\r\n");

        if (!string.IsNullOrEmpty(_userName))
        {
            var raw = $"{_userName}:{_password}";
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
            sb.Append("Proxy-Authorization: Basic ").Append(token).Append("\r\n");
        }

        sb.Append("\r\n");
        return sb.ToString();
    }

    private static int ParseStatusCode(string statusLine)
    {
        // 形如：HTTP/1.1 200 Connection established
        var parts = statusLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && int.TryParse(parts[1], out var code))
        {
            return code;
        }

        throw new ProxyException($"无法解析代理响应：{statusLine}");
    }
}
