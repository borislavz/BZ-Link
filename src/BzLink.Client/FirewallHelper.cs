using System.Diagnostics;

namespace BzLink.Client;

internal static class FirewallHelper
{
    /// <summary>
    /// Adds inbound allow rules for TCP session + UDP discovery. Requires elevation.
    /// </summary>
    public static int Install(int sessionPort, int discoveryPort)
    {
        var exe = Environment.ProcessPath ?? "BzLink.Client.exe";
        Console.WriteLine("Adding Windows Firewall inbound rules (requires Administrator)…");

        // Prefer port-based rules so renaming/moving the exe does not break them.
        var tcp = RunNetsh(
            $"advfirewall firewall add rule name=\"BZ Link Client TCP {sessionPort}\" dir=in action=allow protocol=TCP localport={sessionPort} profile=any");
        var udp = RunNetsh(
            $"advfirewall firewall add rule name=\"BZ Link Client UDP {discoveryPort}\" dir=in action=allow protocol=UDP localport={discoveryPort} profile=any");
        var app = RunNetsh(
            $"advfirewall firewall add rule name=\"BZ Link Client App\" dir=in action=allow program=\"{exe}\" enable=yes profile=any");

        if (tcp == 0 && udp == 0)
        {
            Console.WriteLine($"OK: inbound TCP {sessionPort} + UDP {discoveryPort} allowed.");
            if (app != 0)
                Console.WriteLine("(App-based rule skipped or already exists — port rules are enough.)");
            return 0;
        }

        Console.WriteLine("Failed to add firewall rules. Re-run from an elevated (Administrator) command prompt:");
        Console.WriteLine($"  \"{exe}\" --install-firewall");
        return 1;
    }

    public static int Uninstall(int sessionPort, int discoveryPort)
    {
        RunNetsh($"advfirewall firewall delete rule name=\"BZ Link Client TCP {sessionPort}\"");
        RunNetsh($"advfirewall firewall delete rule name=\"BZ Link Client UDP {discoveryPort}\"");
        RunNetsh("advfirewall firewall delete rule name=\"BZ Link Client App\"");
        Console.WriteLine("Firewall rules removed (if they existed).");
        return 0;
    }

    private static int RunNetsh(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            });
            if (p is null)
                return 1;
            p.WaitForExit(15000);
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            if (p.ExitCode != 0)
                Console.WriteLine($"netsh: {output.Trim()}");
            return p.ExitCode;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"netsh failed: {ex.Message}");
            return 1;
        }
    }
}
