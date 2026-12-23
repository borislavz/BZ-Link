using BzLink.Protocol;

namespace BzLink.Client;

/// <summary>Thread-safe pending stream-settings change from Master SetCodec messages.</summary>
internal sealed class CodecSwitch
{
    private int _pendingCodec;
    private int _pendingQuality;
    private int _flag;

    public void Request(ScreenCodec codec, StreamQuality quality)
    {
        Volatile.Write(ref _pendingCodec, (int)codec);
        Volatile.Write(ref _pendingQuality, (int)QualityProfile.Normalize(quality));
        Interlocked.Exchange(ref _flag, 1);
    }

    public bool TryConsume(out QualityProfile profile)
    {
        if (Interlocked.Exchange(ref _flag, 0) == 0)
        {
            profile = default;
            return false;
        }

        var codec = (ScreenCodec)Volatile.Read(ref _pendingCodec);
        var quality = (StreamQuality)Volatile.Read(ref _pendingQuality);
        profile = QualityProfile.For(quality, codec);
        return true;
    }
}
