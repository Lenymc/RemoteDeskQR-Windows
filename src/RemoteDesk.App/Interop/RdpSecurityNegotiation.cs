using System.Net.Sockets;

namespace RemoteDesk.App.Interop;

/// <summary>
/// 在把目标地址交给 RDP 控件之前，先自己发一个 X.224 连接请求，
/// 看这台服务器到底支不支持 TLS / CredSSP（NLA）。
///
/// 为什么必须先探：<c>EnableCredSspSupport</c> 打开而服务器不支持 TLS 时，
/// 控件会静默降级到传统安全层，并且**不再发送明文密码**——表现就是远端停在
/// 登录界面等输密码，而界面上的用户名已经填好了。系统 mstsc 走
/// <c>enablecredsspsupport:i:0</c> 能自动登录，正是这个道理。
///
/// 探测复用的是给控件用的同一条本地隧道，因此走 SOCKS 代理的场景同样适用。
/// </summary>
internal static class RdpSecurityNegotiation
{
    /// <summary>RDP_NEG_REQ 请求的协议：SSL | HYBRID | HYBRID_EX。</summary>
    private const uint RequestedProtocols = 0x0B;

    // TPKT(4) + X.224 CR(7) + RDP_NEG_REQ(8) = 19 字节。
    // X.224 的 class 字节必须是 0x00：写成 0x01 会被服务器直接 RST。
    private static readonly byte[] NegotiationRequest =
    {
        0x03, 0x00, 0x00, 0x13,                   // TPKT：版本 3，总长 19
        0x0E, 0xE0, 0x00, 0x00, 0x00, 0x00, 0x00, // X.224 Connection Request
        0x01, 0x00, 0x08, 0x00,                   // RDP_NEG_REQ，长度 8
        0x0B, 0x00, 0x00, 0x00                    // requestedProtocols = SSL|HYBRID|HYBRID_EX
    };

    /// <summary>
    /// true = 服务器支持 TLS/CredSSP；false = 只支持传统 RDP 安全层（必须关 NLA）；
    /// null = 探测失败（网络错误、超时、响应无法识别），调用方应保持原配置。
    /// </summary>
    public static bool? ServerSupportsTls(string host, int port, int timeoutMs = 3000)
        => ServerSupportsTls(host, port, timeoutMs, out _);

    public static bool? ServerSupportsTls(string host, int port, int timeoutMs, out string detail)
    {
        detail = string.Empty;
        try
        {
            using var client = new TcpClient();
            var connect = client.ConnectAsync(host, port);
            if (!connect.Wait(timeoutMs))
            {
                detail = "连接超时";
                return null;
            }

            using var stream = client.GetStream();
            stream.ReadTimeout = timeoutMs;
            stream.WriteTimeout = timeoutMs;
            stream.Write(NegotiationRequest, 0, NegotiationRequest.Length);

            // TCP 是字节流，一次 Read 可能只拿到 TPKT 头，必须按长度补齐。
            var buffer = new byte[64];
            var filled = 0;
            var deadline = Environment.TickCount64 + timeoutMs;
            while (filled < 19 && Environment.TickCount64 < deadline)
            {
                var read = stream.Read(buffer, filled, buffer.Length - filled);
                if (read <= 0)
                {
                    break;
                }

                filled += read;
            }

            if (filled < 11)
            {
                detail = $"只收到 {filled} 字节，无 X.224 响应";
                return null;
            }

            // 响应：TPKT(4) + X.224 CC(7)，协商结构从偏移 11 开始。
            // 老服务器可能只回 11 字节的 CC，不带协商 —— 那就是传统安全层。
            if (filled < 19)
            {
                detail = $"收到 {filled} 字节（仅 X.224 CC，无协商结构）";
                return false;
            }

            var type = buffer[11];
            // value 是小端 32 位：RSP 是选定协议，FAILURE 是失败原因。
            var value = buffer[15]
                        | (buffer[16] << 8)
                        | (buffer[17] << 16)
                        | (buffer[18] << 24);
            detail = $"type=0x{type:X2} value={value}";

            if (type == 0x02) // RDP_NEG_RSP
            {
                return value != 0; // 0 = 传统 RDP 安全层，没有任何 TLS
            }

            if (type == 0x03) // RDP_NEG_FAILURE
            {
                return value switch
                {
                    2 => false, // SSL_NOT_ALLOWED_BY_SERVER
                    1 => true,  // SSL_REQUIRED_BY_SERVER
                    3 => true,  // SSL_CERT_NOT_ON_SERVER
                    5 => true,  // HYBRID_REQUIRED_BY_SERVER
                    6 => true,  // SSL_WITH_USER_AUTH_REQUIRED_BY_SERVER
                    _ => null
                };
            }

            detail = $"无法识别的响应 type=0x{type:X2}";
            return null;
        }
        catch (Exception ex)
        {
            detail = ex.GetType().Name + ": " + ex.Message;
            return null;
        }
    }
}
