using System.IO;
using System.Net;
using System.Net.Sockets;
using BzLink.Protocol;

namespace BzLink.Client;

internal sealed class SessionServer : IAsyncDisposable
{
    private readonly int _port;
    private readonly ScreenCapture _capture = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private int _busy;

    public SessionServer(int port) => _port = port;

    public async Task StartAsync(CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _listener = new TcpListener(IPAddress.Any, _port);
        _listener.Start();
        var (w, h) = _capture.GetVirtualScreenSize();
        Console.WriteLine($"Session listening on TCP {_port} ({Environment.MachineName}, {w}x{h}).");
        _acceptLoop = AcceptLoopAsync(_cts.Token);
        await Task.CompletedTask;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is not null)
        {
            TcpClient? client = null;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Accept error: {ex.Message}");
                continue;
            }

            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
            {
                Console.WriteLine("Rejecting connection — session already active.");
                client.Dispose();
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken hostCt)
    {
        using var _ = tcp;
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(hostCt);
        var ct = sessionCts.Token;
        var remote = tcp.Client.RemoteEndPoint?.ToString() ?? "?";
        Console.WriteLine($"Master connected: {remote}");

        try
        {
            tcp.NoDelay = true;
            var stream = tcp.GetStream();
            var (ox, oy, width, height) = _capture.GetVirtualScreenBounds();
            var hello = new HelloMessage(Environment.MachineName, width, height, ProtocolConstants.ProtocolVersion);
            await FramedMessage.WriteAsync(stream, MessageType.Hello, hello.Encode(), ct).ConfigureAwait(false);

            var ackFrame = await FramedMessage.ReadAsync(stream, ct).ConfigureAwait(false);
            if (ackFrame is null || ackFrame.Value.Type != MessageType.HelloAck)
            {
                Console.WriteLine("No HelloAck from Master — closing.");
                return;
            }

            var ack = HelloAckMessage.Decode(ackFrame.Value.Payload);
            if (!ack.Accepted)
            {
                Console.WriteLine($"Master declined: {ack.Reason}");
                return;
            }

            var injector = new InputInjector(ox, oy, width, height);
            var inputTask = ReadInputLoopAsync(stream, injector, sessionCts);
            var streamTask = StreamFramesAsync(stream, width, height, ct);
            await Task.WhenAny(inputTask, streamTask).ConfigureAwait(false);
            sessionCts.Cancel();
            try { await Task.WhenAll(IgnoreCancel(inputTask), IgnoreCancel(streamTask)).ConfigureAwait(false); }
            catch { /* ignore */ }
        }
        catch (OperationCanceledException)
        {
            // Normal disconnect / shutdown.
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Session error: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
            Console.WriteLine($"Master disconnected: {remote}");
        }
    }

    private async Task StreamFramesAsync(NetworkStream stream, int width, int height, CancellationToken ct)
    {
        // ~8–10 FPS keeps LAN loopback demo responsive without saturating CPU.
        var delay = TimeSpan.FromMilliseconds(120);
        while (!ct.IsCancellationRequested)
        {
            var jpeg = _capture.CaptureJpeg(maxWidth: 1600, quality: 55);
            var frame = new FrameMessage(width, height, jpeg);
            // Re-read actual encoded dimensions from capture scale path: FrameMessage width/height
            // are remote desktop coordinates for input mapping, not JPEG pixel size.
            await FramedMessage.WriteAsync(stream, MessageType.Frame, frame.Encode(), ct).ConfigureAwait(false);
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    private static async Task ReadInputLoopAsync(NetworkStream stream, InputInjector injector, CancellationTokenSource sessionCts)
    {
        var ct = sessionCts.Token;
        while (!ct.IsCancellationRequested)
        {
            var msg = await FramedMessage.ReadAsync(stream, ct).ConfigureAwait(false);
            if (msg is null)
            {
                sessionCts.Cancel();
                break;
            }

            switch (msg.Value.Type)
            {
                case MessageType.MouseMove:
                {
                    var m = MouseMoveMessage.Decode(msg.Value.Payload);
                    injector.Move(m.X, m.Y);
                    break;
                }
                case MessageType.MouseButton:
                {
                    var m = MouseButtonMessage.Decode(msg.Value.Payload);
                    injector.Button(m.X, m.Y, m.Button, m.IsDown);
                    break;
                }
                case MessageType.MouseWheel:
                {
                    var m = MouseWheelMessage.Decode(msg.Value.Payload);
                    injector.Wheel(m.X, m.Y, m.Delta);
                    break;
                }
                case MessageType.KeyEvent:
                {
                    var m = KeyEventMessage.Decode(msg.Value.Payload);
                    injector.Key(m.VirtualKey, m.IsDown);
                    break;
                }
                case MessageType.Disconnect:
                    Console.WriteLine("Master requested disconnect.");
                    sessionCts.Cancel();
                    return;
                default:
                    break;
            }
        }
    }

    private static async Task IgnoreCancel(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();
        _listener?.Stop();
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); }
            catch { /* ignore */ }
        }

        _cts?.Dispose();
        _capture.Dispose();
    }
}
