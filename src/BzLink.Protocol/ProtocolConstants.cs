namespace BzLink.Protocol;

public static class ProtocolConstants
{
    public const int SessionPort = 19500;
    public const int DiscoveryPort = 19501;
    public const int ProtocolVersion = 5;
    public const string DiscoveryMagic = "BZLINK_DISCOVER";
    public const string DiscoveryResponsePrefix = "BZLINK_CLIENT";

    /// <summary>
    /// WebSocket protocol ping interval for broker and Client/Master sockets.
    /// Keeps Fly Proxy / intermediate NATs from treating long assist sessions as idle.
    /// </summary>
    public static readonly TimeSpan WebSocketKeepAliveInterval = TimeSpan.FromSeconds(20);
}
