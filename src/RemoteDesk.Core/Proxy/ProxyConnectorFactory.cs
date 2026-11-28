using RemoteDesk.Core.Models;

namespace RemoteDesk.Core.Proxy;

/// <summary>根据配置创建对应的连接器（工厂）。</summary>
public static class ProxyConnectorFactory
{
    public static IProxyConnector Create(ProxySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return settings.Type switch
        {
            ProxyType.None => new DirectConnector(settings.ConnectTimeoutSeconds),

            ProxyType.HttpConnect => new HttpConnectConnector(
                settings.Host, settings.Port, settings.UserName, settings.Password,
                settings.ConnectTimeoutSeconds),

            ProxyType.Socks5 => new Socks5Connector(
                settings.Host, settings.Port, settings.UserName, settings.Password,
                settings.ConnectTimeoutSeconds),

            ProxyType.Socks4 => new Socks4Connector(
                settings.Host, settings.Port, settings.UserName,
                settings.ConnectTimeoutSeconds),

            _ => throw new NotSupportedException($"不支持的代理类型：{settings.Type}")
        };
    }

    /// <summary>创建前先做参数校验，把明显错误提前暴露给界面。</summary>
    public static string? Validate(ProxySettings settings)
    {
        if (settings.Type == ProxyType.None)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(settings.Host))
        {
            return "请填写代理服务器地址";
        }

        if (settings.Port is < 1 or > 65535)
        {
            return "代理端口必须在 1~65535 之间";
        }

        return null;
    }
}
