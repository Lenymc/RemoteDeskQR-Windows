namespace RemoteDesk.Core.Models;

/// <summary>代理类型。</summary>
public enum ProxyType
{
    /// <summary>不走代理，直连目标 3389。</summary>
    None = 0,

    /// <summary>HTTP 代理（CONNECT 隧道），支持 407 基本认证。</summary>
    HttpConnect = 1,

    /// <summary>SOCKS5（RFC 1928），支持无认证与用户名/密码认证（RFC 1929）。</summary>
    Socks5 = 2,

    /// <summary>SOCKS4 / SOCKS4a，仅支持 IPv4 与 USERID 认证。</summary>
    Socks4 = 3
}
