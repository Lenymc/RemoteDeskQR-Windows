using System.Text;

namespace RemoteDesk.Core.Proxy;

/// <summary>代理握手过程中用到的字节级读写辅助。逐字节读是为了不吞掉隧道里的后续数据。</summary>
internal static class ProxyIo
{
    public static async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer[offset..], ct).ConfigureAwait(false);
            if (n == 0)
            {
                throw new ProxyException("代理在对端返回完整数据前关闭了连接");
            }

            offset += n;
        }
    }

    public static async Task<byte> ReadByteAsync(Stream stream, CancellationToken ct)
    {
        var buf = new byte[1];
        await ReadExactlyAsync(stream, buf, ct).ConfigureAwait(false);
        return buf[0];
    }

    public static async Task WriteAsync(Stream stream, byte[] data, CancellationToken ct)
    {
        await stream.WriteAsync(data, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>读取到 HTTP 响应头的 \r\n\r\n 为止，不做任何缓冲，保证不会多读隧道数据。</summary>
    public static async Task<string> ReadHttpHeadAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new List<byte>(512);
        var one = new byte[1];

        while (true)
        {
            await ReadExactlyAsync(stream, one, ct).ConfigureAwait(false);
            buffer.Add(one[0]);

            if (buffer.Count >= 4 &&
                buffer[^4] == (byte)'\r' && buffer[^3] == (byte)'\n' &&
                buffer[^2] == (byte)'\r' && buffer[^1] == (byte)'\n')
            {
                return Encoding.Latin1.GetString(buffer.ToArray());
            }

            if (buffer.Count > 64 * 1024)
            {
                throw new ProxyException("代理响应头超过 64 KB，已中止（不像是合法的 HTTP 代理）");
            }
        }
    }
}
