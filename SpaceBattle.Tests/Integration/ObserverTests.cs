using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using SpaceBattle.Lib;
using SpaceBattle.Server;
using Duel = SpaceBattle.Tests.GameChannelTests.Duel;

namespace SpaceBattle.Tests;

public sealed class ObserverTests
{
    internal sealed class Viewer : IDisposable
    {
        private readonly Process _process;
        private readonly string _token;
        private readonly Task<string> _errors;
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));

        internal Viewer(ServerHost host, Duel duel, string mode, long? seen = null)
            : this(Assert.IsType<WebSocketGameEndpoint>(host.Game).Address, duel.Game, duel.A.AccessToken, mode, seen) { }

        internal Viewer(Uri address, Guid game, string token, string mode, long? seen = null)
        {
            var path = Path.Combine(AppContext.BaseDirectory, "observer-path.txt");
            Assert.True(File.Exists(path), "The observer executable has not been built.");
            _token = token;
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { File.ReadAllText(path).Trim(), mode, address.AbsoluteUri, game.ToString() }
            };
            if (seen.HasValue) start.ArgumentList.Add(seen.ToString()!);
            _process = Process.Start(start)!;
            _errors = _process.StandardError.ReadToEndAsync();
            _process.StandardInput.WriteLine(_token);
            _process.StandardInput.Close();
        }

        internal async Task<string> Read()
        {
            var line = await _process.StandardOutput.ReadLineAsync(_stop.Token);
            if (line is null) throw new InvalidOperationException(await _errors);
            Assert.DoesNotContain(_token, line);
            return line;
        }

        internal async Task Finished()
        {
            await _process.WaitForExitAsync(_stop.Token);
            Assert.Empty(await _errors);
            Assert.Equal(0, _process.ExitCode);
            Assert.Null(await _process.StandardOutput.ReadLineAsync(_stop.Token));
        }

        public void Dispose()
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            _process.Dispose();
            _stop.Dispose();
        }
    }

    internal static async Task<JsonElement> ReadBrowser(ClientWebSocket socket, CancellationToken stop)
    {
        var buffer = new byte[32768];
        var message = await socket.ReceiveAsync(buffer.AsMemory(), stop);
        Assert.Equal(WebSocketMessageType.Text, message.MessageType);
        Assert.True(message.EndOfMessage);
        return JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, message.Count));
    }

    [Fact]
    public async Task ConsoleBrowserAndIndependentSubscriberObserveTheSameDuel()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var host = await ServerHost.StartAsync();
        var duel = new Duel(host);
        using var console = new Viewer(host, duel, "console");
        using var web = new Viewer(host, duel, "browser");
        var page = new Uri(await web.Read());
        Assert.True(page.IsLoopback);
        using var http = new HttpClient();
        var html = await http.GetStringAsync(page, limit.Token);
        Assert.DoesNotContain(duel.A.AccessToken, html);
        Assert.Contains("WebSocket", html);
        var origin = page.GetLeftPart(UriPartial.Authority);
        var stream = new UriBuilder(new Uri(page, "stream")) { Scheme = "ws" }.Uri;
        using var browser = new ClientWebSocket();
        browser.Options.SetRequestHeader("Origin", origin);
        await browser.ConnectAsync(stream, limit.Token);
        using var third = new GameClient(duel.Game, duel.B.AccessToken);
        await third.Connect(host, "observer");

        for (var tick = 0; tick <= 5; tick++)
        {
            if (tick == 1) host.Advance(duel.Game, new LocalOrder(duel.A.PlayerId, "Fire", duel.Ship));
            if (tick > 1) host.Advance(duel.Game);
            var expected = await third.Public(tick);
            var line = await console.Read();
            Assert.Contains($"game={duel.Game} tick={tick} ", line);
            Assert.Contains($"hits={(tick == 5 ? 1 : 0)} ", line);
            var actual = await ReadBrowser(browser, limit.Token);
            Assert.DoesNotContain(duel.A.AccessToken, actual.GetRawText());
            Assert.Equal(duel.Game, actual.GetProperty("gameId").GetGuid());
            Assert.Equal(tick, actual.GetProperty("number").GetInt64());
            Assert.Equal(expected.GetProperty("objects").GetRawText(), actual.GetProperty("objects").GetRawText());
            Assert.Equal(expected.GetProperty("hits").GetRawText(), actual.GetProperty("hits").GetRawText());
            if (tick != 5) continue;
            Assert.Single(actual.GetProperty("hits").EnumerateArray());
            Assert.Equal(duel.A.PlayerId, actual.GetProperty("outcome").GetProperty("winner").GetString());
            Assert.Contains($"winner={duel.A.PlayerId}", line);
            Assert.Contains(duel.Target.ToString(), line);
        }
        await console.Finished();
        using var late = new Viewer(host, duel, "console", 1);
        Assert.Contains($"tick=5 hits=1 winner={duel.A.PlayerId}", await late.Read());
        await late.Finished();
        using var refresh = new ClientWebSocket();
        refresh.Options.SetRequestHeader("Origin", origin);
        await refresh.ConnectAsync(new Uri(stream, "?lastSeen=5"), limit.Token);
        var restored = await ReadBrowser(refresh, limit.Token);
        Assert.Equal(5, restored.GetProperty("number").GetInt64());
        Assert.Single(restored.GetProperty("hits").EnumerateArray());
        Assert.Equal(duel.A.PlayerId, restored.GetProperty("outcome").GetProperty("winner").GetString());
    }

    [Fact]
    public async Task BrowserBridgeRejectsForeignOriginsRoleChangesAndInvalidVersions()
    {
        await using var host = await ServerHost.StartAsync();
        var duel = new Duel(host);
        using var web = new Viewer(host, duel, "browser");
        var page = new Uri(await web.Read());
        var origin = page.GetLeftPart(UriPartial.Authority);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task Reject(string from, string query, HttpStatusCode expected)
        {
            using var socket = new ClientWebSocket();
            socket.Options.CollectHttpResponseDetails = true;
            socket.Options.SetRequestHeader("Origin", from);
            var url = new UriBuilder(new Uri(page, "stream")) { Scheme = "ws", Query = query }.Uri;
            await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(url, limit.Token));
            Assert.Equal(expected, socket.HttpStatusCode);
        }
        await Reject("http://127.0.0.1:1", "", HttpStatusCode.Forbidden);
        await Reject(origin, "role=agent", HttpStatusCode.BadRequest);
        await Reject(origin, "lastSeen=-1", HttpStatusCode.BadRequest);
        await Reject(origin, "lastSeen=1&lastSeen=2", HttpStatusCode.BadRequest);
        Assert.Equal(1, host.Advance(duel.Game).Number);
    }

    [Fact]
    public async Task ReconnectSendsLastDisplayedTickAndDoesNotCountAReplayedHit()
    {
        var gameId = Guid.NewGuid();
        var projectile = Guid.NewGuid();
        var target = Guid.NewGuid();
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.Services.AddRouting();
        builder.WebHost.UseKestrel(server => server.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.UseWebSockets();
        var requests = new System.Collections.Concurrent.ConcurrentQueue<string>();
        app.Run(async context =>
        {
            var first = requests.IsEmpty;
            requests.Enqueue(context.Request.Path + context.Request.QueryString);
            using var peer = await context.WebSockets.AcceptWebSocketAsync();
            async Task Publish(long step, bool hit, bool isFinished)
            {
                var hits = hit ? new[] { new { gameId, tick = step, index = 0, projectile, target } } : [];
                var outcome = new { isFinished, status = isFinished ? "draw" : "inProgress" };
                var battle = new { gameId, number = step, objects = new { }, hits, outcome };
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, type = "state", gameId, step, battle });
                await peer.SendAsync(bytes.AsMemory(0, 7), WebSocketMessageType.Text, false, context.RequestAborted);
                await peer.SendAsync(bytes.AsMemory(7), WebSocketMessageType.Text, true, context.RequestAborted);
            }
            if (first) await Publish(3, false, false);
            await Publish(4, true, false);
            if (first)
                await peer.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, context.RequestAborted);
            else
            {
                await Publish(4, true, false);
                await Publish(7, false, true);
            }
        });
        await app.StartAsync();
        var address = new UriBuilder(app.Urls.Single()) { Scheme = "ws" }.Uri;
        using var console = new Viewer(address, gameId, "sample", "console");
        Assert.Contains("tick=3 hits=0", await console.Read());
        Assert.Contains("tick=4 hits=1", await console.Read());
        Assert.Contains("tick=7 hits=1 draw", await console.Read());
        await console.Finished();
        var path = $"/games/{gameId}?role=observer";
        Assert.Equal([path, path + "&lastSeen=4"], requests.ToArray());
    }

    [Fact]
    public async Task SlowObserverAloneIsDetachedAndCanRecoverTheFinalSnapshot()
    {
        await using var host = await ServerHost.StartAsync(channel: new(capacity: 2));
        var duel = new Duel(host);
        using var slow = duel.Exchange.Subscribe(duel.A, duel.Game, GameRole.Observer);
        using var fast = duel.Exchange.Subscribe(duel.B, duel.Game, GameRole.Observer);
        for (var tick = 0; tick <= 5; tick++)
        {
            if (tick == 1) host.Advance(duel.Game, new LocalOrder(duel.A.PlayerId, "Fire", duel.Ship));
            if (tick > 1) host.Advance(duel.Game);
            Assert.True(fast.Messages.TryRead(out var state));
            Assert.Equal(tick, state.Step);
            Assert.Equal(tick >= 2, slow.Disconnected.IsCancellationRequested);
            Assert.False(fast.Disconnected.IsCancellationRequested);
        }
        using var resumed = duel.Exchange.Subscribe(duel.A, duel.Game, GameRole.Observer, lastSeen: 0);
        Assert.True(resumed.Messages.TryRead(out var final));
        Assert.Equal(5, final.Step);
        Assert.Single(final.Battle!.Hits);
        Assert.Equal(duel.A.PlayerId, final.Battle.Outcome.Winner);
        Assert.Null(final.Ships);
        Assert.Null(final.Receipt);
        Assert.False(resumed.Messages.TryRead(out _));
    }
}
