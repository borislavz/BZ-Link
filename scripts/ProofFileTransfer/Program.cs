using System.Net.Sockets;
using System.Text;
using BzLink.Protocol;

// Live protocol proof: Upload Master→Client Desktop, then Download Client→Master Downloads.
// Expects Client listening on 127.0.0.1:19500. For Download, Client should have
// BZLINK_PROOF_PICK_FILE set to the source file path.

static async Task<(MessageType Type, byte[] Payload)> ReadRequired(NetworkStream stream, CancellationToken ct)
{
    var msg = await FramedMessage.ReadAsync(stream, ct).ConfigureAwait(false);
    if (msg is null)
        throw new InvalidOperationException("Connection closed.");
    return msg.Value;
}

var host = args.ElementAtOrDefault(0) ?? "127.0.0.1";
var port = int.Parse(args.ElementAtOrDefault(1) ?? "19500");
var uploadSrc = args.ElementAtOrDefault(2)
    ?? Path.Combine(Path.GetTempPath(), "bzlink-proof-upload.txt");
var downloadExpectedName = Path.GetFileName(
    args.ElementAtOrDefault(3)
    ?? Environment.GetEnvironmentVariable("BZLINK_PROOF_PICK_FILE")
    ?? "bzlink-proof-download.txt");

Directory.CreateDirectory(Path.GetDirectoryName(uploadSrc)!);
var uploadPayload = $"BZ Link upload proof {DateTime.Now:O}{Environment.NewLine}";
await File.WriteAllTextAsync(uploadSrc, uploadPayload);

var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
Directory.CreateDirectory(downloads);

Console.WriteLine($"Connecting to {host}:{port}…");
using var tcp = new TcpClient();
await tcp.ConnectAsync(host, port);
tcp.NoDelay = true;
var stream = tcp.GetStream();
using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));

var hello = await ReadRequired(stream, cts.Token);
if (hello.Type != MessageType.Hello)
    throw new InvalidOperationException("Expected Hello.");
var helloMsg = HelloMessage.Decode(hello.Payload);
Console.WriteLine($"Hello from {helloMsg.MachineName} {helloMsg.ScreenWidth}x{helloMsg.ScreenHeight}");

await FramedMessage.WriteAsync(
    stream,
    MessageType.HelloAck,
    new HelloAckMessage(true, ScreenCodec.Jpeg, "ok").Encode(),
    cts.Token);

// Drain one Frame if it arrives quickly so Upload acks stay in sync (best-effort).
async Task<FileAckMessage> WaitFileAck()
{
    while (true)
    {
        var msg = await ReadRequired(stream, cts.Token);
        if (msg.Type == MessageType.FileAck)
            return FileAckMessage.Decode(msg.Payload);
        if (msg.Type == MessageType.Frame)
            continue;
        if (msg.Type == MessageType.FileOffer)
            return await HandleDownloadOffer(msg.Payload);
        throw new InvalidOperationException($"Unexpected {msg.Type} while waiting for FileAck.");
    }
}

async Task<FileAckMessage> HandleDownloadOffer(byte[] payload)
{
    // Should not happen during upload; rethrow context.
    throw new InvalidOperationException("Unexpected FileOffer during upload phase.");
}

// --- Upload ---
var uploadId = (uint)Random.Shared.Next(1, int.MaxValue);
var uploadBytes = await File.ReadAllBytesAsync(uploadSrc);
var uploadChunks = uploadBytes.Length == 0
    ? 1u
    : (uint)((uploadBytes.Length + FileTransferConstants.ChunkBytes - 1) / FileTransferConstants.ChunkBytes);
var uploadOffer = new FileOfferMessage(
    uploadId,
    FileTransferDirection.MasterToClient,
    uploadBytes.Length,
    uploadChunks,
    Path.GetFileName(uploadSrc));
await FramedMessage.WriteAsync(stream, MessageType.FileOffer, uploadOffer.Encode(), cts.Token);
var accepted = await WaitFileAck();
if (accepted.Status != FileAckStatus.Accepted)
    throw new InvalidOperationException($"Upload rejected: {accepted.Message}");

if (uploadBytes.Length == 0)
{
    await FramedMessage.WriteAsync(
        stream,
        MessageType.FileChunk,
        new FileChunkMessage(uploadId, 0, Array.Empty<byte>()).Encode(),
        cts.Token);
}
else
{
    uint index = 0;
    for (var offset = 0; offset < uploadBytes.Length; offset += FileTransferConstants.ChunkBytes)
    {
        var len = Math.Min(FileTransferConstants.ChunkBytes, uploadBytes.Length - offset);
        var chunk = uploadBytes.AsSpan(offset, len).ToArray();
        await FramedMessage.WriteAsync(
            stream,
            MessageType.FileChunk,
            new FileChunkMessage(uploadId, index, chunk).Encode(),
            cts.Token);
        index++;
    }
}

var uploadDone = await WaitFileAck();
if (uploadDone.Status != FileAckStatus.Complete)
    throw new InvalidOperationException($"Upload failed: {uploadDone.Message}");
var uploadedPath = string.IsNullOrWhiteSpace(uploadDone.Message)
    ? Path.Combine(desktop, Path.GetFileName(uploadSrc))
    : uploadDone.Message;
if (!File.Exists(uploadedPath))
    throw new InvalidOperationException($"Upload reported complete but missing: {uploadedPath}");
var uploadedText = await File.ReadAllTextAsync(uploadedPath);
if (uploadedText != uploadPayload)
    throw new InvalidOperationException("Upload content mismatch.");
Console.WriteLine($"UPLOAD_OK {uploadedPath}");

// --- Download ---
await FramedMessage.WriteAsync(stream, MessageType.FilePickRequest, Array.Empty<byte>(), cts.Token);

string? savedPath = null;
uint? downloadId = null;
string? downloadName = null;
long downloadSize = -1;
uint downloadChunks = 0;
uint nextChunk = 0;
FileStream? partial = null;
var partialPath = Path.Combine(Path.GetTempPath(), $"bzlink-proof-dl-{Guid.NewGuid():N}.partial");

try
{
    while (savedPath is null)
    {
        var msg = await ReadRequired(stream, cts.Token);
        switch (msg.Type)
        {
            case MessageType.Frame:
                break;
            case MessageType.FileAck:
            {
                var ack = FileAckMessage.Decode(msg.Payload);
                if (ack.Status is FileAckStatus.Cancelled or FileAckStatus.Error)
                    throw new InvalidOperationException($"Download aborted: {ack.Status} {ack.Message}");
                break;
            }
            case MessageType.FileOffer:
            {
                var offer = FileOfferMessage.Decode(msg.Payload);
                if (offer.Direction != FileTransferDirection.ClientToMaster)
                    throw new InvalidOperationException("Unexpected download direction.");
                downloadId = offer.TransferId;
                downloadName = offer.FileName;
                downloadSize = offer.FileSize;
                downloadChunks = offer.TotalChunks;
                partial = new FileStream(partialPath, FileMode.Create, FileAccess.Write, FileShare.None);
                await FramedMessage.WriteAsync(
                    stream,
                    MessageType.FileAck,
                    new FileAckMessage(offer.TransferId, FileAckStatus.Accepted, "ok").Encode(),
                    cts.Token);
                Console.WriteLine($"Download offer: {offer.FileName} ({offer.FileSize} bytes)");
                break;
            }
            case MessageType.FileChunk:
            {
                if (partial is null || downloadId is null || downloadName is null)
                    throw new InvalidOperationException("Chunk before offer.");
                var chunk = FileChunkMessage.Decode(msg.Payload);
                if (chunk.TransferId != downloadId || chunk.ChunkIndex != nextChunk)
                    throw new InvalidOperationException("Chunk sequencing error.");
                await partial.WriteAsync(chunk.Data, cts.Token);
                nextChunk++;
                if (nextChunk < downloadChunks)
                    break;
                await partial.DisposeAsync();
                partial = null;
                var dest = Path.Combine(downloads, FileOfferMessage.SanitizeFileName(downloadName));
                if (File.Exists(dest))
                {
                    var stem = Path.GetFileNameWithoutExtension(dest);
                    var ext = Path.GetExtension(dest);
                    dest = Path.Combine(downloads, $"{stem}-proof-{DateTime.Now:HHmmss}{ext}");
                }
                File.Move(partialPath, dest, overwrite: false);
                await FramedMessage.WriteAsync(
                    stream,
                    MessageType.FileAck,
                    new FileAckMessage(downloadId.Value, FileAckStatus.Complete, dest).Encode(),
                    cts.Token);
                savedPath = dest;
                break;
            }
            default:
                throw new InvalidOperationException($"Unexpected {msg.Type} during download.");
        }
    }
}
finally
{
    if (partial is not null)
        await partial.DisposeAsync();
    try { if (File.Exists(partialPath)) File.Delete(partialPath); } catch { /* ignore */ }
}

if (!File.Exists(savedPath))
    throw new InvalidOperationException($"Download missing: {savedPath}");
Console.WriteLine($"DOWNLOAD_OK {savedPath}");
Console.WriteLine("PROOF_FILE_TRANSFER_OK");
