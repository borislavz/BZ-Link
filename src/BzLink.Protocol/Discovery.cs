using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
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

    /// <summary>
    /// UDP broadcast discovery (not multicast). Sends limited broadcast (255.255.255.255),
    /// each NIC's directed subnet broadcast, and loopback. Broadcasts do not cross routers —
    /// Master and Client must share a LAN/subnet, otherwise use Connect by IP (or Tailscale IP).
    /// </summary>
    public static async Task<IReadOnlyList<DiscoveredClient>> DiscoverAsync(
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        var results = new ConcurrentDictionary<string, DiscoveredClient>(StringComparer.OrdinalIgnoreCase);
        var request = Encoding.UTF8.GetBytes(ProtocolConstants.DiscoveryMagic);
        var drains = new List<Task>();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        // Primary socket + per-interface sockets so packets leave every NIC.
        using var primary = CreateBroadcastClient(new IPEndPoint(IPAddress.Any, 0));
        foreach (var ep in GetBroadcastTargets())
            TrySend(primary, request, ep);

        drains.Add(DrainRepliesAsync(primary, results, cts.Token));

        var ifaceClients = new List<UdpClient>();
        foreach (var localIp in GetLocalIPv4Addresses())
        {
            try
            {
                var ifaceUdp = CreateBroadcastClient(new IPEndPoint(localIp, 0));
                ifaceClients.Add(ifaceUdp);

                var directed = GetDirectedBroadcast(localIp);
                if (directed is not null)
                    TrySend(ifaceUdp, request, new IPEndPoint(directed, ProtocolConstants.DiscoveryPort));
                TrySend(ifaceUdp, request, new IPEndPoint(IPAddress.Broadcast, ProtocolConstants.DiscoveryPort));

                drains.Add(DrainRepliesAsync(ifaceUdp, results, cts.Token));
            }
            catch
            {
                // Interface may not support broadcast (e.g. /32 VPN).
            }
        }

        try
        {
            await Task.WhenAll(drains).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            foreach (var c in ifaceClients)
            {
                try { c.Dispose(); } catch { /* ignore */ }
            }
        }

        return results.Values.ToList();
    }

    private static UdpClient CreateBroadcastClient(IPEndPoint local)
    {
        var udp = new UdpClient(local);
        udp.EnableBroadcast = true;
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        return udp;
    }

    private static void TrySend(UdpClient udp, byte[] request, IPEndPoint ep)
    {
        try { udp.Send(request, request.Length, ep); }
        catch { /* ignore */ }
    }

    private static async Task DrainRepliesAsync(
        UdpClient udp,
        ConcurrentDictionary<string, DiscoveredClient> results,
        CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var receive = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                var text = Encoding.UTF8.GetString(receive.Buffer);
                if (!TryParseResponse(text, receive.RemoteEndPoint.Address, out var client) || client is null)
                    continue;

                var key = $"{client.MachineName}@{client.Address}:{client.SessionPort}";
                results[key] = client;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
    }

    public static IEnumerable<IPEndPoint> GetBroadcastTargets()
    {
        yield return new IPEndPoint(IPAddress.Broadcast, ProtocolConstants.DiscoveryPort);
        yield return new IPEndPoint(IPAddress.Loopback, ProtocolConstants.DiscoveryPort);

        foreach (var localIp in GetLocalIPv4Addresses())
        {
            var directed = GetDirectedBroadcast(localIp);
            if (directed is not null)
                yield return new IPEndPoint(directed, ProtocolConstants.DiscoveryPort);
        }
    }

    public static IEnumerable<IPAddress> GetLocalIPv4Addresses()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up)
                continue;
            if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                continue;

            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork)
                    continue;
                if (IPAddress.IsLoopback(ua.Address))
                    continue;
                yield return ua.Address;
            }
        }
    }

    public static IPAddress? GetDirectedBroadcast(IPAddress localIp)
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (!ua.Address.Equals(localIp) || ua.IPv4Mask is null)
                    continue;

                var ip = ua.Address.GetAddressBytes();
                var mask = ua.IPv4Mask.GetAddressBytes();
                if (ip.Length != 4 || mask.Length != 4)
                    return null;

                // /32 (e.g. Tailscale) — no broadcast domain.
                if (mask.All(b => b == 255))
                    return null;

                var bcast = new byte[4];
                for (var i = 0; i < 4; i++)
                    bcast[i] = (byte)(ip[i] | (byte)~mask[i]);
                return new IPAddress(bcast);
            }
        }

        return null;
    }
}
