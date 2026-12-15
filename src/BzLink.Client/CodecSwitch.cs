using BzLink.Protocol;

namespace BzLink.Client;

/// <summary>Thread-safe pending codec change from Master SetCodec messages.</summary>
internal sealed class CodecSwitch
{
    private int _pending;
    private int _flag;

    public void Request(ScreenCodec codec)
    {
        Volatile.Write(ref _pending, (int)codec);
        Interlocked.Exchange(ref _flag, 1);
    }

    public bool TryConsume(out ScreenCodec codec)
    {
        if (Interlocked.Exchange(ref _flag, 0) == 0)
        {
            codec = default;
            return false;
        }

        codec = (ScreenCodec)Volatile.Read(ref _pending);
        return true;
    }
}
