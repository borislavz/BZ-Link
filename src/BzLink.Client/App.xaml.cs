using System.Windows;
using BzLink.Protocol;

namespace BzLink.Client;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        var args = e.Args;

        if (args.Contains("--install-autostart", StringComparer.OrdinalIgnoreCase))
        {
            Autostart.Install();
            Shutdown(0);
            return;
        }

        if (args.Contains("--uninstall-autostart", StringComparer.OrdinalIgnoreCase))
        {
            Autostart.Uninstall();
            Shutdown(0);
            return;
        }

        if (args.Contains("--ensure-firewall-elevated", StringComparer.OrdinalIgnoreCase))
        {
            var elevatedPort = ProtocolConstants.SessionPort;
            for (var i = 0; i < args.Length - 1; i++)
            {
                if (args[i] is "--port" or "-p" && int.TryParse(args[i + 1], out var p))
                    elevatedPort = p;
            }

            Shutdown(FirewallHelper.InstallElevatedChild(elevatedPort, ProtocolConstants.DiscoveryPort));
            return;
        }

        if (args.Contains("--install-firewall", StringComparer.OrdinalIgnoreCase))
        {
            Shutdown(FirewallHelper.Install(ProtocolConstants.SessionPort, ProtocolConstants.DiscoveryPort));
            return;
        }

        if (args.Contains("--uninstall-firewall", StringComparer.OrdinalIgnoreCase))
        {
            Shutdown(FirewallHelper.Uninstall(ProtocolConstants.SessionPort, ProtocolConstants.DiscoveryPort));
            return;
        }

        if (args.Contains("--help", StringComparer.OrdinalIgnoreCase) || args.Contains("-h", StringComparer.OrdinalIgnoreCase))
        {
            MessageBox.Show(
                """
                BZ Link Client

                Launch with no args for session UI (4-digit pairing + LAN).

                  --broker <ws-url>   Broker WebSocket URL
                  --port <n>          LAN session TCP port (default 19500)
                  --install-autostart / --uninstall-autostart
                  --install-firewall  (optional; auto on start)
                """,
                "BZ Link Client",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        var port = ProtocolConstants.SessionPort;
        var broker = Environment.GetEnvironmentVariable("BZLINK_BROKER")
            ?? BrokerDefaults.DefaultBrokerWsUrl;

        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--port" or "-p" && i + 1 < args.Length && int.TryParse(args[i + 1], out var p))
                port = p;
            if (args[i] is "--broker" && i + 1 < args.Length)
                broker = args[i + 1];
        }

        // StartupUri disabled — create window ourselves with args.
        var window = new MainWindow(broker, port);
        window.Show();
        base.OnStartup(e);
    }
}
