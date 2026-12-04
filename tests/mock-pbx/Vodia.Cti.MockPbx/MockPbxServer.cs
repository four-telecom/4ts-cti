using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Vodia.Cti.MockPbx;

/// <summary>
/// HTTP/WebSocket front-end of the mock PBX. Listens on loopback only.
/// Documented endpoints: PUT/POST/GET /rest/system/session, GET/POST /rest/user/{u}@{d}/calls,
/// WS /websocket?domain=&amp;user=. Test control endpoints live under /_mock/ and do not exist on a real PBX.
/// </summary>
public sealed class MockPbxServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private MockPbxServer(WebApplication app, MockPbxState state)
    {
        _app = app;
        State = state;
    }

    public MockPbxState State { get; }
    public Uri BaseAddress { get; private set; } = null!;

    public static async Task<MockPbxServer> StartAsync(int port = 0, MockPbxState? state = null, bool verboseLogging = false)
    {
        state ??= new MockPbxState();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel(o => o.Listen(System.Net.IPAddress.Loopback, port));
        builder.Logging.ClearProviders();
        if (verboseLogging) builder.Logging.AddConsole();
        builder.Services.AddSingleton(state);
        var app = builder.Build();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(10) });
        Map(app, state);
        var server = new MockPbxServer(app, state);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        server.BaseAddress = new Uri(address.Replace("[::]", "127.0.0.1").Replace("0.0.0.0", "127.0.0.1"));
        return server;
    }

    private static void Map(WebApplication app, MockPbxState state)
    {
        // ---- session (documented) ----
        app.MapPut("/rest/system/session", async (HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            state.Log("PUT", ctx.Request.Path, "[redacted login]");
            if (body?["name"]?.GetValue<string>() != "auth" || body["value"]?.GetValue<string>() is not { } value) return Results.BadRequest();
            var session = state.LoginWithMd5(value);
            // Verified on Vodia 70.x: a rejected login answers 200 OK with an empty JSON string.
            return session is null ? Results.Json("") : SessionResult(ctx, state, session);
        });

        app.MapPost("/rest/system/session", async (HttpContext ctx) =>
        {
            var body = await ReadJson(ctx);
            var name = body?["name"]?.GetValue<string>();
            state.Log("POST", ctx.Request.Path, name);
            if (name == "3rd")
            {
                if (!state.CheckAdminBasic(ctx.Request.Headers.Authorization)) return Results.StatusCode(401);
                var domain = body!["domain"]?.GetValue<string>();
                var user = body["username"]?.GetValue<string>();
                if (domain is null || user is null) return Results.BadRequest(); // admin-only scopes not simulated
                return Results.Json(state.MintToken(domain, user));
            }
            if (name == "session" && body!["value"]?.GetValue<string>() is { } token)
            {
                var session = state.ActivateToken(token);
                return session is null ? Results.StatusCode(403) : SessionResult(ctx, state, session);
            }
            return Results.BadRequest();
        });

        // Challenge-response login as used by the Vodia 70.x web login (js/welcome.js).
        app.MapPost("/rest/system/login", async (HttpContext ctx) =>
        {
            if (!state.ChallengeLoginEnabled) return Results.NotFound();
            var body = await ReadJson(ctx);
            var method = body?["method"]?.GetValue<string>();
            state.Log("POST", ctx.Request.Path, method);
            if (method == "get-password" && body!["username"]?.GetValue<string>() is { } user)
            {
                var (id, challenge) = state.CreateChallenge(user);
                var answer = new JsonObject { ["id"] = id, ["challenge"] = challenge };
                if (state.LoginAlgorithm is { } algorithm) { answer["algorithm"] = algorithm; answer["totp"] = false; }
                else answer["timeout"] = 60000; // newer PBX: no algorithm, password always md5
                return Results.Json(answer);
            }
            if (method == "login-password" && body!["id"] is { } idNode && body["username"]?.GetValue<string>() is { } u && body["hash"]?.GetValue<string>() is { } hash)
            {
                var session = state.LoginWithChallenge(idNode.GetValue<int>(), u, hash);
                if (session is null) return Results.Json(new JsonObject { ["success"] = false }); // real PBX: 200 + success=false
                ctx.Response.Headers.Append("Set-Cookie", $"session={session}; Path=/; SameSite=Strict; HttpOnly{(ctx.Request.IsHttps ? "; Secure" : "")}");
                return Results.Json(new JsonObject { ["success"] = true });
            }
            return Results.BadRequest();
        });

        app.MapGet("/rest/system/session", (HttpContext ctx) =>
        {
            state.Log("GET", ctx.Request.Path, null);
            if (!Authorized(ctx, state, null, null)) return Results.StatusCode(401);
            var session = new JsonObject();
            if (state.PbxVersion is { } version) session["version"] = version;
            return Results.Json(session);
        });

        // ---- user settings (as used by the PBX's user portal, modules/api.js) ----
        app.MapGet("/rest/domain/{domain}/account/{ext}/user_settings", (HttpContext ctx, string domain, string ext) =>
        {
            state.Log("GET", ctx.Request.Path, null);
            if (!state.UserSettingsEnabled) return Results.NotFound();
            if (!Authorized(ctx, state, domain, ext)) return Results.StatusCode(401);
            var settings = new JsonObject();
            foreach (var (name, value) in state.UserSettings(domain, ext)) settings[name] = new JsonObject { ["value"] = value };
            settings["domain.appremotedial"] = new JsonObject { ["value"] = "" };
            return Results.Json(new JsonObject { ["settings"] = settings });
        });

        app.MapPost("/rest/domain/{domain}/account/{ext}/user_settings", async (HttpContext ctx, string domain, string ext) =>
        {
            var body = await ReadJson(ctx);
            state.Log("POST", ctx.Request.Path, body?.ToJsonString());
            if (!state.UserSettingsEnabled) return Results.NotFound();
            if (!Authorized(ctx, state, domain, ext)) return Results.StatusCode(401);
            if (body?["table"]?.GetValue<string>() != "users" || body["settings"] is not JsonArray list) return Results.BadRequest();
            foreach (var item in list)
                if (item?["name"]?.GetValue<string>() is { } name && item["value"]?.GetValue<string>() is { } value)
                    state.SetUserSetting(domain, ext, name, value);
            return Results.Json(true);
        });

        // ---- calls (documented: click2dial) ----
        app.MapGet("/rest/user/{undn}/calls", (HttpContext ctx, string undn) =>
        {
            state.Log("GET", ctx.Request.Path, null);
            if (!TrySplit(undn, out var ext, out var domain)) return Results.NotFound();
            if (!Authorized(ctx, state, domain, ext)) return Results.StatusCode(401);
            return Results.Text(state.CallsJson(domain, ext).ToJsonString(), "application/json");
        });

        app.MapPost("/rest/user/{undn}/calls", async (HttpContext ctx, string undn) =>
        {
            var body = await ReadJson(ctx);
            state.Log("POST", ctx.Request.Path, body?.ToJsonString());
            if (!TrySplit(undn, out var ext, out var domain)) return Results.NotFound();
            if (!Authorized(ctx, state, domain, ext)) return Results.StatusCode(401);
            if (body?["remote-dial"]?.GetValue<string>() is { } number)
            {
                if (state.FailNextDialStatus is { } status)
                {
                    state.FailNextDialStatus = null;
                    return Results.StatusCode(status);
                }
                state.Dial(domain, ext, number);
                return Results.Json(new JsonObject()); // ASSUMPTION: response body not documented
            }
            // 70.x ids look like "12x@pbx"
            static int? IdOf(JsonNode node) => node.GetValueKind() == JsonValueKind.Number ? node.GetValue<int>()
                : int.TryParse(new string(node.GetValue<string>().TakeWhile(char.IsAsciiDigit).ToArray()), out var parsed) ? parsed : null;
            // "hangup" documented; "reject" and "remote-answer" as sent by the user portal (modules/api.js).
            if (body?["reject"] is not null && state.RejectUnsupported) return Results.BadRequest(); // older PBX
            if (body?["reject"] is not null && state.RejectKeepsCall) return Results.Json(new JsonObject()); // still listed for a while
            if ((body?["hangup"] ?? body?["reject"]) is { } idNode)
                return IdOf(idNode) is { } hangupId && state.Hangup(hangupId) ? Results.Json(new JsonObject()) : Results.NotFound();
            if (body?["remote-answer"] is { } answerNode)
            {
                if (state.RemoteAnswerFails) return Results.StatusCode(400);
                return IdOf(answerNode) is { } answerId && state.SetState(answerId, "connected") ? Results.Json(new JsonObject()) : Results.NotFound();
            }
            return Results.BadRequest();
        });

        // ---- websocket (documented) ----
        app.Map("/websocket", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest || !state.WebSocketEnabled)
            {
                ctx.Response.StatusCode = 404;
                return;
            }
            var domain = ctx.Request.Query["domain"].ToString();
            var user = ctx.Request.Query["user"].ToString();
            var session = state.Session(ctx.Request.Cookies["session"]);
            if (session is null || session.Value.Domain != domain || session.Value.Extension != user)
            {
                ctx.Response.StatusCode = 401;
                return;
            }
            using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
            var (channel, abort) = state.RegisterSocket(domain, user);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(abort.Token, ctx.RequestAborted);
            try
            {
                var sender = Task.Run(async () =>
                {
                    await foreach (var msg in channel.Reader.ReadAllAsync(linked.Token))
                        await socket.SendAsync(Encoding.UTF8.GetBytes(msg), WebSocketMessageType.Text, true, linked.Token);
                });
                var buffer = new byte[8192];
                while (!linked.IsCancellationRequested)
                {
                    var result = await socket.ReceiveAsync(buffer, linked.Token);
                    if (result.MessageType == WebSocketMessageType.Close) break;
                    var text = Encoding.UTF8.GetString(buffer, 0, result.Count);
                    if (text.Contains("\"own-calls\"") && text.Contains("\"subscribe\":true"))
                        if (!state.Vodia70Mode) channel.Writer.TryWrite(state.CallStateMessage(domain, user)); // 70.x sends no call-state
                }
                await sender.WaitAsync(TimeSpan.FromSeconds(1)).ContinueWith(_ => { }, TaskScheduler.Default);
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
            {
                // dropped by test or client
            }
            finally
            {
                state.UnregisterSocket(channel);
                if (abort.IsCancellationRequested) socket.Abort();
                abort.Dispose();
            }
        });

        // ---- test control (mock only) ----
        app.MapPost("/_mock/incoming", async (HttpContext ctx) =>
        {
            var b = await ReadJson(ctx);
            var id = state.AddIncoming(b!["domain"]!.GetValue<string>(), b["extension"]!.GetValue<string>(), b["from"]!.GetValue<string>(), b["name"]?.GetValue<string>());
            return Results.Json(new { id });
        });
        app.MapPost("/_mock/calls/{id:int}/state/{value}", (int id, string value) => state.SetState(id, value) ? Results.Ok() : Results.NotFound());
        app.MapPost("/_mock/calls/{id:int}/end", (int id) => state.Hangup(id) ? Results.Ok() : Results.NotFound());
        app.MapPost("/_mock/drop-websockets", () => { state.DropWebSockets(); return Results.Ok(); });
        app.MapPost("/_mock/restart", () => { state.Restart(); return Results.Ok(); });
        app.MapGet("/_mock/calls", () => Results.Json(state.Calls.Select(c => c.ToJson(false)).ToList()));
    }

    private static IResult SessionResult(HttpContext ctx, MockPbxState state, string session)
    {
        if (!state.SessionInBodyOnly)
            ctx.Response.Headers.Append("Set-Cookie", $"session={session}; Path=/; SameSite=Strict; HttpOnly{(ctx.Request.IsHttps ? "; Secure" : "")}");
        return Results.Json(session);
    }

    private static bool Authorized(HttpContext ctx, MockPbxState state, string? domain, string? ext)
    {
        if (state.CheckAdminBasic(ctx.Request.Headers.Authorization)) return true;
        var s = state.Session(ctx.Request.Cookies["session"]);
        if (s is null) return false;
        return domain is null || (s.Value.Domain == domain && (s.Value.Extension is null || s.Value.Extension == ext));
    }

    private static bool TrySplit(string undn, out string ext, out string domain)
    {
        var decoded = Uri.UnescapeDataString(undn);
        var at = decoded.IndexOf('@');
        ext = at > 0 ? decoded[..at] : "";
        domain = at > 0 ? decoded[(at + 1)..] : "";
        return at > 0;
    }

    private static async Task<JsonNode?> ReadJson(HttpContext ctx)
    {
        try
        {
            return await JsonNode.ParseAsync(ctx.Request.Body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        State.DropWebSockets();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
