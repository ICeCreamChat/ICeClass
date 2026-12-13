using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ICeClass.VideoBooth.Transport;

public sealed record RoomRegistration(string Id, string ViewerKey, string JoinKey, JsonElement[]? IceServers = null, bool RequireApproval = true);

public sealed class RoomStore : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Room> rooms = new();
    public Room Register(RoomRegistration registration, bool keepExisting = false)
    {
        if (string.IsNullOrEmpty(registration.Id) || string.IsNullOrEmpty(registration.ViewerKey) || string.IsNullOrEmpty(registration.JoinKey) || registration.Id.Length is < 16 or > 80 || registration.ViewerKey.Length is < 24 or > 128 || registration.JoinKey.Length is < 24 or > 128)
            throw new ArgumentException("配对信息不完整。");
        if (keepExisting && rooms.TryGetValue(registration.Id, out var existing))
        {
            if (!existing.Authorize("viewer", registration.ViewerKey) || !existing.Authorize("sender", registration.JoinKey))
                throw new ArgumentException("配对信息不匹配。");
            return existing;
        }
        if (rooms.Count >= 256) throw new InvalidOperationException("连接服务繁忙，请稍后重试。");
        var room = new Room(registration);
        if (!rooms.TryAdd(registration.Id, room))
        {
            if (keepExisting && rooms.TryGetValue(registration.Id, out existing)
                && existing.Authorize("viewer", registration.ViewerKey) && existing.Authorize("sender", registration.JoinKey)) return existing;
            throw new InvalidOperationException("此配对已经存在，请生成新的二维码。");
        }
        return room;
    }
    public Room? Find(string id) => rooms.GetValueOrDefault(id);
    public async Task<bool> Remove(string id, string key)
    {
        if (!rooms.TryGetValue(id, out var room) || room.Registration.ViewerKey != key) return false;
        if (rooms.TryRemove(id, out room)) await room.DisposeAsync();
        return true;
    }
    public async Task RemoveIdle()
    {
        foreach (var pair in rooms)
            if (pair.Value.IsIdle && rooms.TryRemove(pair.Key, out var room)) await room.DisposeAsync();
    }
    public async ValueTask DisposeAsync()
    {
        foreach (var room in rooms.Values) await room.DisposeAsync();
        rooms.Clear();
    }
}

public sealed class Room : IAsyncDisposable
{
    public RoomRegistration Registration { get; }
    private readonly object sync = new();
    private Peer? viewer;
    private Peer? sender;
    private string? controller;
    private bool closed;
    private readonly Dictionary<string, (Peer Peer, string Code)> pending = new();
    private DateTime lastActivity = DateTime.UtcNow;
    internal bool HasPeers { get { lock (sync) return viewer is not null || sender is not null; } }
    public bool IsIdle { get { lock (sync) return viewer is null && sender is null && DateTime.UtcNow - lastActivity > TimeSpan.FromHours(2); } }
    public Room(RoomRegistration registration) => Registration = registration;
    public bool Authorize(string role, string key)
    {
        lock (sync) return !closed && role switch
        {
            "viewer" => key == Registration.ViewerKey,
            "sender" => key == Registration.JoinKey,
            _ => false
        };
    }

    private static string Token() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('/', '_').Replace('+', '-');

    private async Task Candidates()
    {
        Peer? board;
        string message;
        lock (sync)
        {
            board = viewer;
            message = JsonSerializer.Serialize(new { type = "auth_request", payload = pending.Select(pair =>
                new { candidateId = pair.Key, code = pair.Value.Code }).ToArray() });
        }
        if (board is not null) await board.Send(message);
    }

    private async Task Grant(Peer peer, string token, JsonElement[] servers)
    {
        await peer.Send(JsonSerializer.Serialize(new { type = "auth_granted", payload = new { controllerToken = token, iceServers = servers } }));
        Peer? board;
        lock (sync) board = viewer;
        if (board is not null) await board.Send("{\"type\":\"auth_active\"}");
        await NotifyPeers();
    }

    private async Task<bool> Request(Peer peer, string? token, JsonElement[] servers)
    {
        Peer? previous = null;
        string? code = null;
        bool resume;
        lock (sync)
        {
            if (closed) return false;
            resume = controller is not null && token is { Length: 43 } && CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(controller), Encoding.ASCII.GetBytes(token));
            if (resume) { previous = sender; sender = peer; }
            else if (string.IsNullOrEmpty(token) && controller is null && pending.Count < 2)
            {
                do code = RandomNumberGenerator.GetInt32(10000).ToString("D4"); while (pending.Values.Any(item => item.Code == code));
                pending.Add(Token(), (peer, code));
            }
        }
        if (resume)
        {
            if (previous is not null) await previous.Replace();
            await Grant(peer, token!, servers);
        }
        else if (code is not null)
        {
            await peer.Send(JsonSerializer.Serialize(new { type = "auth_pending", payload = new { code } }));
            await Candidates();
        }
        else { await peer.Send("{\"type\":\"auth_busy\"}"); await peer.Replace(4003); return false; }
        return true;
    }

    private async Task ExpireCandidate(Peer peer, CancellationToken token)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(1), token); }
        catch (OperationCanceledException) { return; }
        lock (sync)
        {
            var key = pending.FirstOrDefault(entry => entry.Value.Peer == peer).Key;
            if (key is null || !pending.Remove(key)) return;
        }
        await Candidates();
        await peer.Replace(4003);
    }

    private async Task Decide(Peer board, string? id, bool approve, JsonElement[] servers)
    {
        List<Peer> reject = [];
        Peer? grant = null;
        string? token = null;
        lock (sync)
        {
            if (closed || viewer != board || controller is not null || id is null || !pending.Remove(id, out var item)) return;
            if (approve && item.Peer.Socket.State == WebSocketState.Open)
            {
                grant = sender = item.Peer;
                token = controller = Token();
                reject.AddRange(pending.Values.Select(entry => entry.Peer));
                pending.Clear();
            }
            else reject.Add(item.Peer);
        }
        if (grant is not null) await Grant(grant, token!, servers);
        await Candidates();
        foreach (var candidate in reject) await candidate.Replace(4003);
    }

    public async Task Handle(WebSocket socket, string role, CancellationToken cancellation, JsonElement[]? iceServers = null)
    {
        var peer = new Peer(socket);
        var servers = iceServers ?? Registration.IceServers ?? [];
        var authenticating = role == "sender" && Registration.RequireApproval;
        using var hello = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using var waiting = new CancellationTokenSource();
        if (authenticating) hello.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            if (!authenticating)
            {
                Peer? replaced;
                bool active;
                lock (sync)
                {
                    if (closed) return;
                    replaced = role == "viewer" ? viewer : sender;
                    if (role == "viewer") viewer = peer; else sender = peer;
                    lastActivity = DateTime.UtcNow;
                    active = controller is not null;
                }
                if (replaced is not null) await replaced.Replace();
                if (role == "viewer" && Registration.RequireApproval)
                {
                    await Candidates();
                    if (active) await peer.Send("{\"type\":\"auth_active\"}");
                }
                await NotifyPeers();
            }
            var buffer = new byte[8192];
            while (socket.State == WebSocketState.Open && !cancellation.IsCancellationRequested)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, authenticating ? hello.Token : cancellation);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    if (result.MessageType != WebSocketMessageType.Text || message.Length + result.Count > 65536)
                    {
                        await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "消息过大或格式错误", cancellation);
                        return;
                    }
                    message.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);
                var bytes = message.ToArray();
                using var json = JsonDocument.Parse(bytes);
                if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("type", out var typeElement)
                    || typeElement.ValueKind != JsonValueKind.String) continue;
                var type = typeElement.GetString();
                var payload = json.RootElement.TryGetProperty("payload", out var obj) && obj.ValueKind == JsonValueKind.Object ? obj : default;
                string? Field(string name) => payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var value) &&
                    value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                if (authenticating)
                {
                    if (type != "auth_request" || !await Request(peer, Field("controllerToken"), servers)) return;
                    authenticating = false;
                    _ = ExpireCandidate(peer, waiting.Token);
                    continue;
                }
                if (role == "viewer" && type is "auth_approve" or "auth_reject")
                {
                    await Decide(peer, Field("candidateId"), type == "auth_approve", servers);
                    continue;
                }
                if (role == "viewer" && type == "auth_revoke")
                {
                    lock (sync) { if (viewer != peer) return; closed = true; }
                    await DisposeAsync(); return;
                }
                if (type is not ("offer" or "answer" or "candidate" or "state" or "ready" or "pause" or "ping" or "orientation" or "media-stats") &&
                    !(role == "sender" && type == "control_cmd" || role == "viewer" && type is "board_state" or "cmd_ack")) continue;
                Peer? target;
                lock (sync)
                {
                    if (pending.Values.Any(entry => entry.Peer == peer)) continue;
                    if (closed || (role == "viewer" ? viewer : sender) != peer) return;
                    lastActivity = DateTime.UtcNow;
                    target = role == "viewer" ? sender : viewer;
                }
                if (type == "ping") await peer.Send("{\"type\":\"pong\"}");
                else if (target is not null) await target.Send(bytes);
            }
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException or JsonException) { }
        finally
        {
            waiting.Cancel();
            var current = false;
            var removed = false;
            lock (sync)
            {
                if (pending.FirstOrDefault(entry => entry.Value.Peer == peer).Key is { } key) removed = pending.Remove(key);
                if (role == "viewer" && viewer == peer) { viewer = null; current = true; }
                if (role == "sender" && sender == peer) { sender = null; current = true; }
                lastActivity = DateTime.UtcNow;
            }
            if (removed) await Candidates();
            if (current) await NotifyPeers();
            socket.Dispose();
        }
    }

    private async Task NotifyPeers()
    {
        Peer? a, b;
        lock (sync) { a = viewer; b = sender; }
        if (a is not null) await a.Send(JsonSerializer.Serialize(new { type = "peer", present = b is not null }));
        if (b is not null) await b.Send(JsonSerializer.Serialize(new { type = "peer", present = a is not null }));
    }
    public async ValueTask DisposeAsync()
    {
        List<Peer> peers;
        lock (sync)
        {
            closed = true; controller = null;
            peers = pending.Values.Select(item => item.Peer).ToList();
            if (sender is not null) peers.Add(sender);
            if (viewer is not null) peers.Add(viewer);
            pending.Clear(); viewer = sender = null;
        }
        await Task.WhenAll(peers.Select(peer => peer.Replace(4004)));
    }
    private sealed class Peer(WebSocket socket)
    {
        public WebSocket Socket { get; } = socket;
        private readonly SemaphoreSlim sending = new(1);
        public async Task Replace(int code = 4001)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var acquired = false;
            try
            {
                await sending.WaitAsync(timeout.Token); acquired = true;
                if (Socket.State == WebSocketState.Open)
                    await Socket.CloseOutputAsync((WebSocketCloseStatus)code, "本次连接已结束", timeout.Token);
            }
            catch (Exception e) when (e is WebSocketException or ObjectDisposedException or OperationCanceledException) { Socket.Abort(); }
            finally { if (acquired) sending.Release(); }
        }
        public Task Send(string text) => Send(Encoding.UTF8.GetBytes(text));
        public async Task Send(byte[] bytes)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var acquired = false;
            try { await sending.WaitAsync(timeout.Token); acquired = true; if (Socket.State == WebSocketState.Open) await Socket.SendAsync(bytes, WebSocketMessageType.Text, true, timeout.Token); }
            catch (Exception e) when (e is WebSocketException or ObjectDisposedException or OperationCanceledException) { Socket.Abort(); }
            finally { if (acquired) sending.Release(); }
        }
    }
}
