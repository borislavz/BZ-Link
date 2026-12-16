using System.IO;
using System.Net.WebSockets;
using System.Text;
using BzLink.Protocol;

namespace BzLink.Client;

internal sealed class BrokerPairingSession : IAsyncDisposable
{
    private readonly string _brokerWsUrl;
    private readonly ScreenCapture _capture = new();
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private int _busy;
    private int _disposed;

    public string? Code { get; private set; }
    public event Action<string>? CodeReceived;
    public event Action<string>? StatusChanged;
    public event Action<double>? FpsUpdated;
    /// <summary>Fired when a media session ends; argument is a short disconnect reason for the UI.</summary>
    public event Action<string>? SessionEnded;

    public BrokerPairingSession(string brokerWsUrl) => _brokerWsUrl = brokerWsUrl;

    public async Task RunAsync(CancellationToken hostCt)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(hostCt);
        var ct = _cts.Token;

        StatusChanged?.Invoke($"Connecting to broker…");
        _ws = new ClientWebSocket();
        _ws.Options.KeepAliveInterval = ProtocolConstants.WebSocketKeepAliveInterval;
        await _ws.ConnectAsync(new Uri(_brokerWsUrl), ct).ConfigureAwait(false);

        var hello = BrokerJson.Serialize(new BrokerHello
        {
            Role = "client",
            MachineName = Environment.MachineName,
        });
        await _ws.SendAsync(Encoding.UTF8.GetBytes(hello), WebSocketMessageType.Text, true, ct)
            .ConfigureAwait(false);

        // Signaling until paired.
        while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
        {
            var (msgType, data) = await ReceiveMessageAsync(_ws, ct).ConfigureAwait(false);
            if (msgType == WebSocketMessageType.Close)
            {
                StatusChanged?.Invoke($"Broker closed before pairing ({WebSocketCloseInfo.Describe(_ws)}).");
                return;
            }

            if (msgType == WebSocketMessageType.Text)
            {
                var ev = BrokerJson.Deserialize<BrokerEvent>(Encoding.UTF8.GetString(data))
                    ?? new BrokerEvent { Type = "error", Message = "Bad event" };

                switch (ev.Type)
                {
                    case "code":
                        Code = ev.Code;
                        CodeReceived?.Invoke(ev.Code ?? "");
                        StatusChanged?.Invoke("Share this code with Master. Waiting…");
                        break;
                    case "waiting":
                        StatusChanged?.Invoke(ev.Message ?? "Waiting for Master…");
                        break;
                    case "paired":
                        StatusChanged?.Invoke("Master paired — starting session.");
                        await RunMediaSessionAsync(ct).ConfigureAwait(false);
                        return;
                    case "error":
                        StatusChanged?.Invoke(ev.Message ?? "Broker error");
                        return;
                }
            }
        }

        if (!ct.IsCancellationRequested)
            StatusChanged?.Invoke($"Broker connection lost ({WebSocketCloseInfo.Describe(_ws)}).");
    }

    private async Task RunMediaSessionAsync(CancellationToken hostCt)
    {
        if (_ws is null) return;
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            StatusChanged?.Invoke("Session already active (LAN).");
            return;
        }

        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(hostCt);
        var ct = sessionCts.Token;
        var channel = new WebSocketChannel(_ws);
        var endReason = "Session ended.";

        try
        {
            var (ox, oy, width, height) = _capture.GetVirtualScreenBounds();
            var hello = new HelloMessage(Environment.MachineName, width, height, ProtocolConstants.ProtocolVersion);
            await channel.WriteAsync(MessageType.Hello, hello.Encode(), ct).ConfigureAwait(false);

            var ackMsg = await channel.ReadAsync(ct).ConfigureAwait(false);
            if (ackMsg is null || ackMsg.Value.Type != MessageType.HelloAck)
            {
                endReason = ackMsg is null
                    ? $"No HelloAck from Master ({channel.DescribeClose()})."
                    : "No HelloAck from Master.";
                StatusChanged?.Invoke(endReason);
                return;
            }

            var ack = HelloAckMessage.Decode(ackMsg.Value.Payload);
            if (!ack.Accepted)
            {
                endReason = $"Master declined: {ack.Reason}";
                StatusChanged?.Invoke(endReason);
                return;
            }

            StatusChanged?.Invoke($"Streaming with {ack.Codec}…");
            var injector = new InputInjector(ox, oy, width, height);
            var codecSwitch = new CodecSwitch();
            var sendLock = new SemaphoreSlim(1, 1);
            async Task WriteAsync(MessageType type, ReadOnlyMemory<byte> payload, CancellationToken token)
            {
                await sendLock.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    await channel.WriteAsync(type, payload, token).ConfigureAwait(false);
                }
                finally
                {
                    sendLock.Release();
                }
            }

            var inputTask = ReadInputLoopAsync(channel, injector, codecSwitch, WriteAsync, sessionCts);
            var streamTask = FrameStreamer.StreamAsync(
                _capture,
                ack.Codec,
                codecSwitch,
                width,
                height,
                maxWidth: 1280,
                fps: 6,
                (frame, token) => WriteAsync(MessageType.Frame, frame.Encode(), token),
                ct,
                fps => FpsUpdated?.Invoke(fps));
            await Task.WhenAny(inputTask, streamTask).ConfigureAwait(false);
            sessionCts.Cancel();
            try { await Task.WhenAll(Ignore(inputTask), Ignore(streamTask)).ConfigureAwait(false); }
            catch { /* ignore */ }

            if (!hostCt.IsCancellationRequested)
            {
                endReason =
                    $"Session ended ({channel.DescribeClose(fallback: $"ws={_ws.State}")}).";
                StatusChanged?.Invoke(endReason);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException ex)
        {
            endReason =
                $"Session WebSocket error: {ex.Message} ({WebSocketCloseInfo.Describe(_ws)}).";
            StatusChanged?.Invoke(endReason);
        }
        catch (Exception ex)
        {
            endReason = $"Session error: {ex.Message}";
            StatusChanged?.Invoke(endReason);
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
            SessionEnded?.Invoke(endReason);
        }
    }

    private static async Task ReadInputLoopAsync(
        WebSocketChannel channel,
        InputInjector injector,
        CodecSwitch codecSwitch,
        Func<MessageType, ReadOnlyMemory<byte>, CancellationToken, Task> writeAsync,
        CancellationTokenSource sessionCts)
    {
        var ct = sessionCts.Token;
        while (!ct.IsCancellationRequested)
        {
            var msg = await channel.ReadAsync(ct).ConfigureAwait(false);
            if (msg is null)
            {
                // Peer/broker closed the socket — cancel so StreamAsync also exits.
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
                    sessionCts.Cancel();
                    return;
            }
        }
    }

    private static async Task<(WebSocketMessageType Type, byte[] Data)> ReceiveMessageAsync(
        ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        WebSocketMessageType? type = null;
        while (true)
        {
            var result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            type ??= result.MessageType;
            if (result.MessageType == WebSocketMessageType.Close)
                return (WebSocketMessageType.Close, Array.Empty<byte>());
            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                break;
        }

        return (type ?? WebSocketMessageType.Binary, ms.ToArray());
    }

    private static async Task Ignore(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch { /* ignore */ }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _cts?.Cancel();
        if (_ws is not null)
        {
            try
            {
                if (_ws.State == WebSocketState.Open)
                    await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "stop", CancellationToken.None);
            }
            catch { /* ignore */ }
            _ws.Dispose();
            _ws = null;
        }

        _cts?.Dispose();
        _cts = null;
        _capture.Dispose();
    }
}
