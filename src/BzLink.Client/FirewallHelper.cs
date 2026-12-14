using System.Diagnostics;
using System.Security.Principal;

namespace BzLink.Client;

internal static class FirewallHelper
{
    private static string TcpRuleName(int sessionPort) => $"BZ Link Client TCP {sessionPort}";
    private static string UdpRuleName(int discoveryPort) => $"BZ Link Client UDP {discoveryPort}";
    private const string AppRuleName = "BZ Link Client App";

    /// <summary>
    /// Called on normal Client start. Idempotent: no-op if rules exist.
    /// If missing and not elevated, tries once via UAC; continues even if declined.
    /// </summary>
    public static void EnsureOnStartup(int sessionPort, int discoveryPort)
    {
        if (RulesExist(sessionPort, discoveryPort))
            return;

        if (IsElevated())
        {
            InstallCore(sessionPort, discoveryPort, quietIfOk: false);
            return;
        }

        // Try without elevation first (succeeds on some locked-down policies / if already allowed).
        if (InstallCore(sessionPort, discoveryPort, quietIfOk: true) == 0)
            return;

        Console.WriteLine("Firewall rules missing — requesting Administrator once (UAC) to allow LAN Masters…");
        if (TryElevatedEnsure(sessionPort, discoveryPort))
        {
            if (RulesExist(sessionPort, discoveryPort))
            {
                Console.WriteLine($"Firewall OK: inbound TCP {sessionPort} + UDP {discoveryPort}.");
                return;
            }
        }

        Console.WriteLine("Firewall rules not installed (UAC declined or failed). Client still runs;");
        Console.WriteLine("remote Masters may be blocked. Accept UAC on next start, or run elevated:");
        Console.WriteLine($"  \"{Environment.ProcessPath}\" --install-firewall");
    }

    /// <summary>Explicit CLI / elevated helper. Returns process exit code.</summary>
    public static int Install(int sessionPort, int discoveryPort)
    {
        if (RulesExist(sessionPort, discoveryPort))
        {
            Console.WriteLine($"Firewall rules already present (TCP {sessionPort}, UDP {discoveryPort}).");
            return 0;
        }

        if (!IsElevated())
        {
            Console.WriteLine("Administrator required — launching elevated prompt…");
            return TryElevatedEnsure(sessionPort, discoveryPort) && RulesExist(sessionPort, discoveryPort) ? 0 : 1;
        }

        return InstallCore(sessionPort, discoveryPort, quietIfOk: false);
    }

    /// <summary>Entry for the elevated child process: install then exit.</summary>
    public static int InstallElevatedChild(int sessionPort, int discoveryPort) =>
        InstallCore(sessionPort, discoveryPort, quietIfOk: false);

    public static int Uninstall(int sessionPort, int discoveryPort)
    {
        RunNetsh($"advfirewall firewall delete rule name=\"{TcpRuleName(sessionPort)}\"", out _);
        RunNetsh($"advfirewall firewall delete rule name=\"{UdpRuleName(discoveryPort)}\"", out _);
        RunNetsh($"advfirewall firewall delete rule name=\"{AppRuleName}\"", out _);
        Console.WriteLine("Firewall rules removed (if they existed).");
        return 0;
    }

    public static bool RulesExist(int sessionPort, int discoveryPort)
    {
        var tcp = RunNetsh($"advfirewall firewall show rule name=\"{TcpRuleName(sessionPort)}\"", out _) == 0;
        var udp = RunNetsh($"advfirewall firewall show rule name=\"{UdpRuleName(discoveryPort)}\"", out _) == 0;
        return tcp && udp;
    }

    private static int InstallCore(int sessionPort, int discoveryPort, bool quietIfOk)
    {
        var exe = Environment.ProcessPath ?? "BzLink.Client.exe";
        if (!quietIfOk)
            Console.WriteLine("Adding Windows Firewall inbound rules…");

        var tcp = RunNetsh(
            $"advfirewall firewall add rule name=\"{TcpRuleName(sessionPort)}\" dir=in action=allow protocol=TCP localport={sessionPort} profile=any",
            out var tcpOut);
        var udp = RunNetsh(
            $"advfirewall firewall add rule name=\"{UdpRuleName(discoveryPort)}\" dir=in action=allow protocol=UDP localport={discoveryPort} profile=any",
            out var udpOut);
        RunNetsh(
            $"advfirewall firewall add rule name=\"{AppRuleName}\" dir=in action=allow program=\"{exe}\" enable=yes profile=any",
            out _);

        // Treat "already exists" as success.
        if (tcp != 0 && LooksLikeAlreadyExists(tcpOut)) tcp = 0;
        if (udp != 0 && LooksLikeAlreadyExists(udpOut)) udp = 0;

        if (tcp == 0 && udp == 0)
        {
            if (!quietIfOk)
                Console.WriteLine($"OK: inbound TCP {sessionPort} + UDP {discoveryPort} allowed.");
            return 0;
        }

        if (!quietIfOk)
        {
            Console.WriteLine("Failed to add firewall rules.");
            if (!string.IsNullOrWhiteSpace(tcpOut)) Console.WriteLine(tcpOut.Trim());
            if (!string.IsNullOrWhiteSpace(udpOut)) Console.WriteLine(udpOut.Trim());
        }

        return 1;
    }

    private static bool TryElevatedEnsure(int sessionPort, int discoveryPort)
    {
        try
        {
            var exe = Environment.ProcessPath
                ?? throw new InvalidOperationException("Could not resolve Client executable path.");
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"--ensure-firewall-elevated --port {sessionPort}",
                UseShellExecute = true,
                Verb = "runas",
            });
            if (p is null)
                return false;
            p.WaitForExit(60000);
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // User cancelled UAC.
            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Elevation failed: {ex.Message}");
            return false;
        }
    }

    private static bool IsElevated()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static bool LooksLikeAlreadyExists(string output) =>
        output.Contains("already exists", StringComparison.OrdinalIgnoreCase)
        || output.Contains("уже существует", StringComparison.OrdinalIgnoreCase);

    private static int RunNetsh(string args, out string output)
    {
        output = "";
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
            var stdout = p.StandardOutput.ReadToEnd();
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(15000);
            output = stdout + stderr;
            return p.ExitCode;
        }
        catch (Exception ex)
        {
            output = ex.Message;
            return 1;
        }
    }
}
