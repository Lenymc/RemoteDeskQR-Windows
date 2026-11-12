using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RemoteDesk.Core.Proxy;

/// <summary>
/// SOCKS5（RFC 1928）。支持无认证与用户名/密码认证（RFC 1929），
/// 并可按配置决定域名由本地解析还是交给代理解析（RemoteDns）。
/// 不实现 UDP ASSOCIATE —— RDP 的 UDP 传输层在隧道里跑不通，mstsc 会自动回退 TCP，只是少量延迟优化失效。
/// </summary>
public sealed class Socks5Connector : IProxyConnector
{
    private const byte CmdConnect = 0x01;
    private const byte AuthNone = 0x00;
    private const byte AuthUserPass = 0x02;
    private const byte AuthNoAcceptable = 0xFF;

    private readonly string _proxyHost;
    private readonly int _proxyPort;
    private readonly string _userName;
    private readonly string _password;
    private readonly bool _remoteDns;
    private readonly int _timeoutSeconds;

    public Socks5Connector(string proxyHost, int proxyPort, string? userName, string? password,
        bool remoteDns = true, int timeoutSeconds = 15)
    {
        if (string.IsNullOrWhiteSpace(proxyHost))
        {
            throw new ArgumentException("SOCKS5 代理地址不能为空", nameof(proxyHost));
        }

        if (proxyPort is < 1 or > 65535)
        {
            throw new ArgumentException($"SOCKS5 代理端口 {proxyPort} 非法", nameof(proxyPort));
        }

        _proxyHost = EndpointUtil.StripBrackets(proxyHost);
        _proxyPort = proxyPort;
        _userName = userName ?? string.Empty;
        _password = password ?? string.Empty;
        _remoteDns = remoteDns;
        _timeoutSeconds = Math.Clamp(timeoutSeconds, 3, 120);
    }

    public string DisplayName => $"SOCKS5 {_proxyHost}:{_proxyPort}";

    public async Task<ProxyConnection> ConnectAsync(string targetHost, int targetPort,
        CancellationToken cancellationToken)
    {
        EndpointUtil.EnsureTarget(targetHost, targetPort);

        // TCP 这一段单独走 ProxySocket：超时、重试、错误码翻译都在那里处理
        var client = await ProxySocket
            .ConnectAsync(_proxyHost, _proxyPort, _timeoutSeconds, "SOCKS5 代理", cancellationToken)
            .ConfigureAwait(false);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
        var ct = cts.Token;
        var handshakeSucceeded = false;

        try
        {
            var stream = client.GetStream();

            await NegotiateAsync(stream, ct).ConfigureAwait(false);
            await SendConnectCommandAsync(stream, EndpointUtil.StripBrackets(targetHost), targetPort, ct)
                .ConfigureAwait(false);

            handshakeSucceeded = true;
            return new ProxyConnection(client, stream);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ProxyException(
                $"SOCKS5 握手超时（{_timeoutSeconds} 秒），代理 {_proxyHost}:{_proxyPort} 无响应");
        }
        catch (SocketException ex)
        {
            throw new ProxyException(
                $"SOCKS5 与代理 {_proxyHost}:{_proxyPort} 的握手被中断（{ex.SocketErrorCode}）：{ex.Message}", ex);
        }
        catch (IOException ex)
        {
            throw new ProxyException($"SOCKS5 握手过程中连接中断：{ex.Message}", ex);
        }
        finally
        {
            if (!handshakeSucceeded)
            {
                client.Dispose();
            }
        }
    }

    /// <summary>方法协商 + 可选的口令认证。</summary>
    private async Task NegotiateAsync(Stream stream, CancellationToken ct)
    {
        var hasCredential = !string.IsNullOrEmpty(_userName);
        byte[] greeting = hasCredential
            ? new byte[] { 0x05, 0x02, AuthNone, AuthUserPass }
            : new byte[] { 0x05, 0x01, AuthNone };

        await ProxyIo.WriteAsync(stream, greeting, ct).ConfigureAwait(false);

        var head = new byte[2];
        await ProxyIo.ReadExactlyAsync(stream, head, ct).ConfigureAwait(false);

        if (head[0] != 0x05)
        {
            throw new ProxyException(
                $"代理返回的 SOCKS 版本号是 0x{head[0]:X2}，不是 SOCKS5；若该端口是 SOCKS4 服务，请把代理类型改成 SOCKS4");
        }

        switch (head[1])
        {
            case AuthNone:
                return;

            case AuthUserPass:
                if (!hasCredential)
                {
                    throw new ProxyException("代理要求用户名/密码认证，但配置里没有填写代理账号");
                }

                await AuthenticateAsync(stream, ct).ConfigureAwait(false);
                return;

            case AuthNoAcceptable:
                throw new ProxyException(
                    "代理不接受任何可用的认证方式（0xFF）。若代理要求 GSSAPI/NTLM，本项目不支持");

            default:
                throw new ProxyException($"代理选择了未预期的认证方式 0x{head[1]:X2}");
        }
    }

    private async Task AuthenticateAsync(Stream stream, CancellationToken ct)
    {
        var user = Encoding.UTF8.GetBytes(_userName);
        var pass = Encoding.UTF8.GetBytes(_password);

        if (user.Length is 0 or > 255 || pass.Length > 255)
        {
            throw new ProxyException("代理用户名或密码长度超出 SOCKS5 允许的 1~255 字节");
        }

        var packet = new byte[3 + user.Length + pass.Length];
        packet[0] = 0x01;
        packet[1] = (byte)user.Length;
        user.CopyTo(packet, 2);
        packet[2 + user.Length] = (byte)pass.Length;
        pass.CopyTo(packet, 3 + user.Length);

        await ProxyIo.WriteAsync(stream, packet, ct).ConfigureAwait(false);

        var resp = new byte[2];
        await ProxyIo.ReadExactlyAsync(stream, resp, ct).ConfigureAwait(false);

        if (resp[0] != 0x01)
        {
            throw new ProxyException($"SOCKS5 认证响应版本异常：0x{resp[0]:X2}");
        }

        if (resp[1] != 0x00)
        {
            throw new ProxyException("SOCKS5 用户名/密码认证被代理拒绝（请核对代理账号）");
        }
    }

    private async Task SendConnectCommandAsync(Stream stream, string host, int port, CancellationToken ct)
    {
        byte[] addressField;

        var isIpLiteral = IPAddress.TryParse(host, out var parsedIp);

        if (!isIpLiteral && !_remoteDns)
        {
            // 本地解析成 IP 再交给代理
            IPAddress[] addresses;
            try
            {
                addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or ArgumentException)
            {
                throw new ProxyException($"本地无法解析 {host}：{ex.Message}。可勾选「由代理解析域名」改用远端 DNS", ex);
            }

            parsedIp = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                       ?? addresses.FirstOrDefault();
            if (parsedIp is null)
            {
                throw new ProxyException($"本地解析 {host} 没有得到任何地址");
            }

            isIpLiteral = true;
        }

        if (isIpLiteral && parsedIp is not null)
        {
            var bytes = parsedIp.GetAddressBytes();
            var atyp = parsedIp.AddressFamily == AddressFamily.InterNetworkV6 ? (byte)0x04 : (byte)0x01;
            addressField = new byte[1 + bytes.Length];
            addressField[0] = atyp;
            bytes.CopyTo(addressField, 1);
        }
        else
        {
            var nameBytes = Encoding.ASCII.GetBytes(host);
            if (nameBytes.Length is 0 or > 255)
            {
                throw new ProxyException($"域名长度 {nameBytes.Length} 超出 SOCKS5 允许范围（1~255）");
            }

            addressField = new byte[2 + nameBytes.Length];
            addressField[0] = 0x03;
            addressField[1] = (byte)nameBytes.Length;
            nameBytes.CopyTo(addressField, 2);
        }

        var packet = new byte[3 + addressField.Length + 2];
        packet[0] = 0x05;
        packet[1] = CmdConnect;
        packet[2] = 0x00;
        addressField.CopyTo(packet, 3);
        packet[3 + addressField.Length] = (byte)(port >> 8);
        packet[4 + addressField.Length] = (byte)(port & 0xFF);

        await ProxyIo.WriteAsync(stream, packet, ct).ConfigureAwait(false);

        var head = new byte[4];
        await ProxyIo.ReadExactlyAsync(stream, head, ct).ConfigureAwait(false);

        if (head[0] != 0x05)
        {
            throw new ProxyException($"SOCKS5 应答版本异常：0x{head[0]:X2}");
        }

        if (head[1] != 0x00)
        {
            throw new ProxyException(DescribeReply(head[1]));
        }

        // 把 BND.ADDR + BND.PORT 读掉，否则残留字节会污染后续隧道数据
        var skip = head[3] switch
        {
            0x01 => 4 + 2,
            0x04 => 16 + 2,
            0x03 => -1,
            _ => throw new ProxyException($"SOCKS5 应答中的地址类型未知：0x{head[3]:X2}")
        };

        if (skip < 0)
        {
            var len = await ProxyIo.ReadByteAsync(stream, ct).ConfigureAwait(false);
            skip = len + 2;
        }

        var drain = new byte[skip];
        await ProxyIo.ReadExactlyAsync(stream, drain, ct).ConfigureAwait(false);
    }

    private static string DescribeReply(byte code) => code switch
    {
        0x01 => "SOCKS5 代理返回「一般性失败」",
        0x02 => "SOCKS5 代理返回「规则不允许」（代理策略拦截了该目标）",
        0x03 => "SOCKS5 代理返回「网络不可达」",
        0x04 => "SOCKS5 代理返回「主机不可达」（目标地址在代理侧解析不到）",
        0x05 => "SOCKS5 代理返回「连接被拒绝」（目标端口未开放，或代理不允许该端口）",
        0x06 => "SOCKS5 代理返回「TTL 过期」",
        0x07 => "SOCKS5 代理不支持 CONNECT 命令",
        0x08 => "SOCKS5 代理不支持该地址类型",
        _ => $"SOCKS5 代理返回未知错误码 0x{code:X2}"
    };
}
