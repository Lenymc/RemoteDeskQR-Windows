using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RemoteDesk.Core.Proxy;

/// <summary>
/// SOCKS4 / SOCKS4a。仅支持 IPv4 与 USERID 认证（这是协议本身的限制，没有密码字段）。
/// 目标为域名时使用 SOCKS4a 扩展（DSTIP=0.0.0.1 后跟域名），由代理解析。
/// </summary>
public sealed class Socks4Connector : IProxyConnector
{
    private const byte CmdConnect = 0x01;
    private const byte ReplyGranted = 0x5A;

    private readonly string _proxyHost;
    private readonly int _proxyPort;
    private readonly string _userId;
    private readonly bool _remoteDns;
    private readonly int _timeoutSeconds;

    public Socks4Connector(string proxyHost, int proxyPort, string? userId, bool remoteDns = true,
        int timeoutSeconds = 15)
    {
        if (string.IsNullOrWhiteSpace(proxyHost))
        {
            throw new ArgumentException("SOCKS4 代理地址不能为空", nameof(proxyHost));
        }

        if (proxyPort is < 1 or > 65535)
        {
            throw new ArgumentException($"SOCKS4 代理端口 {proxyPort} 非法", nameof(proxyPort));
        }

        _proxyHost = EndpointUtil.StripBrackets(proxyHost);
        _proxyPort = proxyPort;
        _userId = userId ?? string.Empty;
        _remoteDns = remoteDns;
        _timeoutSeconds = Math.Clamp(timeoutSeconds, 3, 120);
    }

    public string DisplayName => $"SOCKS4 {_proxyHost}:{_proxyPort}";

    public async Task<ProxyConnection> ConnectAsync(string targetHost, int targetPort,
        CancellationToken cancellationToken)
    {
        EndpointUtil.EnsureTarget(targetHost, targetPort);

        var client = await ProxySocket
            .ConnectAsync(_proxyHost, _proxyPort, _timeoutSeconds, "SOCKS4 代理", cancellationToken)
            .ConfigureAwait(false);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
        var ct = cts.Token;
        var handshakeSucceeded = false;

        try
        {
            var stream = client.GetStream();

            var host = EndpointUtil.StripBrackets(targetHost);
            var isIpLiteral = IPAddress.TryParse(host, out var ip);

            if (isIpLiteral && ip!.AddressFamily == AddressFamily.InterNetworkV6)
            {
                throw new ProxyException("SOCKS4 完全不支持 IPv6 目标，请改用 SOCKS5 或 HTTP 代理");
            }

            byte[] ipBytes;
            string? remoteHostName = null;

            if (isIpLiteral)
            {
                ipBytes = ip!.GetAddressBytes();
            }
            else if (_remoteDns)
            {
                // SOCKS4a：0.0.0.1 表示「地址以域名形式跟在后面」
                ipBytes = new byte[] { 0, 0, 0, 1 };
                remoteHostName = host;
            }
            else
            {
                IPAddress[] addresses;
                try
                {
                    addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is SocketException or ArgumentException)
                {
                    throw new ProxyException($"本地无法解析 {host}：{ex.Message}", ex);
                }

                var v4 = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (v4 is null)
                {
                    throw new ProxyException($"本地解析 {host} 没有得到 IPv4 地址，SOCKS4 不支持 IPv6");
                }

                ipBytes = v4.GetAddressBytes();
            }

            var userIdBytes = Encoding.UTF8.GetBytes(_userId);
            var hostBytes = remoteHostName is null ? Array.Empty<byte>() : Encoding.ASCII.GetBytes(remoteHostName);

            using var ms = new MemoryStream();
            ms.WriteByte(0x04);
            ms.WriteByte(CmdConnect);
            ms.WriteByte((byte)(targetPort >> 8));
            ms.WriteByte((byte)(targetPort & 0xFF));
            ms.Write(ipBytes, 0, 4);
            ms.Write(userIdBytes, 0, userIdBytes.Length);
            ms.WriteByte(0x00);
            if (hostBytes.Length > 0)
            {
                ms.Write(hostBytes, 0, hostBytes.Length);
                ms.WriteByte(0x00);
            }

            await ProxyIo.WriteAsync(stream, ms.ToArray(), ct).ConfigureAwait(false);

            var resp = new byte[8];
            await ProxyIo.ReadExactlyAsync(stream, resp, ct).ConfigureAwait(false);

            var reply = resp[1];
            if (reply != ReplyGranted)
            {
                throw new ProxyException(reply switch
                {
                    0x5B => "SOCKS4 代理返回「请求被拒绝或失败」（目标不可达，或代理策略不允许）",
                    0x5C => "SOCKS4 代理返回「无法连接 identd」",
                    0x5D => "SOCKS4 代理返回「USERID 与 identd 不匹配」",
                    _ => $"SOCKS4 代理返回未知状态码 0x{reply:X2}"
                });
            }

            handshakeSucceeded = true;
            return new ProxyConnection(client, stream);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ProxyException(
                $"SOCKS4 握手超时（{_timeoutSeconds} 秒），代理 {_proxyHost}:{_proxyPort} 无响应");
        }
        catch (SocketException ex)
        {
            throw new ProxyException(
                $"SOCKS4 与代理 {_proxyHost}:{_proxyPort} 的握手被中断（{ex.SocketErrorCode}）：{ex.Message}", ex);
        }
        catch (IOException ex)
        {
            throw new ProxyException($"SOCKS4 握手过程中连接中断：{ex.Message}", ex);
        }
        finally
        {
            if (!handshakeSucceeded)
            {
                client.Dispose();
            }
        }
    }
}
