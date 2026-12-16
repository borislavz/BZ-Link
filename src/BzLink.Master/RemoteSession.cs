using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Windows.Media.Imaging;
using BzLink.Protocol;
using System.Windows.Media;

namespace BzLink.Master;

internal sealed class RemoteSession : IAsyncDisposable
{
    private enum Mode { None, Tcp, WebSocket }

    private Mode _mode;
    private TcpClient? _tcp;
    private NetworkStream? _stream;
    private ClientWebSocket? _ws;
    private WebSocketChannel? _wsChannel;
    private CancellationTokenSource? _cts;
    private Task? _receiveLoop;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly VideoDecoder _decoder = new();
    private ScreenCodec _preferredCodec = ScreenCodec.Vp8;
    private int _framesInWindow;
    private long _fpsWindowStart;
    private double _currentFps;
    private bool _sessionActive;
    /// <summary>1 while a decoded frame is waiting for / being painted by the UI.</summary>
    private int _framePaintPending;

    public string MachineName { get; private set; } = "";
    public int ScreenWidth { get; private set; }
    public int ScreenHeight { get; private set; }
    public double CurrentFps => _currentFps;
    public ScreenCodec PreferredCodec
    {
        get => _preferredCodec;
        set => _preferredCodec = NormalizeCodec(value);
    }
    public bool IsConnected =>
        _mode == Mode.Tcp ? _tcp?.Connected == true
        : _mode == Mode.WebSocket && _ws?.State == WebSocketState.Open;

    public event Action<BitmapSource>? FrameReceived;
    public event Action<string>? StatusChanged;
    public event Action? Disconnected;
    public event Action<string>? ClipboardReceived;

    public async Task ConnectAsync(string host, int port, CancellationToken ct = default)
    {
        await DisconnectAsync().ConfigureAwait(false);
        _cts = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);

        _tcp = new TcpClient();
        StatusChanged?.Invoke($"Connecting to {host}:{port}…");
        await _tcp.ConnectAsync(host, port, linked.Token).ConfigureAwait(false);
        _tcp.NoDelay = true;
        _stream = _tcp.GetStream();
        _mode = Mode.Tcp;

        await CompleteHandshakeAsync(
            () => FramedMessage.ReadAsync(_stream, linked.Token),
            (type, payload) => FramedMessage.WriteAsync(_stream, type, payload, linked.Token),
            linked.Token).ConfigureAwait(false);

        _receiveLoop = ReceiveLoopTcpAsync(_cts.Token);
    }

    public async Task ConnectWithCodeAsync(string brokerWsUrl, string code, CancellationToken ct = default)
    {
        await DisconnectAsync().ConfigureAwait(false);
        _cts = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);

        code = code.Trim();
        if (code.Length != 4 || !code.All(char.IsDigit))
            throw new InvalidOperationException("Enter a 4-digit pairing code.");

        StatusChanged?.Invoke($"Connecting to broker…");
        _ws = new ClientWebSocket();
        _ws.Options.KeepAliveInterval = ProtocolConstants.WebSocketKeepAliveInterval;
        await _ws.ConnectAsync(new Uri(brokerWsUrl), linked.Token).ConfigureAwait(false);

        var hello = BrokerJson.Serialize(new BrokerHello { Role = "master", Code = code });
        await _ws.SendAsync(Encoding.UTF8.GetBytes(hello), WebSocketMessageType.Text, true, linked.Token)
            .ConfigureAwait(false);

        // Wait for paired (or error) text event.
        while (true)
        {
            var (msgType, data) = await ReceiveWsRawAsync(_ws, linked.Token).ConfigureAwait(false);
            if (msgType == WebSocketMessageType.Close)
                throw new InvalidOperationException("Broker closed before pairing.");
            if (msgType != WebSocketMessageType.Text)
                continue;

            var ev = BrokerJson.Deserialize<BrokerEvent>(Encoding.UTF8.GetString(data))
                ?? throw new InvalidOperationException("Bad broker event.");
            if (ev.Type == "error")
                throw new InvalidOperationException(ev.Message ?? "Pairing failed.");
            if (ev.Type == "paired")
            {
                StatusChanged?.Invoke($"Paired with {ev.MachineName ?? "Client"} via broker.");
                break;
            }
        }

        _wsChannel = new WebSocketChannel(_ws);
        _mode = Mode.WebSocket;

        await CompleteHandshakeAsync(
            () => _wsChannel.ReadAsync(linked.Token),
            (type, payload) => _wsChannel.WriteAsync(type, payload, linked.Token),
            linked.Token).ConfigureAwait(false);

        _receiveLoop = ReceiveLoopWsAsync(_cts.Token);
    }

    private async Task CompleteHandshakeAsync(
        Func<Task<(MessageType Type, byte[] Payload)?>> read,
        Func<MessageType, ReadOnlyMemory<byte>, Task> write,
        CancellationToken ct)
    {
        var helloMsg = await read().ConfigureAwait(false);
        if (helloMsg is null || helloMsg.Value.Type != MessageType.Hello)
            throw new InvalidOperationException("Client did not send Hello.");

        var hello = HelloMessage.Decode(helloMsg.Value.Payload);
        MachineName = hello.MachineName;
        ScreenWidth = hello.ScreenWidth;
        ScreenHeight = hello.ScreenHeight;

        var ack = new HelloAckMessage(true, PreferredCodec, "ok");
        await write(MessageType.HelloAck, ack.Encode()).ConfigureAwait(false);
        _sessionActive = true;
        _framesInWindow = 0;
        _fpsWindowStart = 0;
        _currentFps = 0;
        PublishConnectionStatus();
        _ = ct;
    }

    /// <summary>Machine, resolution, codec, and live FPS — kept across mid-session codec changes.</summary>
    public string BuildConnectionStatus()
    {
        var fpsPart = _currentFps > 0 ? $"{_currentFps:0.#} FPS" : "… FPS";
        return $"Connected to {MachineName} ({ScreenWidth}x{ScreenHeight}), codec {PreferredCodec}, {fpsPart}";
    }

    private void PublishConnectionStatus()
    {
        if (!_sessionActive || string.IsNullOrEmpty(MachineName))
            return;
        StatusChanged?.Invoke(BuildConnectionStatus());
    }

    private async Task ReceiveLoopTcpAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _stream is not null)
            {
                var msg = await FramedMessage.ReadAsync(_stream, ct).ConfigureAwait(false);
                if (msg is null) break;
                if (!HandleIncoming(msg.Value)) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception ex) { StatusChanged?.Invoke($"Session error: {ex.Message}"); }
        finally
        {
            _sessionActive = false;
            StatusChanged?.Invoke("Disconnected");
            Disconnected?.Invoke();
            await CleanupSocketAsync().ConfigureAwait(false);
        }
    }

    private async Task ReceiveLoopWsAsync(CancellationToken ct)
    {
        string? reason = null;
        try
        {
            while (!ct.IsCancellationRequested && _wsChannel is not null)
            {
                var msg = await _wsChannel.ReadAsync(ct).ConfigureAwait(false);
                if (msg is null)
                {
                    reason = $"broker/peer closed ({_wsChannel.DescribeClose()})";
                    break;
                }
                if (!HandleIncoming(msg.Value))
                {
                    reason = "peer sent Disconnect";
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            reason ??= "cancelled";
        }
        catch (WebSocketException ex)
        {
            reason = $"WebSocketException: {ex.Message} ({WebSocketCloseInfo.Describe(_ws)})";
            StatusChanged?.Invoke($"Session error: {reason}");
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            StatusChanged?.Invoke($"Session error: {ex.Message}");
        }
        finally
        {
            _sessionActive = false;
            StatusChanged?.Invoke(string.IsNullOrEmpty(reason)
                ? "Disconnected"
                : $"Disconnected ({reason})");
            Disconnected?.Invoke();
            await CleanupSocketAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Called by the UI after it applies (or drops) a frame so decode can resume.</summary>
    public void NotifyFramePresented() => Interlocked.Exchange(ref _framePaintPending, 0);

    private bool HandleIncoming((MessageType Type, byte[] Payload) msg)
    {
        if (msg.Type == MessageType.Frame)
        {
            // Drop frames while the UI is still painting — prevents decode backlog and
            // TCP/WebSocket receive stall under high-motion desktops (Task Scheduler).
            if (Interlocked.CompareExchange(ref _framePaintPending, 1, 0) != 0)
                return true;

            var frame = FrameMessage.Decode(msg.Payload);
            var bitmap = _decoder.Decode(frame);
            if (bitmap is not null)
            {
                FrameReceived?.Invoke(bitmap);
                NoteFrameForFps();
            }
            else
            {
                Interlocked.Exchange(ref _framePaintPending, 0);
            }
            return true;
        }

        if (msg.Type == MessageType.Clipboard)
        {
            var clip = ClipboardMessage.Decode(msg.Payload);
            ClipboardReceived?.Invoke(clip.Text);
            return true;
        }

        return msg.Type != MessageType.Disconnect;
    }

    private void NoteFrameForFps()
    {
        var now = Stopwatch.GetTimestamp();
        if (_fpsWindowStart == 0)
            _fpsWindowStart = now;
        _framesInWindow++;
        var elapsed = Stopwatch.GetElapsedTime(_fpsWindowStart);
        if (elapsed.TotalSeconds < 1.0)
            return;

        _currentFps = _framesInWindow / elapsed.TotalSeconds;
        _framesInWindow = 0;
        _fpsWindowStart = now;
        PublishConnectionStatus();
    }

    public Task SendMouseMoveAsync(int x, int y) =>
        SendAsync(MessageType.MouseMove, new MouseMoveMessage(x, y).Encode());

    public Task SendMouseButtonAsync(int x, int y, MouseButtonKind button, bool isDown) =>
        SendAsync(MessageType.MouseButton, new MouseButtonMessage(x, y, button, isDown).Encode());

    public Task SendMouseWheelAsync(int x, int y, int delta) =>
        SendAsync(MessageType.MouseWheel, new MouseWheelMessage(x, y, delta).Encode());

    public Task SendKeyAsync(ushort virtualKey, bool isDown) =>
        SendAsync(MessageType.KeyEvent, new KeyEventMessage(virtualKey, isDown).Encode());

    public async Task SendSetCodecAsync(ScreenCodec codec)
    {
        codec = NormalizeCodec(codec);
        _preferredCodec = codec;
        await SendAsync(MessageType.SetCodec, new SetCodecMessage(codec).Encode()).ConfigureAwait(false);
        // Keep the full connection status (machine / resolution / FPS); only refresh codec in-place.
        PublishConnectionStatus();
    }

    public Task SendClipboardAsync(string text) =>
        SendAsync(MessageType.Clipboard, new ClipboardMessage(text ?? "").Encode());

    public Task RequestClipboardAsync() =>
        SendAsync(MessageType.ClipboardRequest, Array.Empty<byte>());

    private static ScreenCodec NormalizeCodec(ScreenCodec value) =>
        value is ScreenCodec.Jpeg or ScreenCodec.Vp8 or ScreenCodec.Vp9 or ScreenCodec.Av1
            ? value
            : ScreenCodec.Vp8;

    private async Task SendAsync(MessageType type, byte[] payload)
    {
        await _sendLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_mode == Mode.Tcp && _stream is not null)
                await FramedMessage.WriteAsync(_stream, type, payload).ConfigureAwait(false);
            else if (_mode == Mode.WebSocket && _wsChannel is not null)
                await _wsChannel.WriteAsync(type, payload).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        try
        {
            if (IsConnected)
                await SendAsync(MessageType.Disconnect, Array.Empty<byte>()).ConfigureAwait(false);
        }
        catch { /* best effort */ }

        _cts?.Cancel();
        if (_receiveLoop is not null)
        {
            try { await _receiveLoop.ConfigureAwait(false); }
            catch { /* ignore */ }
        }

        await CleanupSocketAsync().ConfigureAwait(false);
    }

    private async Task CleanupSocketAsync()
    {
        try { _stream?.Dispose(); } catch { /* ignore */ }
        try { _tcp?.Dispose(); } catch { /* ignore */ }
        try
        {
            if (_ws is not null)
            {
                if (_ws.State == WebSocketState.Open)
                    await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                _ws.Dispose();
            }
        }
        catch { /* ignore */ }

        _stream = null;
        _tcp = null;
        _ws = null;
        _wsChannel = null;
        _mode = Mode.None;
        _cts?.Dispose();
        _cts = null;
        _receiveLoop = null;
    }

    private static async Task<(WebSocketMessageType Type, byte[] Data)> ReceiveWsRawAsync(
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

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _decoder.Dispose();
        _sendLock.Dispose();
    }
}
