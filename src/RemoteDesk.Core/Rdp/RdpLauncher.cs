using System.Diagnostics;
using RemoteDesk.Core.Models;
using RemoteDesk.Core.Tunnel;

namespace RemoteDesk.Core.Rdp;

/// <summary>
/// 一次已启动的远程桌面会话：持有 mstsc 进程与本地隧道，负责退出后的清理。
/// </summary>
public sealed class RdpSession : IAsyncDisposable
{
    private readonly Process _process;
    private readonly string _rdpFilePath;
    private int _disposed;

    internal RdpSession(Process process, string rdpFilePath, TunnelServer tunnel, string rdpContent)
    {
        _process = process;
        _rdpFilePath = rdpFilePath;
        Tunnel = tunnel;
        RdpContent = rdpContent;
    }

    public TunnelServer Tunnel { get; }

    public string RdpFilePath => _rdpFilePath;

    /// <summary>生成的 .rdp 内容，便于排障时直接查看。</summary>
    public string RdpContent { get; }

    public int ProcessId => _process.Id;

    public bool HasExited
    {
        get
        {
            try
            {
                return _process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    /// <summary>等待 mstsc 进程退出（即用户关闭了远程桌面窗口）。</summary>
    public async Task WaitForExitAsync(CancellationToken cancellationToken = default)
    {
        if (HasExited)
        {
            return;
        }

        try
        {
            await _process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 调用方主动取消，交给 DisposeAsync 收尾
        }
    }

    /// <summary>主动断开会话：结束 mstsc 并关闭隧道。</summary>
    public async Task CloseAsync()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // 进程可能已经退出，忽略
        }

        await Tunnel.DisposeAsync().ConfigureAwait(false);
        TryDeleteRdpFile();
    }

    private void TryDeleteRdpFile()
    {
        try
        {
            if (File.Exists(_rdpFilePath))
            {
                File.Delete(_rdpFilePath);
            }
        }
        catch (IOException)
        {
            // 文件被占用就留给系统清理
        }
        catch (UnauthorizedAccessException)
        {
            // 同上
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await CloseAsync().ConfigureAwait(false);
        _process.Dispose();
    }
}

/// <summary>启动 mstsc 连接本地隧道。</summary>
public static class RdpLauncher
{
    /// <summary>
    /// 生成 .rdp 文件并拉起 mstsc。隧道必须已经启动。
    /// </summary>
    public static RdpSession Start(ConnectionProfile profile, TunnelServer tunnel)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(tunnel);

        var dir = Path.Combine(Path.GetTempPath(), "RemoteDesk");
        Directory.CreateDirectory(dir);

        // 文件名必须每次唯一：mstsc 对同一个 .rdp 路径会复用已打开的窗口
        var fileName = $"rdp-{DateTime.Now:HHmmssfff}-{Guid.NewGuid().ToString("N")[..8]}.rdp";
        var filePath = Path.Combine(dir, fileName);

        var content = RdpFileBuilder.Build(
            profile.Options,
            tunnel.BindAddress,   // 该连接专属的回环地址，决定凭据管理器里的 TERMSRV/xxx 条目
            tunnel.LocalPort,
            profile.CredentialUserName);

        RdpFileBuilder.WriteFile(filePath, content);

        var psi = new ProcessStartInfo
        {
            FileName = "mstsc.exe",
            Arguments = $"\"{filePath}\"",
            UseShellExecute = false,
            WorkingDirectory = dir
        };

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start 返回 null");
        }
        catch (Exception ex)
        {
            TryDelete(filePath);
            throw new InvalidOperationException($"无法启动 mstsc.exe：{ex.Message}", ex);
        }

        return new RdpSession(process, filePath, tunnel, content);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
            // 忽略
        }
    }
}
