using System.Net;
using System.Text.RegularExpressions;
using BzLink.Protocol;

namespace BzLink.Master;

/// <summary>
/// Parses LAN / Tailscale host input for Connect direct — including paste from Client UI
/// such as <c>100.64.1.2:19500 (Tailscale)</c>, optional URL schemes, and <c>host:port</c>.
/// </summary>
internal static partial class DirectEndpoint
{
    [GeneratedRegex(@"^(?:tcp|ws|wss|http|https)://", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SchemeRegex();

    [GeneratedRegex(@"\s*\([^)]*\)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingLabelRegex();

    [GeneratedRegex(@"^(\d{1,3}(?:\.\d{1,3}){3})$", RegexOptions.CultureInvariant)]
    private static partial Regex IPv4Regex();

    public static (string Host, int Port) Parse(string hostRaw, string? portRaw = null, int defaultPort = ProtocolConstants.SessionPort)
    {
        var s = (hostRaw ?? string.Empty).Trim();
        if (s.Length == 0)
            throw new ArgumentException("Enter a host or Tailscale IP.");

        s = SchemeRegex().Replace(s, string.Empty);
        var slash = s.IndexOf('/');
        if (slash >= 0)
            s = s[..slash];
        s = TrailingLabelRegex().Replace(s, string.Empty).Trim();
        s = s.Replace(',', ' ').Trim();

        string host;
        int? portFromHost = null;

        if (s.StartsWith('['))
        {
            var close = s.IndexOf(']');
            if (close <= 1)
                throw new ArgumentException("Invalid IPv6 host.");
            host = s[1..close];
            var rest = s[(close + 1)..].Trim();
            if (rest.StartsWith(':'))
            {
                if (!int.TryParse(rest[1..].Trim(), out var p))
                    throw new ArgumentException("Invalid port.");
                portFromHost = p;
            }
            else if (rest.Length > 0)
            {
                throw new ArgumentException("Unexpected text after IPv6 host.");
            }
        }
        else
        {
            var colon = s.LastIndexOf(':');
            if (colon > 0)
            {
                var maybeHost = s[..colon].Trim();
                var maybePort = s[(colon + 1)..].Trim();
                if (!maybeHost.Contains(':') &&
                    maybePort.Length > 0 &&
                    maybePort.All(char.IsDigit) &&
                    int.TryParse(maybePort, out var p))
                {
                    host = maybeHost;
                    portFromHost = p;
                }
                else
                {
                    host = s;
                }
            }
            else
            {
                var parts = Regex.Split(s, @"\s+");
                if (parts.Length >= 2 &&
                    IPv4Regex().IsMatch(parts[0]) &&
                    parts[1].All(char.IsDigit) &&
                    int.TryParse(parts[1], out var p))
                {
                    host = parts[0];
                    portFromHost = p;
                }
                else
                {
                    host = s;
                }
            }
        }

        host = host.Trim().TrimEnd('.');
        if (host.Length == 0)
            throw new ArgumentException("Enter a host or Tailscale IP.");

        var portText = (portRaw ?? string.Empty).Trim();
        int port;
        if (portFromHost is int fromHost)
            port = fromHost;
        else if (int.TryParse(portText, out var fromField))
            port = fromField;
        else
            port = defaultPort;

        if (port is < 1 or > 65535)
            throw new ArgumentException("Invalid port.");

        // Reject unresolved junk early (spaces left over, etc.).
        if (host.Contains(' ') || host.Contains('('))
            throw new ArgumentException($"Invalid host: '{host}'.");

        _ = IPAddress.TryParse(host, out _); // optional; DNS hostnames ok

        return (host, port);
    }
}
