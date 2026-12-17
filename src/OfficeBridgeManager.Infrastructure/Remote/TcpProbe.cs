using System.Net.Sockets;
using OfficeBridgeManager.Core.Abstractions;

namespace OfficeBridgeManager.Infrastructure.Remote;

/// <summary>Real TCP reachability probe.</summary>
public sealed class TcpProbe : ITcpProbe
{
    public async Task<bool> CanConnectAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
