using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using ICeClass.VideoBooth.Transport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

internal static class RoomChecks
{
    internal static async Task Run(Action<bool, string> expect)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        await using var rooms = new RoomStore();
        var auth = BoothServer.NewRegistration([JsonSerializer.SerializeToElement(new { urls = "stun:example.invalid" })]);
        rooms.Register(auth);
        BoothServer.AddCommonRoutes(app, rooms);
        await app.StartAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        var origin = new Uri(app.Urls.Single());
        using var http = new HttpClient { BaseAddress = origin };
        using var page = await http.GetAsync("/phone", token);
        expect(page.Headers.GetValues("Content-Security-Policy").Single().Contains("img-src 'self' blob:;"), "local phone CSP permits peer thumbnails, not inline data images");
        var path = $"/api/phone?room={auth.Id}&join={auth.JoinKey}";
        using var config = JsonDocument.Parse(await http.GetStringAsync(path, token));
        expect(config.RootElement.GetProperty("requireApproval").GetBoolean() && config.RootElement.GetProperty("iceServers").GetArrayLength() == 0,
            "room QR does not grant control or early ICE credentials");
        async Task<ClientWebSocket> Connect(bool viewer = false, string controller = "")
        {
            var socket = new ClientWebSocket();
            var role = viewer ? "viewer" : "sender";
            await socket.ConnectAsync(new Uri($"ws://{origin.Authority}/signal?room={auth.Id}&role={role}&key={(viewer ? auth.ViewerKey : auth.JoinKey)}"), token);
            if (!viewer) await Send(socket, new { type = "auth_request", payload = new { controllerToken = controller } });
            return socket;
        }
        Task Send(ClientWebSocket socket, object value) => socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(value)), WebSocketMessageType.Text, true, token);
        async Task<JsonElement> Read(ClientWebSocket socket, string type)
        {
            var bytes = new byte[8192];
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(bytes), token);
            if (!result.EndOfMessage || result.MessageType != WebSocketMessageType.Text) throw new Exception("No room packet: " + type);
            var packet = JsonSerializer.Deserialize<JsonElement>(bytes.AsSpan(0, result.Count));
            if (packet.GetProperty("type").GetString() != type) throw new Exception("Unexpected room packet, expected " + type);
            return packet;
        }
        using var board = await Connect(true);
        await Read(board, "auth_request"); await Read(board, "peer");
        using var phone = await Connect();
        var code = (await Read(phone, "auth_pending")).GetProperty("payload").GetProperty("code").GetString();
        var candidate = (await Read(board, "auth_request")).GetProperty("payload")[0];
        expect(code?.Length == 4 && candidate.GetProperty("code").GetString() == code, "local approval matches a four-digit code");
        await Send(phone, new { type = "offer" });
        await Send(phone, new { type = "control_cmd" });
        using var waiting = await Connect();
        await Read(waiting, "auth_pending");
        expect((await Read(board, "auth_request")).GetProperty("payload").GetArrayLength() == 2, "unapproved phones cannot forward media or commands");
        using var extra = await Connect(); await Read(extra, "auth_busy");
        await Send(board, new { type = "auth_approve", payload = candidate });
        var grant = (await Read(phone, "auth_granted")).GetProperty("payload");
        var secret = grant.GetProperty("controllerToken").GetString()!;
        expect(secret.Length == 43 && grant.GetProperty("iceServers").GetArrayLength() == 1, "local grant issues a session token and ICE configuration");
        await Read(board, "auth_active"); await Read(board, "peer"); await Read(board, "auth_request"); await Read(phone, "peer");
        using var guest = await Connect(); await Read(guest, "auth_busy");
        await Send(phone, new { type = "control_cmd", payload = new { action = "freeze" } });
        expect((await Read(board, "control_cmd")).GetProperty("payload").GetProperty("action").GetString() == "freeze", "a later scan cannot displace the local controller");
        await phone.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", token);
        await Read(board, "peer");
        using var resumed = await Connect(controller: secret);
        await Read(resumed, "auth_granted"); await Read(board, "auth_active"); await Read(board, "peer"); await Read(resumed, "peer");
        await Send(board, new { type = "auth_revoke" });
        var closed = await resumed.ReceiveAsync(new ArraySegment<byte>(new byte[1024]), token);
        expect((int?)closed.CloseStatus == 4004 && (await http.GetAsync(path, token)).StatusCode == HttpStatusCode.Unauthorized,
            "local reconnect uses the original token; revocation invalidates the QR and session");
    }
}
