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

    public string MachineName { get; private set; } = "";
    public int ScreenWidth { get; private set; }
    public int ScreenHeight { get; private set; }
    public bool IsConnected => _tcp?.Connected == true;

    public event Action<BitmapImage>? FrameReceived;
    public event Action<string>? StatusChanged;
    public event Action? Disconnected;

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

        var helloMsg = await FramedMessage.ReadAsync(_stream, linked.Token).ConfigureAwait(false);
        if (helloMsg is null || helloMsg.Value.Type != MessageType.Hello)
            throw new InvalidOperationException("Client did not send Hello.");

        var hello = HelloMessage.Decode(helloMsg.Value.Payload);
        MachineName = hello.MachineName;
        ScreenWidth = hello.ScreenWidth;
        ScreenHeight = hello.ScreenHeight;

        var ack = new HelloAckMessage(true, "ok");
        await FramedMessage.WriteAsync(_stream, MessageType.HelloAck, ack.Encode(), linked.Token).ConfigureAwait(false);

        StatusChanged?.Invoke($"Connected to {MachineName} ({ScreenWidth}x{ScreenHeight})");
        _receiveLoop = ReceiveLoopAsync(_cts.Token);
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && _stream is not null)
            {
                var msg = await FramedMessage.ReadAsync(_stream, ct).ConfigureAwait(false);
                if (msg is null)
                    break;

                if (msg.Value.Type == MessageType.Frame)
                {
                    var frame = FrameMessage.Decode(msg.Value.Payload);
                    var bitmap = DecodeJpeg(frame.JpegBytes);
                    FrameReceived?.Invoke(bitmap);
                }
                else if (msg.Value.Type == MessageType.Disconnect)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException)
        {
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"Session error: {ex.Message}");
        }
        finally
        {
            StatusChanged?.Invoke("Disconnected");
            Disconnected?.Invoke();
            await CleanupSocketAsync().ConfigureAwait(false);
        }
    }

    public async Task SendMouseMoveAsync(int x, int y)
    {
        if (_stream is null) return;
        var payload = new MouseMoveMessage(x, y).Encode();
        await FramedMessage.WriteAsync(_stream, MessageType.MouseMove, payload).ConfigureAwait(false);
    }

    public async Task SendMouseButtonAsync(int x, int y, MouseButtonKind button, bool isDown)
    {
        if (_stream is null) return;
        var payload = new MouseButtonMessage(x, y, button, isDown).Encode();
        await FramedMessage.WriteAsync(_stream, MessageType.MouseButton, payload).ConfigureAwait(false);
    }

    public async Task SendMouseWheelAsync(int x, int y, int delta)
    {
        if (_stream is null) return;
        var payload = new MouseWheelMessage(x, y, delta).Encode();
        await FramedMessage.WriteAsync(_stream, MessageType.MouseWheel, payload).ConfigureAwait(false);
    }

    public async Task SendKeyAsync(ushort virtualKey, bool isDown)
    {
        if (_stream is null) return;
        var payload = new KeyEventMessage(virtualKey, isDown).Encode();
        await FramedMessage.WriteAsync(_stream, MessageType.KeyEvent, payload).ConfigureAwait(false);
    }

    public async Task DisconnectAsync()
    {
        try
        {
            if (_stream is not null && _tcp?.Connected == true)
            {
                await FramedMessage.WriteAsync(_stream, MessageType.Disconnect, ReadOnlyMemory<byte>.Empty)
                    .ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort disconnect notice.
        }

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

    private static BitmapImage DecodeJpeg(byte[] jpeg)
    {
        var image = new BitmapImage();
        using var ms = new MemoryStream(jpeg);
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = ms;
        image.EndInit();
        image.Freeze();
        return image;
    }

    public async ValueTask DisposeAsync() => await DisconnectAsync().ConfigureAwait(false);
}
