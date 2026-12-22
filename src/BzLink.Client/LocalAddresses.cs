using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace BzLink.Client;

/// <summary>
/// Lists local IPv4 addresses for the Client UI so a Master can connect via LAN or Tailscale
/// without discovery (UDP broadcast does not cross Tailscale /32 links).
/// </summary>
internal static class LocalAddresses
{
    public static IReadOnlyList<string> FormatForDisplay(int sessionPort)
    {
        var entries = new List<(string Ip, bool Tailscale)>();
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

                var ip = ua.Address.ToString();
                entries.Add((ip, IsTailscaleCgnat(ua.Address)));
            }
        }

        return entries
            .DistinctBy(e => e.Ip, StringComparer.Ordinal)
            .OrderByDescending(e => e.Tailscale)
            .ThenBy(e => e.Ip, StringComparer.Ordinal)
            // Show IP alone so Masters can paste Host without ":port (REMOTE)" junk.
            // Port is stated once in the Client window header / docs (default 19500).
            .Select(e => e.Tailscale
                ? $"{e.Ip}  (REMOTE) — use port {sessionPort}"
                : $"{e.Ip}  (Same LAN) — port {sessionPort}")
            .ToList();
    }

    /// <summary>Tailscale uses CGNAT 100.64.0.0/10 for node IPs.</summary>
    private static bool IsTailscaleCgnat(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return b.Length == 4 && b[0] == 100 && (b[1] & 0xC0) == 0x40;
    }
}
