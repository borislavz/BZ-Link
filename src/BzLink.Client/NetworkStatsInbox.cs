using BzLink.Protocol;

namespace BzLink.Client;

/// <summary>Thread-safe Master NetworkStats handoff into the encode loop.</summary>
internal sealed class NetworkStatsInbox
{
    private float _mbps;
    private int _dropped;
    private int _flag;

    public void Publish(float mbps, ushort droppedFrames)
    {
        Volatile.Write(ref _mbps, mbps);
        Interlocked.Add(ref _dropped, droppedFrames);
        Interlocked.Exchange(ref _flag, 1);
    }

    public bool TryConsume(out float mbps, out ushort dropped)
    {
        if (Interlocked.Exchange(ref _flag, 0) == 0 && Volatile.Read(ref _dropped) == 0)
        {
            mbps = 0;
            dropped = 0;
            return false;
        }

        mbps = Volatile.Read(ref _mbps);
        var d = Interlocked.Exchange(ref _dropped, 0);
        dropped = (ushort)Math.Clamp(d, 0, ushort.MaxValue);
        return true;
    }
}
