using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading.Tasks;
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
    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private readonly VideoDecoder _decoder = new();
    private StreamQuality _preferredQuality = StreamQuality.Better;
    private ScreenCodec _activeCodec = ScreenCodec.Vp8;
    private int _framesInWindow;
    private long _bytesInWindow;
    private long _fpsWindowStart;
    private double _currentFps;
    private double _currentMbps;
    private int _droppedInWindow;
    private AdaptStatusMessage? _adaptStatus;
    private bool _sessionActive;
    /// <summary>1 while a decoded frame is waiting for / being painted by the UI.</summary>
    private int _framePaintPending;

    private TaskCompletionSource<FileAckMessage>? _fileAckWaiter;
    private TaskCompletionSource<string>? _downloadDoneWaiter;
    private IncomingDownload? _download;
    private uint _activeUploadTransferId;

    public string MachineName { get; private set; } = "";
    public int ScreenWidth { get; private set; }
    public int ScreenHeight { get; private set; }
    public double CurrentFps => _currentFps;
    public double CurrentMbps => _currentMbps;
    public ScreenCodec ActiveCodec => _activeCodec;
    public StreamQuality PreferredQuality
    {
        get => _preferredQuality;
        set
        {
            _preferredQuality = QualityProfile.Normalize(value);
            _activeCodec = QualityProfile.For(_preferredQuality).Codec;
        }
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

        var profile = QualityProfile.For(_preferredQuality);
        _activeCodec = profile.Codec;
        var ack = new HelloAckMessage(true, profile.Codec, "ok", profile.Quality);
        await FramedMessage.WriteAsync(_stream, MessageType.HelloAck, ack.Encode(), ct).ConfigureAwait(false);
        _sessionActive = true;
        _framesInWindow = 0;
        _bytesInWindow = 0;
        _fpsWindowStart = 0;
        _currentFps = 0;
        _currentMbps = 0;
        _droppedInWindow = 0;
        _adaptStatus = null;
        PublishConnectionStatus();
    }

    /// <summary>Machine, resolution, active codec, quality ceiling/adapt, FPS, and network speed.</summary>
    public string BuildConnectionStatus()
    {
        var fpsPart = _currentFps > 0 ? $"{_currentFps:0.#} FPS" : "… FPS";
        var speedPart = _currentMbps > 0 ? $"{_currentMbps:0.#} Mbps" : "… Mbps";
        var qualityPart = _adaptStatus?.FormatBrief()
            ?? $"{_preferredQuality} ceil";
        return $"Connected to {MachineName} ({ScreenWidth}x{ScreenHeight}), codec {_activeCodec}, {qualityPart}, {fpsPart}, {speedPart}";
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
            NoteIncomingBytes(msg.Payload.Length);

            // Drop frames while the UI is still painting — prevents decode backlog and
            // TCP receive stall under high-motion desktops (Task Scheduler).
            if (Interlocked.CompareExchange(ref _framePaintPending, 1, 0) != 0)
            {
                _droppedInWindow++;
                return true;
            }

            var frame = FrameMessage.Decode(msg.Payload);
            _activeCodec = frame.Codec;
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

        if (msg.Type == MessageType.AdaptStatus)
        {
            _adaptStatus = AdaptStatusMessage.Decode(msg.Payload);
            if (_adaptStatus.Value.Codec is ScreenCodec.Jpeg or ScreenCodec.Vp8 or ScreenCodec.Vp9 or ScreenCodec.Av1)
                _activeCodec = _adaptStatus.Value.Codec;
            PublishConnectionStatus();
            return true;
        }

        if (msg.Type == MessageType.Clipboard)
        {
            var clip = ClipboardMessage.Decode(msg.Payload);
            ClipboardReceived?.Invoke(clip.Text);
            return true;
        }

        if (msg.Type == MessageType.FileAck)
        {
            var ack = FileAckMessage.Decode(msg.Payload);
            _fileAckWaiter?.TrySetResult(ack);
            return true;
        }

        if (msg.Type == MessageType.FileOffer)
        {
            try
            {
                var offer = FileOfferMessage.Decode(msg.Payload);
                if (offer.Direction != FileTransferDirection.ClientToMaster)
                {
                    _ = SendAsync(MessageType.FileAck,
                        new FileAckMessage(offer.TransferId, FileAckStatus.Error, "Unexpected download direction.").Encode());
                    return true;
                }

                _download?.Dispose();
                _download = new IncomingDownload(offer);
                StatusChanged?.Invoke($"Downloading {offer.FileName} ({offer.FileSize} bytes)…");
                _ = SendAsync(MessageType.FileAck,
                    new FileAckMessage(offer.TransferId, FileAckStatus.Accepted, "ok").Encode());
            }
            catch (Exception ex)
            {
                _download?.Dispose();
                _download = null;
                StatusChanged?.Invoke($"Download offer failed: {ex.Message}");
            }

            return true;
        }

        if (msg.Type == MessageType.FileChunk)
        {
            var download = _download;
            if (download is null)
                return true;
            try
            {
                var chunk = FileChunkMessage.Decode(msg.Payload);
                download.WriteChunk(chunk);
                if (download.NextChunkIndex < download.TotalChunks)
                {
                    var pct = download.TotalChunks == 0
                        ? 0
                        : (int)(download.NextChunkIndex * 100u / download.TotalChunks);
                    StatusChanged?.Invoke($"Downloading {download.FileName}… {pct}%");
                    return true;
                }

                var dest = download.FinalizeToDownloads();
                download.Dispose();
                _download = null;
                _ = SendAsync(MessageType.FileAck,
                    new FileAckMessage(chunk.TransferId, FileAckStatus.Complete, dest).Encode());
                StatusChanged?.Invoke($"Downloaded to {dest}");
                _downloadDoneWaiter?.TrySetResult(dest);
            }
            catch (Exception ex)
            {
                var id = download.TransferId;
                download.Dispose();
                _download = null;
                _ = SendAsync(MessageType.FileAck,
                    new FileAckMessage(id, FileAckStatus.Error, ex.Message).Encode());
                StatusChanged?.Invoke($"Download failed: {ex.Message}");
                _fileAckWaiter?.TrySetResult(new FileAckMessage(id, FileAckStatus.Error, ex.Message));
            }

            return true;
        }

        return msg.Type != MessageType.Disconnect;
    }

    private void NoteIncomingBytes(int byteCount)
    {
        if (byteCount <= 0)
            return;
        var now = Stopwatch.GetTimestamp();
        if (_fpsWindowStart == 0)
            _fpsWindowStart = now;
        _bytesInWindow += byteCount;
        var elapsed = Stopwatch.GetElapsedTime(_fpsWindowStart);
        if (elapsed.TotalSeconds < 1.0)
            return;

        _currentMbps = _bytesInWindow * 8.0 / elapsed.TotalSeconds / 1_000_000.0;
        _currentFps = _framesInWindow / elapsed.TotalSeconds;
        var dropped = (ushort)Math.Clamp(_droppedInWindow, 0, ushort.MaxValue);
        _framesInWindow = 0;
        _bytesInWindow = 0;
        _droppedInWindow = 0;
        _fpsWindowStart = now;
        // Proof/demo: BZLINK_PROOF_CONSTRAIN=1 makes Master report a thin path so Client adapts.
        var (reportMbps, reportDropped) = ApplyProofConstrain((float)_currentMbps, dropped);
        PublishConnectionStatus();
        _ = SendNetworkStatsAsync(reportMbps, reportDropped);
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
        _currentMbps = _bytesInWindow * 8.0 / elapsed.TotalSeconds / 1_000_000.0;
        var dropped = (ushort)Math.Clamp(_droppedInWindow, 0, ushort.MaxValue);
        _framesInWindow = 0;
        _bytesInWindow = 0;
        _droppedInWindow = 0;
        _fpsWindowStart = now;
        var (reportMbps, reportDropped) = ApplyProofConstrain((float)_currentMbps, dropped);
        PublishConnectionStatus();
        _ = SendNetworkStatsAsync(reportMbps, reportDropped);
    }

    private static (float Mbps, ushort Dropped) ApplyProofConstrain(float mbps, ushort dropped)
    {
        var flag = Environment.GetEnvironmentVariable("BZLINK_PROOF_CONSTRAIN");
        if (string.IsNullOrWhiteSpace(flag))
            return (mbps, dropped);
        if (!flag.Equals("1", StringComparison.OrdinalIgnoreCase) &&
            !flag.Equals("true", StringComparison.OrdinalIgnoreCase))
            return (mbps, dropped);
        // Report a thin, lossy path so adaptive step-down is visible in status.
        return (0.35f, (ushort)Math.Max(dropped, (ushort)18));
    }

    private Task SendNetworkStatsAsync(float mbps, ushort droppedFrames) =>
        SendAsync(MessageType.NetworkStats, new NetworkStatsMessage(mbps, droppedFrames).Encode());

    public Task SendMouseMoveAsync(int x, int y) =>
        SendAsync(MessageType.MouseMove, new MouseMoveMessage(x, y).Encode());

    public Task SendMouseButtonAsync(int x, int y, MouseButtonKind button, bool isDown) =>
        SendAsync(MessageType.MouseButton, new MouseButtonMessage(x, y, button, isDown).Encode());

    public Task SendMouseWheelAsync(int x, int y, int delta) =>
        SendAsync(MessageType.MouseWheel, new MouseWheelMessage(x, y, delta).Encode());

    public Task SendKeyAsync(ushort virtualKey, bool isDown) =>
        SendAsync(MessageType.KeyEvent, new KeyEventMessage(virtualKey, isDown).Encode());

    public async Task SendSetQualityAsync(StreamQuality quality)
    {
        PreferredQuality = quality;
        var profile = QualityProfile.For(_preferredQuality);
        _activeCodec = profile.Codec;
        await SendAsync(MessageType.SetCodec, new SetCodecMessage(profile.Codec, profile.Quality).Encode())
            .ConfigureAwait(false);
        PublishConnectionStatus();
    }

    public Task SendClipboardAsync(string text) =>
        SendAsync(MessageType.Clipboard, new ClipboardMessage(text ?? "").Encode());

    public Task RequestClipboardAsync() =>
        SendAsync(MessageType.ClipboardRequest, Array.Empty<byte>());

    /// <summary>Upload a local file to the Client Desktop (single file).</summary>
    public async Task UploadFileAsync(string localPath, CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var info = new FileInfo(localPath);
            if (!info.Exists)
                throw new FileNotFoundException("File not found.", localPath);

            var transferId = (uint)Random.Shared.Next(1, int.MaxValue);
            _activeUploadTransferId = transferId;
            var totalChunks = info.Length == 0
                ? 1u
                : (uint)((info.Length + FileTransferConstants.ChunkBytes - 1) / FileTransferConstants.ChunkBytes);
            var offer = new FileOfferMessage(
                transferId,
                FileTransferDirection.MasterToClient,
                info.Length,
                totalChunks,
                info.Name);

            try
            {
                var accepted = await SendAndWaitAckAsync(MessageType.FileOffer, offer.Encode(), transferId, ct)
                    .ConfigureAwait(false);
                if (accepted.Status != FileAckStatus.Accepted)
                    throw new InvalidOperationException(accepted.Message is { Length: > 0 } ? accepted.Message : "Upload rejected.");

                StatusChanged?.Invoke($"Uploading {info.Name}…");
                await using var fs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var buffer = new byte[FileTransferConstants.ChunkBytes];
                uint index = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var read = await fs.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                    byte[] data;
                    if (info.Length == 0)
                    {
                        data = Array.Empty<byte>();
                    }
                    else
                    {
                        if (read <= 0)
                            break;
                        data = buffer.AsSpan(0, read).ToArray();
                    }

                    await SendAsync(MessageType.FileChunk, new FileChunkMessage(transferId, index, data).Encode())
                        .ConfigureAwait(false);
                    index++;
                    var pct = totalChunks == 0 ? 0 : (int)(index * 100u / totalChunks);
                    StatusChanged?.Invoke($"Uploading {info.Name}… {pct}%");
                    // Optional slowdown so status text stays readable / capturable during local proof runs.
                    if (string.Equals(Environment.GetEnvironmentVariable("BZLINK_PROOF_SLOW_TRANSFER"), "1",
                            StringComparison.Ordinal))
                        await Task.Delay(40, ct).ConfigureAwait(false);
                    if (info.Length == 0 || index >= totalChunks)
                        break;
                }

                var complete = await WaitAckAsync(transferId, ct).ConfigureAwait(false);
                if (complete.Status != FileAckStatus.Complete)
                    throw new InvalidOperationException(complete.Message is { Length: > 0 } ? complete.Message : "Upload failed.");

                StatusChanged?.Invoke(
                    string.IsNullOrWhiteSpace(complete.Message)
                        ? $"Uploaded {info.Name} to Client Desktop."
                        : $"Uploaded to Client Desktop: {complete.Message}");
            }
            catch (OperationCanceledException)
            {
                try
                {
                    await SendAsync(
                            MessageType.FileAck,
                            new FileAckMessage(transferId, FileAckStatus.Cancelled, "Cancelled by Master.").Encode())
                        .ConfigureAwait(false);
                }
                catch
                {
                    /* best effort */
                }

                throw;
            }
        }
        finally
        {
            _activeUploadTransferId = 0;
            _fileAckWaiter = null;
            _fileLock.Release();
        }
    }

    /// <summary>Ask Client to pick a file; save it under Master Downloads.</summary>
    public async Task RequestDownloadAsync(CancellationToken ct = default)
    {
        await _fileLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            StatusChanged?.Invoke("Waiting for Client to pick a file…");
            var ackWaiter = new TaskCompletionSource<FileAckMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var doneWaiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _fileAckWaiter = ackWaiter;
            _downloadDoneWaiter = doneWaiter;
            await SendAsync(MessageType.FilePickRequest, Array.Empty<byte>()).ConfigureAwait(false);

            using var reg1 = ct.Register(() =>
            {
                AbortIncomingDownload("Cancelled by Master.");
                ackWaiter.TrySetCanceled(ct);
            });
            using var reg2 = ct.Register(() =>
            {
                AbortIncomingDownload("Cancelled by Master.");
                doneWaiter.TrySetCanceled(ct);
            });
            var finished = await Task.WhenAny(ackWaiter.Task, doneWaiter.Task).ConfigureAwait(false);
            if (finished == ackWaiter.Task)
            {
                var ack = await ackWaiter.Task.ConfigureAwait(false);
                if (ack.Status == FileAckStatus.Cancelled)
                    StatusChanged?.Invoke("Download cancelled.");
                else if (ack.Status == FileAckStatus.Error)
                    StatusChanged?.Invoke($"Download failed: {ack.Message}");
                // Accepted/Complete acks from an overlapping upload path are ignored here.
            }
            else
            {
                await doneWaiter.Task.ConfigureAwait(false);
            }
        }
        finally
        {
            _fileAckWaiter = null;
            _downloadDoneWaiter = null;
            _fileLock.Release();
        }
    }

    /// <summary>Stop an in-flight Master→Client upload wait / Client→Master download receive.</summary>
    public void CancelFileTransfer()
    {
        AbortIncomingDownload("Cancelled by Master.");
        var uploadId = _activeUploadTransferId;
        if (uploadId != 0)
        {
            try
            {
                _ = SendAsync(
                    MessageType.FileAck,
                    new FileAckMessage(uploadId, FileAckStatus.Cancelled, "Cancelled by Master.").Encode());
            }
            catch
            {
                /* best effort */
            }
        }

        _fileAckWaiter?.TrySetCanceled();
        _downloadDoneWaiter?.TrySetCanceled();
    }

    private void AbortIncomingDownload(string reason)
    {
        var download = _download;
        if (download is null)
            return;
        var id = download.TransferId;
        download.Dispose();
        _download = null;
        try
        {
            _ = SendAsync(MessageType.FileAck, new FileAckMessage(id, FileAckStatus.Cancelled, reason).Encode());
        }
        catch
        {
            /* best effort */
        }
    }

    private async Task<FileAckMessage> SendAndWaitAckAsync(
        MessageType type,
        byte[] payload,
        uint transferId,
        CancellationToken ct)
    {
        var waiter = new TaskCompletionSource<FileAckMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fileAckWaiter = waiter;
        await SendAsync(type, payload).ConfigureAwait(false);
        using var reg = ct.Register(() => waiter.TrySetCanceled(ct));
        var ack = await waiter.Task.ConfigureAwait(false);
        if (ack.TransferId != 0 && ack.TransferId != transferId && ack.Status != FileAckStatus.Error)
            throw new InvalidOperationException("Unexpected file ack transfer id.");
        return ack;
    }

    private async Task<FileAckMessage> WaitAckAsync(uint transferId, CancellationToken ct)
    {
        var waiter = new TaskCompletionSource<FileAckMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fileAckWaiter = waiter;
        using var reg = ct.Register(() => waiter.TrySetCanceled(ct));
        var ack = await waiter.Task.ConfigureAwait(false);
        if (ack.TransferId != 0 && ack.TransferId != transferId && ack.Status != FileAckStatus.Error)
            throw new InvalidOperationException("Unexpected file ack transfer id.");
        return ack;
    }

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
        _download?.Dispose();
        _download = null;
        _decoder.Dispose();
        _sendLock.Dispose();
        _fileLock.Dispose();
    }

    private sealed class IncomingDownload : IDisposable
    {
        private readonly string _tempPath;
        private FileStream? _stream;
        private long _received;

        public uint TransferId { get; }
        public string FileName { get; }
        public long FileSize { get; }
        public uint TotalChunks { get; }
        public uint NextChunkIndex { get; private set; }

        public IncomingDownload(FileOfferMessage offer)
        {
            TransferId = offer.TransferId;
            FileName = offer.FileName;
            FileSize = offer.FileSize;
            TotalChunks = offer.TotalChunks;
            _tempPath = Path.Combine(Path.GetTempPath(), $"bzlink-download-{offer.TransferId:x8}.partial");
            _stream = new FileStream(_tempPath, FileMode.Create, FileAccess.Write, FileShare.None);
        }

        public void WriteChunk(FileChunkMessage chunk)
        {
            if (chunk.TransferId != TransferId)
                throw new InvalidOperationException("Transfer id mismatch.");
            if (chunk.ChunkIndex != NextChunkIndex)
                throw new InvalidOperationException($"Expected chunk {NextChunkIndex}, got {chunk.ChunkIndex}.");
            if (_stream is null)
                throw new ObjectDisposedException(nameof(IncomingDownload));
            _stream.Write(chunk.Data, 0, chunk.Data.Length);
            _received += chunk.Data.Length;
            NextChunkIndex++;
        }

        public string FinalizeToDownloads()
        {
            if (_stream is null)
                throw new ObjectDisposedException(nameof(IncomingDownload));
            if (NextChunkIndex != TotalChunks)
                throw new InvalidOperationException($"Missing chunks: got {NextChunkIndex} of {TotalChunks}.");
            if (FileSize >= 0 && _received != FileSize)
                throw new InvalidOperationException($"Size mismatch: got {_received}, expected {FileSize}.");

            _stream.Dispose();
            _stream = null;

            var downloads = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads");
            Directory.CreateDirectory(downloads);
            var dest = UniquePath(downloads, FileName);
            File.Move(_tempPath, dest, overwrite: false);
            return dest;
        }

        private static string UniquePath(string dir, string fileName)
        {
            var safe = FileOfferMessage.SanitizeFileName(fileName);
            var dest = Path.Combine(dir, safe);
            if (!File.Exists(dest))
                return dest;
            var stem = Path.GetFileNameWithoutExtension(safe);
            var ext = Path.GetExtension(safe);
            for (var i = 2; i < 10_000; i++)
            {
                dest = Path.Combine(dir, $"{stem} ({i}){ext}");
                if (!File.Exists(dest))
                    return dest;
            }

            return Path.Combine(dir, $"{stem}-{Guid.NewGuid():N}{ext}");
        }

        public void Dispose()
        {
            try { _stream?.Dispose(); } catch { /* ignore */ }
            _stream = null;
            try
            {
                if (File.Exists(_tempPath))
                    File.Delete(_tempPath);
            }
            catch { /* ignore */ }
        }
    }
}
