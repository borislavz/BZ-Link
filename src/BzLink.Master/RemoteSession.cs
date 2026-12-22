using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Windows.Media.Imaging;
using BzLink.Protocol;

namespace BzLink.Master;

internal sealed class RemoteSession : IAsyncDisposable
{
    private TcpClient? _tcp;
    private NetworkStream? _stream;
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
    public bool IsConnected => _tcp?.Connected == true;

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

        await CompleteHandshakeAsync(linked.Token).ConfigureAwait(false);

        _receiveLoop = ReceiveLoopTcpAsync(_cts.Token);
    }

    private async Task CompleteHandshakeAsync(CancellationToken ct)
    {
        if (_stream is null)
            throw new InvalidOperationException("Not connected.");

        var helloMsg = await FramedMessage.ReadAsync(_stream, ct).ConfigureAwait(false);
        if (helloMsg is null || helloMsg.Value.Type != MessageType.Hello)
            throw new InvalidOperationException("Client did not send Hello.");

        var hello = HelloMessage.Decode(helloMsg.Value.Payload);
        MachineName = hello.MachineName;
        ScreenWidth = hello.ScreenWidth;
        ScreenHeight = hello.ScreenHeight;

        var ack = new HelloAckMessage(true, PreferredCodec, "ok");
        await FramedMessage.WriteAsync(_stream, MessageType.HelloAck, ack.Encode(), ct).ConfigureAwait(false);
        _sessionActive = true;
        _framesInWindow = 0;
        _fpsWindowStart = 0;
        _currentFps = 0;
        PublishConnectionStatus();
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

    /// <summary>Called by the UI after it applies (or drops) a frame so decode can resume.</summary>
    public void NotifyFramePresented() => Interlocked.Exchange(ref _framePaintPending, 0);

    private bool HandleIncoming((MessageType Type, byte[] Payload) msg)
    {
        if (msg.Type == MessageType.Frame)
        {
            // Drop frames while the UI is still painting — prevents decode backlog and
            // TCP receive stall under high-motion desktops (Task Scheduler).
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
            if (_stream is not null)
                await FramedMessage.WriteAsync(_stream, type, payload).ConfigureAwait(false);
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

        _stream = null;
        _tcp = null;
        _cts?.Dispose();
        _cts = null;
        _receiveLoop = null;
        await Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _decoder.Dispose();
        _sendLock.Dispose();
    }
}
