using System.Net;

namespace RemoteDesk.Core.Tunnel;

/// <summary>
/// 回环地址池。Windows 上整个 127.0.0.0/8 都是 loopback，因此可以为每个连接分配
/// 一个独立的 127.0.0.x 作为隧道入口。
///
/// 目的：mstsc 的凭据条目名是 <c>TERMSRV/&lt;主机&gt;</c> 且不含端口，如果所有连接都用
/// 127.0.0.1，凭据会互相覆盖、也会覆盖用户已有的 TERMSRV/127.0.0.1。用不同回环地址即可隔离。
/// </summary>
public static class LoopbackAddressPool
{
    /// <summary>标准回环地址，保留给未分配或用户手动指定的情况。</summary>
    public const string Primary = "127.0.0.1";

    /// <summary>可用区间：127.0.0.2 ~ 127.0.0.254。</summary>
    public const int FirstDynamic = 2;
    public const int LastDynamic = 254;

    /// <summary>是否为合法的 127.0.0.x 形式地址。</summary>
    public static bool IsValid(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return false;
        }

        return IPAddress.TryParse(address.Trim(), out var ip)
               && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
               && IPAddress.IsLoopback(ip);
    }

    /// <summary>
    /// 在 inUse 之外取一个空闲回环地址。池子用尽时退回 127.0.0.1。
    /// </summary>
    public static string Allocate(IEnumerable<string?> inUse)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in inUse)
        {
            if (!string.IsNullOrWhiteSpace(item))
            {
                used.Add(item.Trim());
            }
        }

        for (var i = FirstDynamic; i <= LastDynamic; i++)
        {
            var candidate = $"127.0.0.{i}";
            if (!used.Contains(candidate))
            {
                return candidate;
            }
        }

        return Primary;
    }
}
