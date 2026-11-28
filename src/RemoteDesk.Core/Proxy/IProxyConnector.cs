using System.Net;
using System.Net.Sockets;

namespace RemoteDesk.Core.Proxy;

/// <summary>代理连接失败（含认证失败、代理拒绝 CONNECT、目标不可达等）。</summary>
public sealed class ProxyException : Exception
{
    public ProxyException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>
/// 一条已经打通到目标的「隧道连接」。持有底层 Socket，释放时一并关闭。
/// </summary>
public sealed class ProxyConnection : IAsyncDisposable
{
    private readonly TcpClient _client;
    private readonly Stream _stream;
    private int _disposed;

    public ProxyConnection(TcpClient client, Stream stream)
    {
        _client = client;
        _stream = stream;
    }

    /// <summary>已建立的字节流（可读可写，全双工）。</summary>
    public Stream Stream => _stream;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 忽略关闭阶段的异常
        }

        try
        {
            _client.Dispose();
        }
        catch (Exception)
        {
            // 忽略
        }
    }
}

/// <summary>
/// 代理连接器：负责把「目标 host:port」通过某种通道连上，并交回一条裸字节流。
/// 隧道层不关心底下是直连、HTTP CONNECT 还是 SOCKS，因此 RDP 在其上完全透明。
/// </summary>
public interface IProxyConnector
{
    /// <summary>用于日志展示的描述，例如 "SOCKS5 192.0.2.1:1080"。</summary>
    string DisplayName { get; }

    Task<ProxyConnection> ConnectAsync(string targetHost, int targetPort, CancellationToken cancellationToken);
}

internal static class EndpointUtil
{
    /// <summary>把 host:port 格式化为 HTTP CONNECT 需要的 authority（IPv6 要加方括号）。</summary>
    public static string ToAuthority(string host, int port)
    {
        var bare = host.Trim();
        if (bare.StartsWith('[') && bare.EndsWith(']'))
        {
            bare = bare[1..^1];
        }

        return IPAddress.TryParse(bare, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{bare}]:{port}"
            : $"{bare}:{port}";
    }

    /// <summary>去掉域名/IP 字面量两端的方括号。</summary>
    public static string StripBrackets(string host)
    {
        var h = host.Trim();
        return h.Length > 1 && h[0] == '[' && h[^1] == ']' ? h[1..^1] : h;
    }

    public static void EnsureTarget(string host, int port)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new ArgumentException("目标主机不能为空", nameof(host));
        }

        if (port is < 1 or > 65535)
        {
            throw new ArgumentException($"目标端口 {port} 非法", nameof(port));
        }
    }
}
