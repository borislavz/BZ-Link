using System.Net;
using System.Net.Sockets;
using System.Text;
using BzLink.Protocol;

namespace BzLink.Client;

internal sealed class DiscoveryResponder : IAsyncDisposable
{
    private readonly int _sessionPort;
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public DiscoveryResponder(int sessionPort) => _sessionPort = sessionPort;

    public Task StartAsync(CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _udp = new UdpClient(ProtocolConstants.DiscoveryPort);
        _udp.EnableBroadcast = true;
        Console.WriteLine($"Discovery listening on UDP {ProtocolConstants.DiscoveryPort} as {Environment.MachineName}.");
        _loop = LoopAsync(_cts.Token);
        return Task.CompletedTask;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _udp is not null)
        {
            try
            {
                var result = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
                var text = Encoding.UTF8.GetString(result.Buffer).Trim();
                if (!string.Equals(text, ProtocolConstants.DiscoveryMagic, StringComparison.Ordinal))
                    continue;

                var response = Discovery.BuildResponse(
                    Environment.MachineName,
                    _sessionPort,
                    ProtocolConstants.ProtocolVersion);
                var bytes = Encoding.UTF8.GetBytes(response);
                await _udp.SendAsync(bytes, bytes.Length, result.RemoteEndPoint).ConfigureAwait(false);
                Console.WriteLine($"Discovery reply → {result.RemoteEndPoint}");
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Discovery error: {ex.Message}");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        _udp?.Close();
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); }
            catch { /* ignore */ }
        }

        _cts?.Dispose();
        _udp?.Dispose();
    }
}
