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

    public event Action<double>? FpsUpdated;
    public event Action<string>? StatusChanged;

    public SessionServer(int port) => _port = port;

    public async Task StartAsync(CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _listener = new TcpListener(IPAddress.Any, _port);
        _listener.Start();
        var (w, h) = _capture.GetVirtualScreenSize();
        Console.WriteLine($"Session listening on TCP {_port} ({Environment.MachineName}, {w}x{h}).");
        StatusChanged?.Invoke($"Listening on port {_port} ({Environment.MachineName}, {w}x{h}).");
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
        StatusChanged?.Invoke($"Master connected: {remote}");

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
                StatusChanged?.Invoke("Master disconnected (no HelloAck).");
                return;
            }

            var ack = HelloAckMessage.Decode(ackFrame.Value.Payload);
            if (!ack.Accepted)
            {
                Console.WriteLine($"Master declined: {ack.Reason}");
                StatusChanged?.Invoke($"Master declined: {ack.Reason}");
                return;
            }

            StatusChanged?.Invoke($"Streaming to {remote} with {ack.Codec}…");

            var injector = new InputInjector(ox, oy, width, height);
            var codecSwitch = new CodecSwitch();
            var sendLock = new SemaphoreSlim(1, 1);
            async Task WriteAsync(MessageType type, ReadOnlyMemory<byte> payload, CancellationToken token)
            {
                await sendLock.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    await FramedMessage.WriteAsync(stream, type, payload, token).ConfigureAwait(false);
                }
                finally
                {
                    sendLock.Release();
                }
            }

            var inputTask = ReadInputLoopAsync(stream, injector, codecSwitch, WriteAsync, sessionCts);
            var streamTask = FrameStreamer.StreamAsync(
                _capture,
                ack.Codec,
                codecSwitch,
                width,
                height,
                maxWidth: 1600,
                fps: 8,
                (frame, token) => WriteAsync(MessageType.Frame, frame.Encode(), token),
                ct,
                fps => FpsUpdated?.Invoke(fps));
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
            StatusChanged?.Invoke($"Master disconnected: {remote}. Listening on port {_port}.");
        }
    }

    private static async Task ReadInputLoopAsync(
        NetworkStream stream,
        InputInjector injector,
        CodecSwitch codecSwitch,
        Func<MessageType, ReadOnlyMemory<byte>, CancellationToken, Task> writeAsync,
        CancellationTokenSource sessionCts)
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
                case MessageType.SetCodec:
                {
                    var m = SetCodecMessage.Decode(msg.Value.Payload);
                    codecSwitch.Request(m.Codec);
                    Console.WriteLine($"Master requested codec {m.Codec}.");
                    break;
                }
                case MessageType.Clipboard:
                {
                    var clip = ClipboardMessage.Decode(msg.Value.Payload);
                    ClipboardBridge.SetText(clip.Text);
                    break;
                }
                case MessageType.ClipboardRequest:
                {
                    var text = ClipboardBridge.GetText();
                    await writeAsync(MessageType.Clipboard, new ClipboardMessage(text).Encode(), ct)
                        .ConfigureAwait(false);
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
