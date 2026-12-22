using System.Text.Json;
using System.Text.Json.Serialization;

namespace BzLink.Protocol;

public static class BrokerDefaults
{
    /// <summary>Legacy broker URLs kept for BzLink.Broker only. Client/Master apps no longer connect here.</summary>
    public const string DefaultBrokerWsUrl = "wss://bz-link.fly.dev/ws";
    public const string LocalBrokerWsUrl = "ws://127.0.0.1:5080/ws";
}

public static class BrokerJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
}

public sealed class BrokerHello
{
    public string Role { get; set; } = ""; // "client" | "master"
    public string? MachineName { get; set; }
    public string? Code { get; set; }
}

public sealed class BrokerEvent
{
    public string Type { get; set; } = ""; // code | paired | error | waiting
    public string? Code { get; set; }
    public string? Message { get; set; }
    public string? MachineName { get; set; }
}
