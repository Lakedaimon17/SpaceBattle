using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using SpaceBattle.Lib;
using SpaceBattle.Server;
using static System.Net.HttpStatusCode;
using static SpaceBattle.Tests.ParticipationHttp;

namespace SpaceBattle.Tests;

internal static class ParticipationHttp
{
    internal static HttpClient Client(ServerHost host) => new()
    {
        BaseAddress = Assert.IsType<HttpParticipationEndpoint>(host.Participation).Address,
        Timeout = TimeSpan.FromSeconds(15)
    };

    private static async Task<JsonElement> Send(HttpClient client, HttpMethod method, string path,
        HttpStatusCode expected, object? data = null, string? key = null)
    {
        using var message = new HttpRequestMessage(method, path);
        if (data is not null)
            message.Content = data is string raw ? new StringContent(raw, Encoding.UTF8, "application/json")
                : JsonContent.Create(data);
        if (key is not null) message.Headers.Add("Idempotency-Key", key);
        using var response = await client.SendAsync(message);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{method} {path}: expected {expected}, got {response.StatusCode}");
        if (expected == NoContent)
        {
            Assert.Empty(body);
            return default;
        }
        var result = JsonSerializer.Deserialize<JsonElement>(body);
        if ((int)expected >= 400)
            Assert.Equal("code", Assert.Single(result.EnumerateObject()).Name);
        return result;
    }

    internal static Task<JsonElement> Post(HttpClient client, string path, object? data = null,
        HttpStatusCode expected = NoContent, string? key = null) =>
        Send(client, HttpMethod.Post, path, expected, data, key);

    internal static Task<JsonElement> Get(HttpClient client, string path, HttpStatusCode expected = OK) =>
        Send(client, HttpMethod.Get, path, expected);

    internal static async Task<JsonElement> Enter(HttpClient client, string login, bool register = true)
    {
        var info = new { login, password = "test-pass" };
        string? id = null;
        if (register)
            id = (await Post(client, "/players", info, Created)).GetProperty("playerId").GetString();
        var session = await Post(client, "/sessions", info, OK);
        if (register) Assert.Equal(id, session.GetProperty("playerId").GetString());
        Assert.Equal("Bearer", session.GetProperty("tokenType").GetString());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            session.GetProperty("accessToken").GetString());
        return session;
    }

    internal static object Program(string source = "pass") => new { language = "python", source };
    internal static object Application(Guid version) => new
    {
        programVersionId = version,
        configurations = new[] { new { fleetCount = 2, rules = new[] { new { name = "Victory.LastFleet" } } } }
    };

    internal static async Task<Guid> Upload(HttpClient client, string source = "pass") =>
        (await Post(client, "/programs", Program(source), Created)).GetProperty("id").GetGuid();

    internal static async Task<Guid> Apply(HttpClient client, Guid version) =>
        (await Post(client, "/applications", Application(version), Created)).GetProperty("id").GetGuid();

    internal static async Task<Guid> Propose(HttpClient a, HttpClient b, Guid va, Guid vb)
    {
        await Apply(a, va);
        await Apply(b, vb);
        var proposals = await Get(a, "/proposals");
        return Assert.Single(proposals.EnumerateArray(), p => p.GetProperty("status").GetString() == "pending")
            .GetProperty("id").GetGuid();
    }
}

public sealed class ParticipationHttpTests
{
    [Fact]
    public async Task RegistrationAndLoginMakeIndependentSessionsForOnePlayer()
    {
        await using var host = await ServerHost.StartAsync();
        using var first = Client(host);
        using var next = Client(host);
        var login = await Enter(first, "alice");
        var other = await Enter(next, "alice", false);
        Assert.NotEqual(login.GetProperty("accessToken").GetString(), other.GetProperty("accessToken").GetString());
        Assert.Equal((await Get(first, "/ratings")).GetRawText(), (await Get(next, "/ratings")).GetRawText());
    }

    private static void Finish(ServerHost host, JsonElement assignment)
    {
        var game = assignment.GetProperty("gameId").GetGuid();
        var fleet = assignment.GetProperty("fleet");
        var shooter = fleet.GetProperty("playerId").GetString()!;
        var ship = fleet.GetProperty("shipId").GetGuid();
        var tick = host.Advance(game, new LocalOrder(shooter, "Fire", ship));
        for (var i = 0; i < 4; i++) tick = host.Advance(game);
        Assert.Equal(shooter, tick.Winner);
        Assert.Equal(5, tick.Number);
    }

    [Fact]
    public async Task PrivateAssignmentAndFinalReadsSurviveStopAndNeverReplayTheBattle()
    {
        await using var host = await ServerHost.StartAsync();
        using var a = Client(host);
        using var b = Client(host);
        using var stranger = Client(host);
        var first = await Enter(a, "pilot");
        var second = await Enter(b, "opponent");
        await Enter(stranger, "outsider");
        var va = await Upload(a, "first_version()");
        var vb = await Upload(b);
        var id = await Propose(a, b, va, vb);
        var newer = await Upload(a, "new_version()");
        Assert.Equal(newer, (await Get(a, "/programs/latest")).GetProperty("id").GetGuid());
        Assert.Equal("first_version()", (await Get(a, $"/programs/{va}")).GetProperty("source").GetString());

        var path = $"/proposals/{id}";
        var proposal = await Get(a, path);
        var application = proposal.GetProperty("applicationId").GetGuid();
        Assert.Equal(va, (await Get(a, $"/applications/{application}")).GetProperty("programVersionId").GetGuid());
        await Get(b, $"/applications/{application}", NotFound);
        await Post(b, $"/applications/{application}/withdraw", expected: NotFound);
        await Get(b, $"/programs/{va}", NotFound);
        await Post(b, "/applications", Application(va), NotFound);
        await Get(stranger, path, NotFound);
        await Post(stranger, path + "/confirm", expected: NotFound);
        await Post(stranger, path + "/decline", expected: NotFound);
        Assert.Empty((await Get(stranger, "/proposals")).EnumerateArray());
        await Post(a, path + "/decline", expected: Forbidden, key: "decline");
        await Post(a, path + "/confirm");
        Assert.Equal(JsonValueKind.Null, (await Get(a, path)).GetProperty("assignment").ValueKind);
        await Post(b, path + "/confirm", key: "accept");
        await Post(b, path + "/confirm", key: "accept");
        await Post(b, path + "/confirm", expected: Conflict);
        await Post(a, path + "/decline", expected: Forbidden, key: "decline");
        await Post(a, path + "/decline", expected: Conflict);

        var personal = await Get(a, path);
        var own = personal.GetProperty("assignment");
        var other = (await Get(b, path)).GetProperty("assignment");
        var game = own.GetProperty("gameId").GetGuid();
        Assert.Equal(game, other.GetProperty("gameId").GetGuid());
        Assert.Equal(va, own.GetProperty("fleet").GetProperty("programVersionId").GetGuid());
        Assert.Equal(vb, other.GetProperty("fleet").GetProperty("programVersionId").GetGuid());
        Assert.DoesNotContain(vb.ToString(), personal.GetRawText());
        Assert.DoesNotContain(other.GetProperty("fleet").GetProperty("shipId").GetString()!, personal.GetRawText());
        await Post(a, "/participation/stop");
        var result = $"/games/{game}/result";
        await Get(a, result, NotFound);
        await Post(a, $"/games/{game}/advance", expected: NotFound);
        await Post(a, result, expected: NotFound);
        await Post(a, "/match", expected: NotFound);
        await Post(a, "/assign", expected: NotFound);
        Finish(host, own);
        await Get(stranger, result, NotFound);
        Assert.Empty((await Get(stranger, "/me/history")).EnumerateArray());
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var final = await Get(a, result);
            Assert.Equal(5, final.GetProperty("tickNumber").GetInt32());
            Assert.Equal(first.GetProperty("playerId").GetString(), final.GetProperty("outcome").GetProperty("winner").GetString());
            Assert.DoesNotContain(vb.ToString(), final.GetRawText());
            Assert.Equal(final.GetRawText(), (await Get(b, result)).GetRawText());
            Assert.Equal(final.GetRawText(), Assert.Single((await Get(a, "/me/history")).EnumerateArray()).GetRawText());
            Assert.Equal(1, (await Get(a, "/me/statistics")).GetProperty("wins").GetInt32());
            Assert.Equal(1, (await Get(b, "/me/statistics")).GetProperty("losses").GetInt32());
            var table = await Get(a, "/ratings");
            Assert.Equal(1020, table[0].GetProperty("rating").GetInt32());
            Assert.Equal(980, table[2].GetProperty("rating").GetInt32());
            Assert.Equal(second.GetProperty("playerId").GetString(), table[2].GetProperty("playerId").GetString());
        }
    }

    [Fact]
    public async Task ADeclineUsesTheCurrentRatingAndDoesNotProposeTheSameRosterAgain()
    {
        await using var host = await ServerHost.StartAsync();
        using var a = Client(host);
        using var b = Client(host);
        await Enter(a, "a");
        await Enter(b, "b");
        var va = await Upload(a);
        var vb = await Upload(b);
        for (var i = 0; i < 17; i++)
        {
            var path = $"/proposals/{await Propose(a, b, va, vb)}";
            if (i == 16) await Post(a, path + "/decline", expected: Forbidden);
            await Post(a, path + "/confirm");
            await Post(b, path + "/confirm");
            Finish(host, (await Get(a, path)).GetProperty("assignment"));
        }

        var last = $"/proposals/{await Propose(a, b, va, vb)}";
        await Post(b, last + "/decline", expected: Forbidden);
        await Post(a, last + "/decline");
        Assert.Equal("declined", (await Get(a, last)).GetProperty("status").GetString());
        Assert.Equal(18, (await Get(b, "/proposals")).GetArrayLength());
        Assert.Equal(17, (await Get(a, "/me/statistics")).GetProperty("played").GetInt32());
    }

    [Fact]
    public async Task WithdrawalAndStopReleaseTheOtherPlayerForNewMatches()
    {
        await using var host = await ServerHost.StartAsync();
        using var a = Client(host);
        using var b = Client(host);
        using var c = Client(host);
        await Enter(a, "a");
        await Enter(b, "b");
        await Enter(c, "c");
        var va = await Upload(a);
        var id = await Propose(a, b, va, await Upload(b));
        var application = (await Get(a, $"/proposals/{id}")).GetProperty("applicationId").GetGuid();
        await Apply(c, await Upload(c));
        await Post(a, $"/applications/{application}/withdraw");
        Assert.Equal("cancelled", (await Get(b, $"/proposals/{id}")).GetProperty("status").GetString());
        var remaining = Assert.Single((await Get(c, "/proposals")).EnumerateArray());
        Assert.Equal("pending", remaining.GetProperty("status").GetString());
        await Post(c, "/participation/stop");
        await Apply(a, va);
        Assert.Equal(1, (await Get(c, "/proposals")).GetArrayLength());
        Assert.Equal(3, (await Get(b, "/proposals")).GetArrayLength());
        Assert.Equal("withdrawn", (await Get(a, "/applications"))[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task KeysScopeToThePlayerAcrossSessionsAndSerializeConcurrentSubmissions()
    {
        await using var host = await ServerHost.StartAsync();
        using var a = Client(host);
        using var other = Client(host);
        using var b = Client(host);
        await Enter(a, "a");
        await Enter(other, "a", false);
        await Enter(b, "b");
        var requests = Enumerable.Range(0, 8).Select(i =>
            Post(i % 2 == 0 ? a : other, "/programs", Program(), Created, "upload"));
        var replies = await Task.WhenAll(requests);
        Assert.Single(replies.Select(r => r.GetRawText()).Distinct());
        var version = replies[0].GetProperty("id").GetGuid();
        var conflict = await Post(a, "/programs", Program("other"), Conflict, "upload");
        Assert.Equal("key_conflict", conflict.GetProperty("code").GetString());
        await Post(a, "/participation/stop", expected: Conflict, key: "upload");
        Assert.Equal(1, (await Get(a, "/programs/latest")).GetProperty("number").GetInt32());
        Assert.Equal(1, (await Post(b, "/programs", Program(), Created, "upload")).GetProperty("number").GetInt32());
        var before = await Post(a, "/applications", Application(version), Created, "apply");
        var id = before.GetProperty("id").GetGuid();
        await Post(a, $"/applications/{id}/withdraw");
        var replay = await Post(other, "/applications", Application(version), Created, "apply");
        Assert.Equal(before.GetRawText(), replay.GetRawText());
        Assert.Equal("withdrawn", Assert.Single((await Get(a, "/applications")).EnumerateArray()).GetProperty("status").GetString());
        Assert.Equal(2, (await Post(a, "/programs", Program(), Created)).GetProperty("number").GetInt32());
    }

    [Fact]
    public async Task WebSocketAndHttpUseTheSameBearerAndNeverAcceptAnotherHostsToken()
    {
        await using var host = await ServerHost.StartAsync();
        await using var other = await ServerHost.StartAsync();
        using var a = Client(host);
        using var b = Client(other);
        var session = await Enter(a, "pilot");
        b.DefaultRequestHeaders.Authorization = a.DefaultRequestHeaders.Authorization;
        await Get(b, "/ratings", Unauthorized);
        await Post(b, "/programs", Program(), Unauthorized);
        var token = session.GetProperty("accessToken").GetString()!;
        var endpoint = Assert.IsType<WebSocketGameEndpoint>(host.Game);
        var second = Assert.IsType<WebSocketGameEndpoint>(other.Game);
        Assert.Equal(session.GetProperty("playerId").GetString(), endpoint.Exchange.Authenticate(token).PlayerId);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var valid = new ClientWebSocket();
        valid.Options.SetRequestHeader("Authorization", "Bearer " + token);
        await valid.ConnectAsync(endpoint.Address, deadline.Token);
        await valid.CloseAsync(WebSocketCloseStatus.NormalClosure, null, deadline.Token);
        using var missing = new ClientWebSocket();
        missing.Options.CollectHttpResponseDetails = true;
        await Assert.ThrowsAsync<WebSocketException>(() => missing.ConnectAsync(endpoint.Address, deadline.Token));
        Assert.Equal(Unauthorized, missing.HttpStatusCode);
        using var wrong = new ClientWebSocket();
        wrong.Options.CollectHttpResponseDetails = true;
        wrong.Options.SetRequestHeader("Authorization", "Bearer " + token);
        await Assert.ThrowsAsync<WebSocketException>(() => wrong.ConnectAsync(second.Address, deadline.Token));
        Assert.Equal(Unauthorized, wrong.HttpStatusCode);
        await host.StopAsync();
        Assert.Throws<ObjectDisposedException>(() => endpoint.Exchange.Authenticate(token));
    }

    [Fact]
    public async Task MissingOrInvalidCredentialsAndSpoofedIdentitiesNeverChangeState()
    {
        await using var host = await ServerHost.StartAsync();
        using var client = Client(host);
        await Get(client, "/ratings", Unauthorized);
        await Post(client, "/applications", new { }, Unauthorized);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", "other");
        await Get(client, "/me/statistics", Unauthorized);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer");
        await Get(client, "/me/history", Unauthorized);
        await Post(client, "/sessions", new { login = "pilot", password = "wrong" }, Unauthorized);
        await Post(client, "/players", new { login = "  ", password = "secret" }, BadRequest);
        await Post(client, "/players", expected: BadRequest);
        await Post(client, "/sessions", "null", BadRequest);
        await Enter(client, "pilot");
        await Post(client, "/players", new { login = "pilot", password = "test-pass" }, Conflict);
        await Post(client, "/sessions", new { login = "pilot", password = "wrong" }, Unauthorized);
        await Get(client, "/programs/latest", NotFound);
        await Get(client, "/programs/oops", BadRequest);
        await Post(client, "/programs", new { language = "invalid", source = "text" }, BadRequest);
        await Post(client, "/programs", new { language = "python", source = "pass", playerId = "other" }, BadRequest);
        await Post(client, "/programs", "{", BadRequest);
        await Post(client, "/participation/stop", new { playerId = "other" }, BadRequest);
        using var response = await client.PostAsync("/programs", new StringContent("text"));
        Assert.Equal(BadRequest, response.StatusCode);
        await Get(client, "/programs/latest", NotFound);
        var id = await Upload(client);
        await Post(client, "/applications", new { programVersionId = id, configurations = new object?[] { null } }, BadRequest);
        await Post(client, "/applications", new
        {
            programVersionId = id,
            configurations = new[] { new { fleetCount = 2, rules = new object?[] { null } } }
        }, BadRequest);
        Assert.Empty((await Get(client, "/applications")).EnumerateArray());
    }

    [Fact]
    public async Task UnknownRulesAndMalformedKeysAreRejectedBeforeCreatingAnApplication()
    {
        await using var host = await ServerHost.StartAsync();
        using var a = Client(host);
        using var b = Client(host);
        await Enter(a, "a");
        await Enter(b, "b");
        var first = await Upload(a);
        var second = await Upload(b);
        object Tankers(Guid version, string amount) => new
        {
            programVersionId = version,
            configurations = new[] { new
            {
                fleetCount = 2,
                rules = new object[]
                {
                    new { name = "Victory.LastFleet" },
                    new { name = "Refueling", parameters = new Dictionary<string, string>
                        { ["MaxDistance"] = "3", ["Capacity"] = "8", ["MaxAmount"] = amount } }
                }
            } }
        };
        await Post(a, "/applications", new { configurations = Array.Empty<object>() }, BadRequest);
        await Post(a, "/applications", Tankers(first, "0"), BadRequest);
        await Post(a, "/applications", new
        {
            programVersionId = first,
            configurations = new[] { new { fleetCount = 2, rules = new[] { new { name = "Victory.Unknown" } } } }
        }, BadRequest);
        await Post(a, "/applications", Tankers(first, "2"), BadRequest, " ");
        using var message = new HttpRequestMessage(HttpMethod.Post, "/applications")
        {
            Content = JsonContent.Create(Tankers(first, "2"))
        };
        message.Headers.Add("Idempotency-Key", new[] { "one", "two" });
        using var response = await a.SendAsync(message);
        Assert.Equal(BadRequest, response.StatusCode);
        Assert.Empty((await Get(a, "/applications")).EnumerateArray());
        var application = await Post(a, "/applications", Tankers(first, "02"), Created);
        Assert.Contains("\"MaxAmount\":\"2\"", application.GetRawText());
        await Post(b, "/applications", Tankers(second, "2"), Created);
        var proposal = Assert.Single((await Get(b, "/proposals")).EnumerateArray());
        var path = "/proposals/" + proposal.GetProperty("id").GetString();
        await Post(a, path + "/confirm");
        await Post(b, path + "/confirm");
        var fleet = (await Get(a, path)).GetProperty("assignment").GetProperty("fleet");
        Assert.NotEqual(fleet.GetProperty("shipId").GetGuid(), fleet.GetProperty("tankerId").GetGuid());
    }

    [Fact]
    public async Task AssignedHttpPlayersFinishTheControlDuelThroughWebSocketsAndReadOneResult()
    {
        await using var host = await ServerHost.StartAsync();
        using var a = Client(host);
        using var b = Client(host);
        using var third = Client(host);
        var pilot = await Enter(a, "pilot");
        var opponent = await Enter(b, "opponent");
        var watcher = await Enter(third, "observer");
        var proposal = await Propose(a, b, await Upload(a), await Upload(b));
        var path = $"/proposals/{proposal}";
        await Post(a, path + "/confirm");
        await Post(b, path + "/confirm");
        var assignment = (await Get(a, path)).GetProperty("assignment");
        var game = assignment.GetProperty("gameId").GetGuid();
        var ship = assignment.GetProperty("fleet").GetProperty("shipId").GetGuid();
        var target = (await Get(b, path)).GetProperty("assignment").GetProperty("fleet").GetProperty("shipId").GetGuid();

        using var left = new GameClient(game, pilot.GetProperty("accessToken").GetString()!);
        using var right = new GameClient(game, opponent.GetProperty("accessToken").GetString()!);
        using var observer = new GameClient(game, watcher.GetProperty("accessToken").GetString()!);
        await observer.Connect(host, "observer");
        await Task.WhenAll(left.Connect(host), right.Connect(host));
        for (var step = 0; step < 5; step++)
        {
            var visible = await observer.Public(step);
            Assert.Empty(visible.GetProperty("hits").EnumerateArray());
            foreach (var client in new[] { left, right })
            {
                var state = await client.State(step, client == left ? ship : target);
                Assert.Equal(visible.GetRawText(), state.GetProperty("battle").GetRawText());
                await client.Read("request", step);
            }
            await Task.WhenAll(step == 0 ? left.Order(0, "Fire", ship) : left.Skip(step), right.Skip(step));
            await left.Read("receipt", step);
            await right.Read("receipt", step);
        }
        var final = await observer.Public(5);
        var hit = Assert.Single(final.GetProperty("hits").EnumerateArray());
        Assert.Equal(target, hit.GetProperty("target").GetGuid());
        Assert.Equal(pilot.GetProperty("playerId").GetString(), final.GetProperty("outcome").GetProperty("winner").GetString());
        foreach (var client in new[] { left, right })
        {
            var frame = await client.Read("state", 5);
            Assert.Equal(final.GetRawText(), frame.GetProperty("battle").GetRawText());
            await client.Skip(5);
            await client.Error(5, "closed");
        }
        using var again = new GameClient(game, pilot.GetProperty("accessToken").GetString()!);
        await again.Connect(host);
        Assert.Equal(final.GetRawText(), (await again.State(5, ship)).GetProperty("battle").GetRawText());
        await again.Skip(5);
        await again.Error(5, "closed");
        var result = await Get(a, $"/games/{game}/result");
        Assert.Equal(5, result.GetProperty("tickNumber").GetInt32());
        Assert.Equal(final.GetProperty("outcome").GetRawText(), result.GetProperty("outcome").GetRawText());
        await Get(third, $"/games/{game}/result", NotFound);
        Assert.Single((await Get(b, "/me/history")).EnumerateArray());
        Assert.Equal(1020, (await Get(a, "/ratings"))[0].GetProperty("rating").GetInt32());
    }
}
