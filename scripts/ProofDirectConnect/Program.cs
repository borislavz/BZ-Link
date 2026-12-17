using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using BzLink.Protocol;

// Linked DirectEndpoint lives in BzLink.Master namespace.
using Parse = BzLink.Master.DirectEndpoint;

static partial class Program
{
    static int Main(string[] args)
    {
        var portHint = 19500;
        var paste = args.Length > 0
            ? args[0]
            : GuessTailscalePaste(portHint);

        Console.WriteLine("=== DirectEndpoint parse (same code as Windows Master / Android logic) ===");
        Console.WriteLine($"Input paste: '{paste}'");

        string host;
        int port;
        try
        {
            (host, port) = Parse.Parse(paste, portHint.ToString(), portHint);
            Console.WriteLine($"Parsed host={host} port={port}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"PARSE_FAIL: {ex.Message}");
            return 2;
        }

        Console.WriteLine("=== Old path (unparsed paste as hostname) ===");
        try
        {
            _ = System.Net.Dns.GetHostAddresses(paste.Trim());
            Console.WriteLine($"UNEXPECTED: DNS accepted junk host '{paste.Trim()}'");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"OLD_PATH_FAIL (expected): {ex.Message}");
        }

        Console.WriteLine($"=== TCP connect + Hello/HelloAck to {host}:{port} ===");
        var sw = Stopwatch.StartNew();
        using var tcp = new TcpClient();
        tcp.NoDelay = true;
        tcp.Connect(host, port);
        using var stream = tcp.GetStream();
        stream.ReadTimeout = 15000;
        stream.WriteTimeout = 15000;

        var helloFrame = FramedMessage.ReadAsync(stream).GetAwaiter().GetResult()
            ?? throw new InvalidOperationException("Client closed before Hello.");
        if (helloFrame.Type != MessageType.Hello)
            throw new InvalidOperationException($"Expected Hello, got {helloFrame.Type}");

        var hello = HelloMessage.Decode(helloFrame.Payload);
        Console.WriteLine($"Hello from '{hello.MachineName}' {hello.ScreenWidth}x{hello.ScreenHeight} protocol={hello.ProtocolVersion}");

        var ack = new HelloAckMessage(true, ScreenCodec.Jpeg, "ok");
        FramedMessage.WriteAsync(stream, MessageType.HelloAck, ack.Encode()).GetAwaiter().GetResult();

        // Clean disconnect so Client frees the session slot.
        FramedMessage.WriteAsync(stream, MessageType.Disconnect, Array.Empty<byte>()).GetAwaiter().GetResult();
        sw.Stop();

        Console.WriteLine($"HANDSHAKE_OK host={host} port={port} machine={hello.MachineName} elapsedMs={sw.ElapsedMilliseconds}");
        Console.WriteLine("PROOF_PASS Android-equivalent DirectEndpoint parse + TCP Hello/HelloAck succeeded");
        return 0;
    }

    static string GuessTailscalePaste(int port)
    {
        try
        {
            var psi = new ProcessStartInfo("tailscale", "ip -4")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("tailscale missing");
            var ip = p.StandardOutput.ReadToEnd().Trim().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            p.WaitForExit(5000);
            if (string.IsNullOrWhiteSpace(ip) || !Regex.IsMatch(ip, @"^100\.\d+\.\d+\.\d+$"))
                throw new InvalidOperationException("No Tailscale 100.x IPv4");
            // Reproduce the Client UI string users paste into Android Host.
            return $"{ip}:{port} (Tailscale)";
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Pass paste as argv[0]. ({ex.Message})", ex);
        }
    }
}

// Allow linked DirectEndpoint.cs (internal) to compile in this assembly.
namespace BzLink.Master
{
    // no-op marker — DirectEndpoint.cs is linked with its own namespace
}
