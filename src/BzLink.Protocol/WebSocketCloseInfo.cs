using System.Net.WebSockets;

namespace BzLink.Protocol;

/// <summary>Human-readable WebSocket close diagnostics for Client/Master/broker logs.</summary>
public static class WebSocketCloseInfo
{
    public static string Describe(WebSocket? ws, string? fallback = null)
    {
        if (ws is null)
            return fallback ?? "no socket";

        var status = ws.CloseStatus;
        var desc = ws.CloseStatusDescription;
        if (status is null)
        {
            if (!string.IsNullOrWhiteSpace(fallback))
                return $"{fallback} (state={ws.State})";
            return $"state={ws.State}";
        }

        var text = $"{(int)status.Value} {status.Value}";
        if (!string.IsNullOrWhiteSpace(desc))
            text += $": {desc}";
        return text;
    }
}
