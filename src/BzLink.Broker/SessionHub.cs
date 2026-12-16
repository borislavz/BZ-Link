using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using BzLink.Protocol;

namespace BzLink.Broker;

internal sealed class SessionHub
{
    private readonly ConcurrentDictionary<string, Room> _rooms = new(StringComparer.Ordinal);
    /// <summary>Unpaired code lifetime. Paired rooms stay until a socket closes (ExpiresUtc is bookkeeping only).</summary>
    private readonly TimeSpan _codeTtl = TimeSpan.FromMinutes(60);
    private static readonly TimeSpan PairedSessionTtl = TimeSpan.FromHours(24);

    public async Task HandleAsync(WebSocket socket, CancellationToken ct)
    {
        var text = await ReceiveTextAsync(socket, ct).ConfigureAwait(false);
        if (text is null)
        {
            await CloseAsync(socket, "empty").ConfigureAwait(false);
            return;
        }

        BrokerHello? hello;
        try { hello = BrokerJson.Deserialize<BrokerHello>(text); }
        catch
        {
            await SendEventAsync(socket, new BrokerEvent { Type = "error", Message = "Invalid hello JSON." }, ct)
                .ConfigureAwait(false);
            await CloseAsync(socket, "bad hello").ConfigureAwait(false);
            return;
        }

        if (hello is null || string.IsNullOrWhiteSpace(hello.Role))
        {
            await SendEventAsync(socket, new BrokerEvent { Type = "error", Message = "Missing role." }, ct)
                .ConfigureAwait(false);
            await CloseAsync(socket, "missing role").ConfigureAwait(false);
            return;
        }

        if (string.Equals(hello.Role, "client", StringComparison.OrdinalIgnoreCase))
            await HandleClientAsync(socket, hello.MachineName ?? "Client", ct).ConfigureAwait(false);
        else if (string.Equals(hello.Role, "master", StringComparison.OrdinalIgnoreCase))
            await HandleMasterAsync(socket, hello.Code ?? "", ct).ConfigureAwait(false);
        else
        {
            await SendEventAsync(socket, new BrokerEvent { Type = "error", Message = "Role must be client or master." }, ct)
                .ConfigureAwait(false);
            await CloseAsync(socket, "bad role").ConfigureAwait(false);
        }
    }

    private async Task HandleClientAsync(WebSocket socket, string machineName, CancellationToken ct)
    {
        CleanupExpired();
        var code = AllocateCode();
        var room = new Room(code, machineName, socket, DateTime.UtcNow + _codeTtl);
        if (!_rooms.TryAdd(code, room))
        {
            await SendEventAsync(socket, new BrokerEvent { Type = "error", Message = "Could not allocate code." }, ct)
                .ConfigureAwait(false);
            await CloseAsync(socket, "alloc").ConfigureAwait(false);
            return;
        }

        try
        {
            await SendEventAsync(socket, new BrokerEvent { Type = "code", Code = code }, ct).ConfigureAwait(false);
            await SendEventAsync(socket, new BrokerEvent { Type = "waiting", Message = "Waiting for Master…" }, ct)
                .ConfigureAwait(false);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_codeTtl);
            try
            {
                await room.Paired.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await SendEventAsync(socket, new BrokerEvent { Type = "error", Message = "Code expired." }, ct)
                    .ConfigureAwait(false);
                return;
            }

            if (room.Master is null || room.Master.State != WebSocketState.Open)
                return;

            await SendEventAsync(socket, new BrokerEvent
            {
                Type = "paired",
                Code = code,
                MachineName = machineName,
            }, ct).ConfigureAwait(false);

            Console.WriteLine($"[{DateTime.UtcNow:O}] room {code} paired — relaying");
            var reason = await RelayBothAsync(room.Client, room.Master, ct).ConfigureAwait(false);
            Console.WriteLine($"[{DateTime.UtcNow:O}] room {code} relay ended — {reason}");
        }
        finally
        {
            _rooms.TryRemove(code, out _);
            await CloseQuietAsync(room.Master).ConfigureAwait(false);
            await CloseQuietAsync(socket).ConfigureAwait(false);
        }
    }

    private async Task HandleMasterAsync(WebSocket socket, string code, CancellationToken ct)
    {
        CleanupExpired();
        code = (code ?? "").Trim();
        if (code.Length != 4 || !code.All(char.IsDigit))
        {
            await SendEventAsync(socket, new BrokerEvent { Type = "error", Message = "Enter a 4-digit code." }, ct)
                .ConfigureAwait(false);
            await CloseAsync(socket, "bad code").ConfigureAwait(false);
            return;
        }

        if (!_rooms.TryGetValue(code, out var room))
        {
            await SendEventAsync(socket, new BrokerEvent { Type = "error", Message = "Unknown or expired code." }, ct)
                .ConfigureAwait(false);
            await CloseAsync(socket, "unknown").ConfigureAwait(false);
            return;
        }

        lock (room.Gate)
        {
            if (room.Master is not null || room.Paired.Task.IsCompleted)
            {
                _ = SendEventAsync(socket, new BrokerEvent { Type = "error", Message = "Code already in use." }, ct);
                _ = CloseAsync(socket, "busy");
                return;
            }

            room.Master = socket;
            room.ExpiresUtc = DateTime.UtcNow + PairedSessionTtl;
            room.Paired.TrySetResult(true);
        }

        await SendEventAsync(socket, new BrokerEvent
        {
            Type = "paired",
            Code = code,
            MachineName = room.MachineName,
        }, ct).ConfigureAwait(false);

        // Stay open until the Client-owned relay finishes and closes sockets.
        try
        {
            var buffer = new byte[16];
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                // Park until closed — actual Master→Client traffic is read inside RelayBothAsync
                // on a dedicated receive loop. We must NOT also receive here.
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _rooms.TryRemove(code, out _);
            await CloseQuietAsync(room.Client).ConfigureAwait(false);
            await CloseQuietAsync(socket).ConfigureAwait(false);
        }
    }

    private static async Task<string> RelayBothAsync(WebSocket client, WebSocket master, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clientToMaster = PumpAsync(client, master, "client→master", linked.Token);
        var masterToClient = PumpAsync(master, client, "master→client", linked.Token);
        var done = await Task.WhenAny(clientToMaster, masterToClient).ConfigureAwait(false);
        linked.Cancel();
        try { await Task.WhenAll(Ignore(clientToMaster), Ignore(masterToClient)).ConfigureAwait(false); }
        catch { /* ignore */ }

        try { return await done.ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            return $"cancelled; client={WebSocketCloseInfo.Describe(client)} master={WebSocketCloseInfo.Describe(master)}";
        }
        catch (Exception ex)
        {
            return $"exception {ex.GetType().Name}: {ex.Message}; client={WebSocketCloseInfo.Describe(client)} master={WebSocketCloseInfo.Describe(master)}";
        }
    }

    private static async Task<string> PumpAsync(WebSocket from, WebSocket to, string direction, CancellationToken ct)
    {
        var buffer = new byte[256 * 1024];
        try
        {
            while (!ct.IsCancellationRequested && from.State == WebSocketState.Open && to.State == WebSocketState.Open)
            {
                var result = await from.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return $"{direction} closed by peer ({WebSocketCloseInfo.Describe(from)})";
                }

                if (result.MessageType != WebSocketMessageType.Binary)
                {
                    // Drain non-binary (should not happen after pairing).
                    while (!result.EndOfMessage)
                        result = await from.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    continue;
                }

                using var ms = new MemoryStream();
                ms.Write(buffer, 0, result.Count);
                while (!result.EndOfMessage)
                {
                    result = await from.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (result.MessageType != WebSocketMessageType.Binary)
                        break;
                    ms.Write(buffer, 0, result.Count);
                }

                var payload = ms.ToArray();
                await to.SendAsync(payload, WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
            }

            return $"{direction} stopped (from={from.State}, to={to.State}, " +
                   $"fromClose={WebSocketCloseInfo.Describe(from)}, toClose={WebSocketCloseInfo.Describe(to)})";
        }
        catch (OperationCanceledException)
        {
            return $"{direction} cancelled";
        }
        catch (WebSocketException ex)
        {
            return $"{direction} WebSocketException: {ex.Message} " +
                   $"(from={WebSocketCloseInfo.Describe(from)}, to={WebSocketCloseInfo.Describe(to)})";
        }
        catch (Exception ex)
        {
            return $"{direction} {ex.GetType().Name}: {ex.Message}";
        }
    }

    private static async Task Ignore(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch { /* ignore */ }
    }

    private string AllocateCode()
    {
        for (var attempt = 0; attempt < 64; attempt++)
        {
            var code = RandomNumberGenerator.GetInt32(1000, 10000).ToString();
            if (!_rooms.ContainsKey(code))
                return code;
        }

        throw new InvalidOperationException("Unable to allocate pairing code.");
    }

    private void CleanupExpired()
    {
        var now = DateTime.UtcNow;
        foreach (var kv in _rooms)
        {
            // Never TTL-evict an already-paired room; lifetime is the open WebSockets.
            if (kv.Value.Master is not null || now <= kv.Value.ExpiresUtc)
                continue;
            if (_rooms.TryRemove(kv.Key, out var room))
            {
                room.Paired.TrySetCanceled();
                _ = CloseQuietAsync(room.Client);
            }
        }
    }

    private static async Task<string?> ReceiveTextAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            if (result.MessageType != WebSocketMessageType.Text)
                throw new InvalidDataException("Expected text signaling message.");
            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                break;
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static Task SendEventAsync(WebSocket socket, BrokerEvent ev, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(BrokerJson.Serialize(ev));
        return socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
    }

    private static async Task CloseAsync(WebSocket socket, string reason)
    {
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, reason, CancellationToken.None)
                    .ConfigureAwait(false);
        }
        catch { /* ignore */ }
    }

    private static async Task CloseQuietAsync(WebSocket? socket)
    {
        if (socket is null) return;
        await CloseAsync(socket, "done").ConfigureAwait(false);
    }

    private sealed class Room
    {
        public Room(string code, string machineName, WebSocket client, DateTime expiresUtc)
        {
            Code = code;
            MachineName = machineName;
            Client = client;
            ExpiresUtc = expiresUtc;
        }

        public string Code { get; }
        public string MachineName { get; }
        public WebSocket Client { get; }
        public WebSocket? Master { get; set; }
        public DateTime ExpiresUtc { get; set; }
        public object Gate { get; } = new();
        public TaskCompletionSource<bool> Paired { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
