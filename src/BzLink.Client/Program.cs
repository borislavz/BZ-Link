using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using BzLink.Client;
using BzLink.Protocol;

if (args.Contains("--install-autostart", StringComparer.OrdinalIgnoreCase))
{
    Autostart.Install();
    return 0;
}

if (args.Contains("--uninstall-autostart", StringComparer.OrdinalIgnoreCase))
{
    Autostart.Uninstall();
    return 0;
}

if (args.Contains("--ensure-firewall-elevated", StringComparer.OrdinalIgnoreCase))
{
    // Elevated child spawned by EnsureOnStartup / --install-firewall; exit after install.
    var elevatedPort = ProtocolConstants.SessionPort;
    for (var i = 0; i < args.Length - 1; i++)
    {
        if (args[i] is "--port" or "-p" && int.TryParse(args[i + 1], out var p))
            elevatedPort = p;
    }

    return FirewallHelper.InstallElevatedChild(elevatedPort, ProtocolConstants.DiscoveryPort);
}

if (args.Contains("--install-firewall", StringComparer.OrdinalIgnoreCase))
{
    // Optional explicit alias — normal start already ensures firewall.
    return FirewallHelper.Install(ProtocolConstants.SessionPort, ProtocolConstants.DiscoveryPort);
}

if (args.Contains("--uninstall-firewall", StringComparer.OrdinalIgnoreCase))
{
    return FirewallHelper.Uninstall(ProtocolConstants.SessionPort, ProtocolConstants.DiscoveryPort);
}

if (args.Contains("--help", StringComparer.OrdinalIgnoreCase) || args.Contains("-h", StringComparer.OrdinalIgnoreCase))
{
    PrintHelp();
    return 0;
}

var port = ProtocolConstants.SessionPort;
for (var i = 0; i < args.Length - 1; i++)
{
    if (args[i] is "--port" or "-p" && int.TryParse(args[i + 1], out var p))
        port = p;
}

Console.WriteLine($"BZ Link Client — {Environment.MachineName}");
Console.WriteLine($"Session TCP {port} | Discovery UDP {ProtocolConstants.DiscoveryPort}");

FirewallHelper.EnsureOnStartup(port, ProtocolConstants.DiscoveryPort);

Console.WriteLine($"Autostart: {(Autostart.IsInstalled() ? "installed" : "not installed")} (use --install-autostart)");
Console.WriteLine("Addresses Masters can Connect to:");
foreach (var line in ListConnectHints(port))
    Console.WriteLine($"  {line}");
Console.WriteLine("Press Ctrl+C to stop.");

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

await using var discovery = new DiscoveryResponder(port);
await using var sessions = new SessionServer(port);

await discovery.StartAsync(cts.Token);
await sessions.StartAsync(cts.Token);

try
{
    await Task.Delay(Timeout.Infinite, cts.Token);
}
catch (OperationCanceledException)
{
}

Console.WriteLine("Client stopped.");
return 0;

static IEnumerable<string> ListConnectHints(int sessionPort)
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
            yield return $"{ua.Address}:{sessionPort}  ({ni.Name})";
        }
    }
}

static void PrintHelp()
{
    Console.WriteLine("""
        BZ Link Client (headless)

          (no args)                 Start discovery + session; auto-ensure firewall
          --port <n> / -p <n>       TCP session port (default 19500)
          --install-autostart       Add HKCU Run key for this executable
          --uninstall-autostart     Remove HKCU Run key
          --install-firewall        Optional: ensure firewall now (UAC if needed)
          --uninstall-firewall      Remove firewall rules (Administrator)
          --help / -h               Show this help

        Firewall inbound TCP 19500 + UDP 19501 is applied automatically on start
        when missing (one UAC prompt if not already Administrator).
        """);
}
