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

            var profile = QualityProfile.For(ack.Quality, ack.Codec);
            StatusChanged?.Invoke(
                $"Streaming to {remote} with {profile.Codec} ({profile.DisplayName})…");

            var injector = new InputInjector(ox, oy, width, height);
            var codecSwitch = new CodecSwitch();
            var networkStats = new NetworkStatsInbox();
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

            var inputTask = ReadInputLoopAsync(stream, injector, codecSwitch, networkStats, WriteAsync, sessionCts);
            var streamTask = FrameStreamer.StreamAsync(
                _capture,
                profile,
                codecSwitch,
                networkStats,
                width,
                height,
                (frame, token) => WriteAsync(MessageType.Frame, frame.Encode(), token),
                (adapt, token) => WriteAsync(MessageType.AdaptStatus, adapt.Encode(), token),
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
        NetworkStatsInbox networkStats,
        Func<MessageType, ReadOnlyMemory<byte>, CancellationToken, Task> writeAsync,
        CancellationTokenSource sessionCts)
    {
        var ct = sessionCts.Token;
        IncomingFileTransfer? upload = null;
        var fileBusy = 0;
        try
        {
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
                        codecSwitch.Request(m.Codec, m.Quality);
                        Console.WriteLine($"Master requested codec {m.Codec}, quality {m.Quality}.");
                        break;
                    }
                    case MessageType.NetworkStats:
                    {
                        var stats = NetworkStatsMessage.Decode(msg.Value.Payload);
                        networkStats.Publish(stats.Mbps, stats.DroppedFrames);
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
                    case MessageType.FileOffer:
                    {
                        await HandleUploadOfferAsync(msg.Value.Payload, writeAsync, () => upload, u => upload = u, ct)
                            .ConfigureAwait(false);
                        break;
                    }
                    case MessageType.FileChunk:
                    {
                        await HandleUploadChunkAsync(msg.Value.Payload, writeAsync, () => upload, u => upload = u, ct)
                            .ConfigureAwait(false);
                        break;
                    }
                    case MessageType.FilePickRequest:
                    {
                        if (Interlocked.CompareExchange(ref fileBusy, 1, 0) != 0)
                        {
                            await writeAsync(
                                    MessageType.FileAck,
                                    new FileAckMessage(0, FileAckStatus.Error, "Another file transfer is in progress.").Encode(),
                                    ct)
                                .ConfigureAwait(false);
                            break;
                        }

                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await SendPickedFileAsync(writeAsync, ct).ConfigureAwait(false);
                            }
                            finally
                            {
                                Interlocked.Exchange(ref fileBusy, 0);
                            }
                        }, ct);
                        break;
                    }
                    case MessageType.FileAck:
                    {
                        // Master may cancel a Master→Client upload mid-stream.
                        var ack = FileAckMessage.Decode(msg.Value.Payload);
                        if (ack.Status == FileAckStatus.Cancelled)
                        {
                            upload?.Dispose();
                            upload = null;
                            Console.WriteLine("Master cancelled upload.");
                        }
                        // Client→Master send acks are handled inside SendPickedFileAsync via a side channel.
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
        finally
        {
            upload?.Dispose();
        }
    }

    private static async Task HandleUploadOfferAsync(
        byte[] payload,
        Func<MessageType, ReadOnlyMemory<byte>, CancellationToken, Task> writeAsync,
        Func<IncomingFileTransfer?> getUpload,
        Action<IncomingFileTransfer?> setUpload,
        CancellationToken ct)
    {
        try
        {
            var offer = FileOfferMessage.Decode(payload);
            if (offer.Direction != FileTransferDirection.MasterToClient)
            {
                await writeAsync(
                        MessageType.FileAck,
                        new FileAckMessage(offer.TransferId, FileAckStatus.Error, "Unexpected upload direction.").Encode(),
                        ct)
                    .ConfigureAwait(false);
                return;
            }

            getUpload()?.Dispose();
            setUpload(new IncomingFileTransfer(offer));
            Console.WriteLine($"Upload offer: {offer.FileName} ({offer.FileSize} bytes, {offer.TotalChunks} chunks).");
            await writeAsync(
                    MessageType.FileAck,
                    new FileAckMessage(offer.TransferId, FileAckStatus.Accepted, "ok").Encode(),
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            getUpload()?.Dispose();
            setUpload(null);
            await writeAsync(
                    MessageType.FileAck,
                    new FileAckMessage(0, FileAckStatus.Error, ex.Message).Encode(),
                    ct)
                .ConfigureAwait(false);
        }
    }

    private static async Task HandleUploadChunkAsync(
        byte[] payload,
        Func<MessageType, ReadOnlyMemory<byte>, CancellationToken, Task> writeAsync,
        Func<IncomingFileTransfer?> getUpload,
        Action<IncomingFileTransfer?> setUpload,
        CancellationToken ct)
    {
        var upload = getUpload();
        if (upload is null)
        {
            await writeAsync(
                    MessageType.FileAck,
                    new FileAckMessage(0, FileAckStatus.Error, "No active upload.").Encode(),
                    ct)
                .ConfigureAwait(false);
            return;
        }

        try
        {
            var chunk = FileChunkMessage.Decode(payload);
            upload.WriteChunk(chunk);
            if (upload.NextChunkIndex < upload.TotalChunks)
                return;

            var dest = upload.FinalizeToDesktop();
            upload.Dispose();
            setUpload(null);
            Console.WriteLine($"Upload complete: {dest}");
            await writeAsync(
                    MessageType.FileAck,
                    new FileAckMessage(chunk.TransferId, FileAckStatus.Complete, dest).Encode(),
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var id = upload.TransferId;
            upload.Dispose();
            setUpload(null);
            Console.WriteLine($"Upload failed: {ex.Message}");
            await writeAsync(
                    MessageType.FileAck,
                    new FileAckMessage(id, FileAckStatus.Error, ex.Message).Encode(),
                    ct)
                .ConfigureAwait(false);
        }
    }

    private static async Task SendPickedFileAsync(
        Func<MessageType, ReadOnlyMemory<byte>, CancellationToken, Task> writeAsync,
        CancellationToken ct)
    {
        var path = FileDialogBridge.PickFile();
        if (string.IsNullOrEmpty(path))
        {
            await writeAsync(
                    MessageType.FileAck,
                    new FileAckMessage(0, FileAckStatus.Cancelled, "No file selected.").Encode(),
                    ct)
                .ConfigureAwait(false);
            return;
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                await writeAsync(
                        MessageType.FileAck,
                        new FileAckMessage(0, FileAckStatus.Error, "File not found.").Encode(),
                        ct)
                    .ConfigureAwait(false);
                return;
            }

            var transferId = (uint)Random.Shared.Next(1, int.MaxValue);
            var totalChunks = info.Length == 0
                ? 1u
                : (uint)((info.Length + FileTransferConstants.ChunkBytes - 1) / FileTransferConstants.ChunkBytes);
            var offer = new FileOfferMessage(
                transferId,
                FileTransferDirection.ClientToMaster,
                info.Length,
                totalChunks,
                info.Name);
            await writeAsync(MessageType.FileOffer, offer.Encode(), ct).ConfigureAwait(false);
            Console.WriteLine($"Download send: {info.FullName} ({info.Length} bytes).");

            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[FileTransferConstants.ChunkBytes];
            uint index = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                byte[] data;
                if (info.Length == 0)
                {
                    data = Array.Empty<byte>();
                }
                else
                {
                    var read = await fs.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                    if (read <= 0)
                        break;
                    data = buffer.AsSpan(0, read).ToArray();
                }

                await writeAsync(MessageType.FileChunk, new FileChunkMessage(transferId, index, data).Encode(), ct)
                    .ConfigureAwait(false);
                index++;
                if (info.Length == 0 || index >= totalChunks)
                    break;
            }

            Console.WriteLine($"Download send finished: {info.Name}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Download send failed: {ex.Message}");
            try
            {
                await writeAsync(
                        MessageType.FileAck,
                        new FileAckMessage(0, FileAckStatus.Error, ex.Message).Encode(),
                        ct)
                    .ConfigureAwait(false);
            }
            catch { /* ignore */ }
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
