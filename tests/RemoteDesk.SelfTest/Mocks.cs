using System.Net;
using System.Net.Sockets;
using System.Text;

namespace RemoteDesk.SelfTest;

internal static class NetIo
{
    public static async Task ReadExactAsync(Stream s, Memory<byte> buf, CancellationToken ct)
    {
        var off = 0;
        while (off < buf.Length)
        {
            var n = await s.ReadAsync(buf[off..], ct).ConfigureAwait(false);
            if (n == 0)
            {
                throw new IOException("对端提前关闭");
            }

            off += n;
        }
    }

    public static async Task<byte> ReadByteAsync(Stream s, CancellationToken ct)
    {
        var b = new byte[1];
        await ReadExactAsync(s, b, ct).ConfigureAwait(false);
        return b[0];
    }

    public static async Task WriteAsync(Stream s, byte[] data, CancellationToken ct)
    {
        await s.WriteAsync(data, ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<string> ReadHttpHeadAsync(Stream s, CancellationToken ct)
    {
        var sb = new StringBuilder(256);
        var win = new byte[4];
        while (true)
        {
            var b = await ReadByteAsync(s, ct).ConfigureAwait(false);
            sb.Append((char)b);
            win[0] = win[1];
            win[1] = win[2];
            win[2] = win[3];
            win[3] = b;
            if (win[0] == '\r' && win[1] == '\n' && win[2] == '\r' && win[3] == '\n')
            {
                return sb.ToString();
            }

            if (sb.Length > 65536)
            {
                throw new IOException("请求头过大");
            }
        }
    }

    public static async Task RelayAsync(Stream a, Stream b, CancellationToken ct)
    {
        var t1 = CopyAsync(a, b, ct);
        var t2 = CopyAsync(b, a, ct);
        await Task.WhenAny(t1, t2).ConfigureAwait(false);
    }

    private static async Task CopyAsync(Stream from, Stream to, CancellationToken ct)
    {
        var buf = new byte[16384];
        try
        {
            while (true)
            {
                var n = await from.ReadAsync(buf, ct).ConfigureAwait(false);
                if (n <= 0)
                {
                    break;
                }

                await to.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                await to.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // 连接结束
        }
    }

    public static (string Host, int Port) SplitTarget(string authority)
    {
        if (authority.StartsWith('['))
        {
            var close = authority.IndexOf(']');
            var h = authority[1..close];
            var p = int.Parse(authority[(close + 2)..]);
            return (h, p);
        }

        var idx = authority.LastIndexOf(':');
        return (authority[..idx], int.Parse(authority[(idx + 1)..]));
    }
}

/// <summary>目标侧的回显服务器，用来验证数据是否真的穿过了隧道。</summary>
internal sealed class EchoServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private int _accepted;

    public EchoServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public int Accepted => Volatile.Read(ref _accepted);

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                break;
            }

            Interlocked.Increment(ref _accepted);
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            var buf = new byte[8192];
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var n = await stream.ReadAsync(buf, _cts.Token).ConfigureAwait(false);
                    if (n <= 0)
                    {
                        break;
                    }

                    await stream.WriteAsync(buf.AsMemory(0, n), _cts.Token).ConfigureAwait(false);
                    await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // 结束
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        return ValueTask.CompletedTask;
    }
}

/// <summary>最小可用 HTTP CONNECT 代理，用于验证客户端实现。</summary>
internal sealed class HttpProxyMock : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly string? _user;
    private readonly string? _password;

    public HttpProxyMock(string? user = null, string? password = null)
    {
        _user = user;
        _password = password;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public List<string> Requests { get; } = new();

    public string? LastAuthHeader { get; private set; }

    public int AuthFailures { get; private set; }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                break;
            }

            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            var ct = _cts.Token;
            var stream = client.GetStream();
            try
            {
                var head = await NetIo.ReadHttpHeadAsync(stream, ct).ConfigureAwait(false);
                var lines = head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                var first = lines[0].Split(' ');

                lock (Requests)
                {
                    Requests.Add(lines[0]);
                }

                if (first.Length < 2 || !first[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    await NetIo.WriteAsync(stream,
                        Encoding.ASCII.GetBytes("HTTP/1.1 405 Method Not Allowed\r\n\r\n"), ct)
                        .ConfigureAwait(false);
                    return;
                }

                var authLine = lines.FirstOrDefault(l =>
                    l.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase));
                LastAuthHeader = authLine?.Split(':', 2)[1].Trim();

                if (_user is not null)
                {
                    var expected = "Basic " + Convert.ToBase64String(
                        Encoding.UTF8.GetBytes($"{_user}:{_password}"));
                    if (!string.Equals(LastAuthHeader, expected, StringComparison.Ordinal))
                    {
                        AuthFailures++;
                        await NetIo.WriteAsync(stream, Encoding.ASCII.GetBytes(
                                "HTTP/1.1 407 Proxy Authentication Required\r\n"
                                + "Proxy-Authenticate: Basic realm=\"mock\"\r\n\r\n"), ct)
                            .ConfigureAwait(false);
                        return;
                    }
                }

                var (host, port) = NetIo.SplitTarget(first[1]);
                using var upstream = new TcpClient();
                try
                {
                    await upstream.ConnectAsync(host, port, ct).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    await NetIo.WriteAsync(stream,
                        Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\n\r\n"), ct)
                        .ConfigureAwait(false);
                    return;
                }

                await NetIo.WriteAsync(stream,
                    Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\n\r\n"), ct)
                    .ConfigureAwait(false);

                await NetIo.RelayAsync(stream, upstream.GetStream(), ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 结束
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        return ValueTask.CompletedTask;
    }
}

/// <summary>最小可用 SOCKS5 代理（支持无认证与用户名/密码认证）。</summary>
internal sealed class Socks5ProxyMock : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly string? _user;
    private readonly string? _password;

    public Socks5ProxyMock(string? user = null, string? password = null)
    {
        _user = user;
        _password = password;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    /// <summary>最近一次请求用的地址类型：1=IPv4 3=域名 4=IPv6。</summary>
    public int LastAtyp { get; private set; }

    public string? LastHost { get; private set; }

    public int LastPort { get; private set; }

    public int AuthFailures { get; private set; }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                break;
            }

            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            var ct = _cts.Token;
            var stream = client.GetStream();
            try
            {
                var ver = await NetIo.ReadByteAsync(stream, ct).ConfigureAwait(false);
                if (ver != 0x05)
                {
                    return;
                }

                var nm = await NetIo.ReadByteAsync(stream, ct).ConfigureAwait(false);
                var methods = new byte[nm];
                await NetIo.ReadExactAsync(stream, methods, ct).ConfigureAwait(false);

                byte chosen;
                if (_user is not null)
                {
                    chosen = methods.Contains((byte)0x02) ? (byte)0x02 : (byte)0xFF;
                }
                else
                {
                    chosen = methods.Contains((byte)0x00) ? (byte)0x00 : (byte)0xFF;
                }

                await NetIo.WriteAsync(stream, new[] { (byte)0x05, chosen }, ct).ConfigureAwait(false);
                if (chosen == 0xFF)
                {
                    return;
                }

                if (chosen == 0x02)
                {
                    if (await NetIo.ReadByteAsync(stream, ct).ConfigureAwait(false) != 0x01)
                    {
                        return;
                    }

                    var ulen = await NetIo.ReadByteAsync(stream, ct).ConfigureAwait(false);
                    var ubuf = new byte[ulen];
                    await NetIo.ReadExactAsync(stream, ubuf, ct).ConfigureAwait(false);

                    var plen = await NetIo.ReadByteAsync(stream, ct).ConfigureAwait(false);
                    var pbuf = new byte[plen];
                    await NetIo.ReadExactAsync(stream, pbuf, ct).ConfigureAwait(false);

                    var ok = Encoding.UTF8.GetString(ubuf) == _user
                             && Encoding.UTF8.GetString(pbuf) == _password;

                    await NetIo.WriteAsync(stream, new[] { (byte)0x01, ok ? (byte)0x00 : (byte)0x01 }, ct)
                        .ConfigureAwait(false);

                    if (!ok)
                    {
                        AuthFailures++;
                        return;
                    }
                }

                var req = new byte[4];
                await NetIo.ReadExactAsync(stream, req, ct).ConfigureAwait(false);
                if (req[0] != 0x05 || req[1] != 0x01)
                {
                    await NetIo.WriteAsync(stream,
                        new byte[] { 0x05, 0x07, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct).ConfigureAwait(false);
                    return;
                }

                LastAtyp = req[3];
                string host;
                switch (req[3])
                {
                    case 0x01:
                    {
                        var a = new byte[4];
                        await NetIo.ReadExactAsync(stream, a, ct).ConfigureAwait(false);
                        host = new IPAddress(a).ToString();
                        break;
                    }
                    case 0x03:
                    {
                        var len = await NetIo.ReadByteAsync(stream, ct).ConfigureAwait(false);
                        var a = new byte[len];
                        await NetIo.ReadExactAsync(stream, a, ct).ConfigureAwait(false);
                        host = Encoding.ASCII.GetString(a);
                        break;
                    }
                    case 0x04:
                    {
                        var a = new byte[16];
                        await NetIo.ReadExactAsync(stream, a, ct).ConfigureAwait(false);
                        host = new IPAddress(a).ToString();
                        break;
                    }
                    default:
                        return;
                }

                var pb = new byte[2];
                await NetIo.ReadExactAsync(stream, pb, ct).ConfigureAwait(false);
                var port = (pb[0] << 8) | pb[1];

                LastHost = host;
                LastPort = port;

                using var upstream = new TcpClient();
                byte reply = 0x00;
                try
                {
                    await upstream.ConnectAsync(host, port, ct).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    reply = 0x05;
                }

                var resp = new byte[] { 0x05, reply, 0x00, 0x01, 0, 0, 0, 0, 0, 0 };
                await NetIo.WriteAsync(stream, resp, ct).ConfigureAwait(false);

                if (reply != 0x00)
                {
                    return;
                }

                await NetIo.RelayAsync(stream, upstream.GetStream(), ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 结束
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        return ValueTask.CompletedTask;
    }
}

/// <summary>最小可用 SOCKS4 / SOCKS4a 代理。</summary>
internal sealed class Socks4ProxyMock : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();

    public Socks4ProxyMock()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public string? LastHost { get; private set; }

    public string? LastUserId { get; private set; }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                break;
            }

            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            var ct = _cts.Token;
            var stream = client.GetStream();
            try
            {
                var hdr = new byte[8];
                await NetIo.ReadExactAsync(stream, hdr, ct).ConfigureAwait(false);
                if (hdr[0] != 0x04 || hdr[1] != 0x01)
                {
                    return;
                }

                var port = (hdr[2] << 8) | hdr[3];
                var ip = hdr[4..8];

                var userId = new StringBuilder();
                while (true)
                {
                    var b = await NetIo.ReadByteAsync(stream, ct).ConfigureAwait(false);
                    if (b == 0)
                    {
                        break;
                    }

                    userId.Append((char)b);
                }

                LastUserId = userId.ToString();

                string host;
                if (ip[0] == 0 && ip[1] == 0 && ip[2] == 0 && ip[3] != 0)
                {
                    var hostName = new StringBuilder();
                    while (true)
                    {
                        var b = await NetIo.ReadByteAsync(stream, ct).ConfigureAwait(false);
                        if (b == 0)
                        {
                            break;
                        }

                        hostName.Append((char)b);
                    }

                    host = hostName.ToString();
                }
                else
                {
                    host = new IPAddress(ip).ToString();
                }

                LastHost = host;

                using var upstream = new TcpClient();
                byte reply = 0x5A;
                try
                {
                    await upstream.ConnectAsync(host, port, ct).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    reply = 0x5B;
                }

                await NetIo.WriteAsync(stream, new byte[] { 0x00, reply, 0, 0, 0, 0, 0, 0 }, ct)
                    .ConfigureAwait(false);

                if (reply != 0x5A)
                {
                    return;
                }

                await NetIo.RelayAsync(stream, upstream.GetStream(), ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 结束
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        return ValueTask.CompletedTask;
    }
}
