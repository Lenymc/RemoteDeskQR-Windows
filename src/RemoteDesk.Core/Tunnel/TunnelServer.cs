using System.Buffers;
using System.Net;
using System.Net.Sockets;
using RemoteDesk.Core.Proxy;

namespace RemoteDesk.Core.Tunnel;

public enum TunnelLogLevel
{
    Info,
    Warning,
    Error
}

public sealed class TunnelLogEventArgs : EventArgs
{
    public TunnelLogEventArgs(TunnelLogLevel level, string message)
    {
        Level = level;
        Message = message;
        Timestamp = DateTimeOffset.Now;
    }

    public TunnelLogLevel Level { get; }
    public string Message { get; }
    public DateTimeOffset Timestamp { get; }
}

/// <summary>
/// 本地 TCP 隧道：在 127.0.0.1 上监听一个随机端口，每来一条连接就通过代理拨一条到目标 RDP 端口的连接，
/// 然后全双工转发。对 mstsc 而言它只是在连一个普通的 127.0.0.1:xxxxx。
/// </summary>
public sealed class TunnelServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly IProxyConnector _connector;
    private readonly CancellationTokenSource _cts = new();

    private Task? _acceptLoop;
    private long _bytesToTarget;
    private long _bytesFromTarget;
    private int _activeConnections;
    private int _totalConnections;
    private int _disposed;

    private TunnelServer(TcpListener listener, IProxyConnector connector, string targetHost, int targetPort)
    {
        _listener = listener;
        _connector = connector;
        TargetHost = targetHost;
        TargetPort = targetPort;
        LocalPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        BindAddress = ((IPEndPoint)listener.LocalEndpoint).Address.ToString();
    }

    public event EventHandler<TunnelLogEventArgs>? Log;

    /// <summary>
    /// 某条本地连接已经通过代理打通到目标（参数是连接序号）。
    /// 连通性探测靠它把「建链耗时」和「往返时延」分开量：建链完成之后再发一次握手，
    /// 量到的才是纯 RTT，而不是把代理拨号的时间也算进去。
    /// </summary>
    public event EventHandler<int>? ChannelEstablished;

    private volatile string? _lastDialError;

    /// <summary>最近一次「本地连接 → 代理 → 目标」建立失败的原始原因（成功后清空）。</summary>
    public string? LastDialError => _lastDialError;

    /// <summary>本地监听地址（回环地址，通常是 127.0.0.x）。</summary>
    public string BindAddress { get; }

    /// <summary>本地监听端口，mstsc 就指向它。</summary>
    public int LocalPort { get; }

    public string TargetHost { get; }

    public int TargetPort { get; }

    public string ProxyName => _connector.DisplayName;

    public long BytesToTarget => Interlocked.Read(ref _bytesToTarget);

    public long BytesFromTarget => Interlocked.Read(ref _bytesFromTarget);

    public int ActiveConnections => Volatile.Read(ref _activeConnections);

    public int TotalConnections => Volatile.Read(ref _totalConnections);

    /// <summary>
    /// 在回环地址上启动隧道。端口传 0 表示由系统分配空闲端口。
    /// bindAddress 可以指定 127.0.0.2 ~ 127.0.0.254 中的任意回环地址，
    /// 这样不同连接会落到不同 IP 上，凭据管理器里的 TERMSRV/&lt;地址&gt; 条目互不覆盖。
    /// </summary>
    public static TunnelServer Start(IProxyConnector connector, string targetHost, int targetPort,
        int preferredPort = 0, string? bindAddress = null)
    {
        ArgumentNullException.ThrowIfNull(connector);
        if (string.IsNullOrWhiteSpace(targetHost))
        {
            throw new ArgumentException("目标主机不能为空", nameof(targetHost));
        }

        if (targetPort is < 1 or > 65535)
        {
            throw new ArgumentException($"目标端口 {targetPort} 非法", nameof(targetPort));
        }

        // 只接受回环地址（127.0.0.0/8），防止误配成对外监听
        var bindIp = IPAddress.Loopback;
        if (!string.IsNullOrWhiteSpace(bindAddress) &&
            IPAddress.TryParse(bindAddress.Trim(), out var parsed) &&
            IPAddress.IsLoopback(parsed))
        {
            bindIp = parsed;
        }

        TcpListener? listener = null;
        string? fallbackNote = null;

        if (preferredPort is > 0 and <= 65535)
        {
            try
            {
                listener = new TcpListener(bindIp, preferredPort);
                listener.Start();
            }
            catch (SocketException)
            {
                listener = null; // 首选端口被占用，退回自动分配
            }
        }

        if (listener is null)
        {
            try
            {
                listener = new TcpListener(bindIp, 0);
                listener.Start();
            }
            catch (SocketException ex)
            {
                // 指定回环地址不可用（少见，例如系统只配了 127.0.0.1），退回标准回环
                fallbackNote = $"绑定 {bindIp} 失败（{ex.Message}），已回退到 127.0.0.1";
                bindIp = IPAddress.Loopback;
                listener = new TcpListener(bindIp, 0);
                listener.Start();
            }
        }

        var server = new TunnelServer(listener, connector, targetHost, targetPort);
        server._acceptLoop = Task.Run(server.AcceptLoopAsync);

        if (fallbackNote is not null)
        {
            server.Emit(TunnelLogLevel.Warning, fallbackNote);
        }

        server.Emit(TunnelLogLevel.Info,
            $"隧道已就绪：{server.BindAddress}:{server.LocalPort} → {targetHost}:{targetPort}（经 {connector.DisplayName}）");
        return server;
    }

    private async Task AcceptLoopAsync()
    {
        var ct = _cts.Token;

        while (!ct.IsCancellationRequested)
        {
            TcpClient incoming;
            try
            {
                incoming = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException ex)
            {
                Emit(TunnelLogLevel.Warning, $"接受本地连接失败：{ex.Message}");
                continue;
            }

            _ = HandleClientAsync(incoming, ct);
        }
    }

    private async Task HandleClientAsync(TcpClient incoming, CancellationToken ct)
    {
        Interlocked.Increment(ref _activeConnections);
        var index = Interlocked.Increment(ref _totalConnections);
        var clientEndpoint = SafeDescribe(incoming);

        Emit(TunnelLogLevel.Info, $"#{index} 本地连接接入（{clientEndpoint}），正在通过代理建立通道…");

        ProxyConnection? channel = null;
        try
        {
            incoming.NoDelay = true;
            channel = await _connector.ConnectAsync(TargetHost, TargetPort, ct).ConfigureAwait(false);
            _lastDialError = null;
            Emit(TunnelLogLevel.Info, $"#{index} 通道已建立，开始转发数据");
            ChannelEstablished?.Invoke(this, index);

            var clientStream = incoming.GetStream();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);

            var up = PumpAsync(clientStream, channel.Stream, true, linked.Token);
            var down = PumpAsync(channel.Stream, clientStream, false, linked.Token);

            var finished = await Task.WhenAny(up, down).ConfigureAwait(false);

            // 任一方向结束即视为会话结束（RDP 是长连接，不需要半关闭语义）
            try
            {
                linked.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 忽略
            }

            await Task.WhenAll(up, down).ConfigureAwait(false);

            var reason = finished.IsFaulted ? "异常断开" : "对端正常关闭";
            Emit(TunnelLogLevel.Info,
                $"#{index} 通道关闭（{reason}），累计上行 {FormatSize(Interlocked.Read(ref _bytesToTarget))}"
                + $" / 下行 {FormatSize(Interlocked.Read(ref _bytesFromTarget))}");
        }
        catch (OperationCanceledException)
        {
            // 隧道整体停止，正常退出
        }
        catch (Exception ex)
        {
            _lastDialError = ex.Message;
            Emit(TunnelLogLevel.Error, $"#{index} 建立通道失败：{ex.Message}");
        }
        finally
        {
            if (channel is not null)
            {
                await channel.DisposeAsync().ConfigureAwait(false);
            }

            try
            {
                incoming.Dispose();
            }
            catch (Exception)
            {
                // 忽略
            }

            Interlocked.Decrement(ref _activeConnections);
        }
    }

    private async Task PumpAsync(Stream from, Stream to, bool upstream, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (true)
            {
                var read = await from.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                await to.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                await to.FlushAsync(ct).ConfigureAwait(false);

                if (upstream)
                {
                    Interlocked.Add(ref _bytesToTarget, read);
                }
                else
                {
                    Interlocked.Add(ref _bytesFromTarget, read);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 另一个方向先结束，正常
        }
        catch (IOException)
        {
            // 连接被重置
        }
        catch (ObjectDisposedException)
        {
            // 正在关闭
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string SafeDescribe(TcpClient client)
    {
        try
        {
            return client.Client.RemoteEndPoint?.ToString() ?? "未知";
        }
        catch (Exception)
        {
            return "未知";
        }
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):F2} GB"
    };

    private void Emit(TunnelLogLevel level, string message)
        => Log?.Invoke(this, new TunnelLogEventArgs(level, message));

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Emit(TunnelLogLevel.Info, "正在关闭隧道…");

        try
        {
            await _cts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // 忽略
        }

        try
        {
            _listener.Stop();
        }
        catch (Exception)
        {
            // 忽略
        }

        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 忽略
            }
        }

        _cts.Dispose();
        Emit(TunnelLogLevel.Info, "隧道已关闭");
    }
}
