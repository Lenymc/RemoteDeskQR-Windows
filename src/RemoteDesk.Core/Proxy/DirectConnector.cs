namespace RemoteDesk.Core.Proxy;

/// <summary>直连（不走代理）。</summary>
public sealed class DirectConnector : IProxyConnector
{
    private readonly int _timeoutSeconds;

    public DirectConnector(int timeoutSeconds = 15)
    {
        _timeoutSeconds = Math.Clamp(timeoutSeconds, 3, 120);
    }

    public string DisplayName => "直连";

    public async Task<ProxyConnection> ConnectAsync(string targetHost, int targetPort,
        CancellationToken cancellationToken)
    {
        var client = await ProxySocket
            .ConnectAsync(targetHost, targetPort, _timeoutSeconds, "直连", cancellationToken)
            .ConfigureAwait(false);

        return new ProxyConnection(client, client.GetStream());
    }
}
