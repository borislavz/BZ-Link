using System.Net;
using System.Net.Sockets;
using System.Text;

namespace BzLink.Protocol;

public sealed record DiscoveredClient(string MachineName, IPAddress Address, int SessionPort, int ProtocolVersion);

public static class Discovery
{
    public static string BuildResponse(string machineName, int sessionPort, int protocolVersion) =>
        $"{ProtocolConstants.DiscoveryResponsePrefix}|{machineName}|{sessionPort}|{protocolVersion}";

    public static bool TryParseResponse(string text, IPAddress address, out DiscoveredClient? client)
    {
        client = null;
        var parts = text.Trim().Split('|');
        if (parts.Length < 4 || parts[0] != ProtocolConstants.DiscoveryResponsePrefix)
            return false;
        if (!int.TryParse(parts[2], out var port) || !int.TryParse(parts[3], out var version))
            return false;
        client = new DiscoveredClient(parts[1], address, port, version);
        return true;
    }

    public static async Task<IReadOnlyList<DiscoveredClient>> DiscoverAsync(
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        var results = new Dictionary<string, DiscoveredClient>(StringComparer.OrdinalIgnoreCase);
        using var udp = new UdpClient();
        udp.EnableBroadcast = true;
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);

        var request = Encoding.UTF8.GetBytes(ProtocolConstants.DiscoveryMagic);
        var endpoints = new List<IPEndPoint>
        {
            new(IPAddress.Broadcast, ProtocolConstants.DiscoveryPort),
            new(IPAddress.Loopback, ProtocolConstants.DiscoveryPort),
        };

        foreach (var ep in endpoints)
        {
            try
            {
                await udp.SendAsync(request, request.Length, ep).ConfigureAwait(false);
            }
            catch
            {
                // Ignore send failures on unused interfaces.
            }
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        try
        {
            while (!cts.IsCancellationRequested)
            {
                var receive = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                var text = Encoding.UTF8.GetString(receive.Buffer);
                if (!TryParseResponse(text, receive.RemoteEndPoint.Address, out var client) || client is null)
                    continue;

                var key = $"{client.MachineName}@{client.Address}:{client.SessionPort}";
                results[key] = client;
            }
        }
        catch (OperationCanceledException)
        {
            // Timed out — return whatever we found.
        }

        return results.Values.ToList();
    }
}
