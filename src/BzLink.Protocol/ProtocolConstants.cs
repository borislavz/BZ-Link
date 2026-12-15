namespace BzLink.Protocol;

public static class ProtocolConstants
{
    public const int SessionPort = 19500;
    public const int DiscoveryPort = 19501;
    public const int ProtocolVersion = 2;
    public const string DiscoveryMagic = "BZLINK_DISCOVER";
    public const string DiscoveryResponsePrefix = "BZLINK_CLIENT";
}
