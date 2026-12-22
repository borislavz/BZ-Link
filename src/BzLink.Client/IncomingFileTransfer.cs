using System.IO;
using BzLink.Protocol;

namespace BzLink.Client;

/// <summary>Buffers an Upload (Master → Client Desktop) until all chunks arrive.</summary>
internal sealed class IncomingFileTransfer : IDisposable
{
    private readonly string _tempPath;
    private FileStream? _stream;
    private long _received;

    public uint TransferId { get; }
    public string FileName { get; }
    public long FileSize { get; }
    public uint TotalChunks { get; }
    public uint NextChunkIndex { get; private set; }

    public IncomingFileTransfer(FileOfferMessage offer)
    {
        TransferId = offer.TransferId;
        FileName = offer.FileName;
        FileSize = offer.FileSize;
        TotalChunks = offer.TotalChunks;
        _tempPath = Path.Combine(Path.GetTempPath(), $"bzlink-upload-{offer.TransferId:x8}.partial");
        _stream = new FileStream(_tempPath, FileMode.Create, FileAccess.Write, FileShare.None);
    }

    public void WriteChunk(FileChunkMessage chunk)
    {
        if (chunk.TransferId != TransferId)
            throw new InvalidOperationException("Transfer id mismatch.");
        if (chunk.ChunkIndex != NextChunkIndex)
            throw new InvalidOperationException($"Expected chunk {NextChunkIndex}, got {chunk.ChunkIndex}.");
        if (_stream is null)
            throw new ObjectDisposedException(nameof(IncomingFileTransfer));

        _stream.Write(chunk.Data, 0, chunk.Data.Length);
        _received += chunk.Data.Length;
        NextChunkIndex++;
    }

    public string FinalizeToDesktop()
    {
        if (_stream is null)
            throw new ObjectDisposedException(nameof(IncomingFileTransfer));
        if (NextChunkIndex != TotalChunks)
            throw new InvalidOperationException($"Missing chunks: got {NextChunkIndex} of {TotalChunks}.");
        if (FileSize >= 0 && _received != FileSize)
            throw new InvalidOperationException($"Size mismatch: got {_received}, expected {FileSize}.");

        _stream.Dispose();
        _stream = null;

        var dest = FileDialogBridge.UniqueDesktopPath(FileName);
        File.Move(_tempPath, dest, overwrite: false);
        return dest;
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
