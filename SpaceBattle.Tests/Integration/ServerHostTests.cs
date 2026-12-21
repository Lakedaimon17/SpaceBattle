using System.Net;
using System.Net.WebSockets;
using SpaceBattle.Lib;
using SpaceBattle.Server;

namespace SpaceBattle.Tests;

public sealed class ServerHostTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static object Current => Ioc.Resolve<object>("IoC.Scope.Current");

    private static string SignIn(ServerHost host)
    {
        var api = Assert.IsType<HttpParticipationEndpoint>(host.Participation).Api;
        api.Register("pilot", "pass");
        return api.Login("pilot", "pass").AccessToken;
    }

    private static ClientWebSocket Socket(string token)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
        return socket;
    }

    [Fact]
    public async Task DefaultsBindTwoLoopbackListenersAndStopClosesTheOpenSocket()
    {
        await using var host = await ServerHost.StartAsync();
        var game = Assert.IsType<WebSocketGameEndpoint>(host.Game);
        var api = Assert.IsType<HttpParticipationEndpoint>(host.Participation);
        Assert.True(game.Address.IsLoopback);
        Assert.True(api.Address.IsLoopback);
        Assert.NotEqual(game.Address.Port, api.Address.Port);
        using var http = new HttpClient { Timeout = Timeout };
        using var response = await http.GetAsync(api.Address);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        var token = SignIn(host);
        using var socket = Socket(token);
        using var deadline = new CancellationTokenSource(Timeout);
        using var second = Socket(token);
        await Task.WhenAll(socket.ConnectAsync(game.Address, deadline.Token), second.ConnectAsync(game.Address, deadline.Token));
        Assert.Equal(WebSocketState.Open, socket.State);
        Assert.Equal(WebSocketState.Open, second.State);
        await host.StopAsync().WaitAsync(deadline.Token);
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(api.Address));
        using var other = Socket(token);
        await Assert.ThrowsAsync<WebSocketException>(() => other.ConnectAsync(game.Address, deadline.Token));
        foreach (var existing in new[] { socket, second })
            await Assert.ThrowsAsync<WebSocketException>(() =>
                existing.ReceiveAsync(new ArraySegment<byte>(new byte[1]), deadline.Token));
    }

    [Fact]
    public async Task AuthenticatedUpgradeDoesNotAdmitOrdersAndDisconnectDoesNotStopTheListener()
    {
        await using var host = await ServerHost.StartAsync();
        var address = Assert.IsType<WebSocketGameEndpoint>(host.Game).Address;
        using var http = new HttpClient { Timeout = Timeout };
        using var response = await http.GetAsync(new UriBuilder(address) { Scheme = "http" }.Uri);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var deadline = new CancellationTokenSource(Timeout);
        var token = SignIn(host);
        using (var lost = Socket(token))
        {
            await lost.ConnectAsync(address, deadline.Token);
            lost.Abort();
        }
        using var client = Socket(token);
        await client.ConnectAsync(address, deadline.Token);
        await client.SendAsync(new ArraySegment<byte>("{}"u8.ToArray()), WebSocketMessageType.Text, true, deadline.Token);
        var close = await client.ReceiveAsync(new ArraySegment<byte>(new byte[1]), deadline.Token);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, close.CloseStatus);
        using var next = Socket(token);
        await next.ConnectAsync(address, deadline.Token);
        await next.CloseAsync(WebSocketCloseStatus.NormalClosure, null, deadline.Token);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, next.CloseStatus);
    }

    [Fact]
    public async Task TheTwoInputsShareOnlyTheirHostAndStopRevokesItsSessions()
    {
        await using var a = await ServerHost.StartAsync();
        await using var b = await ServerHost.StartAsync();
        var api = Assert.IsType<HttpParticipationEndpoint>(a.Participation).Api;
        var game = Assert.IsType<WebSocketGameEndpoint>(a.Game).Exchange;
        var other = Assert.IsType<WebSocketGameEndpoint>(b.Game).Exchange;
        Assert.False(api is IGameExchange);
        Assert.False(game is IParticipationApi);
        var player = api.Register("player", "pass");
        var first = api.Login("player", "pass");
        var second = api.Login("player", "pass");
        Assert.NotSame(first, second);
        Assert.Equal(player, game.RequirePlayer(first));
        Assert.Equal(player, game.RequirePlayer(second));
        Assert.Throws<UnauthorizedAccessException>(() => other.RequirePlayer(first));
        var another = Assert.IsType<HttpParticipationEndpoint>(b.Participation).Api;
        var otherId = another.Register("player", "pass");
        var session = another.Login("player", "pass");
        await a.StopAsync();
        Assert.Throws<ObjectDisposedException>(() => game.RequirePlayer(first));
        Assert.Throws<ObjectDisposedException>(() => api.Login("player", "pass"));
        Assert.Equal(otherId, other.RequirePlayer(session));
    }

    private sealed class Probe(string name, List<string> log, Action? start = null, Action? dispose = null)
        : IGameEndpoint, IParticipationEndpoint
    {
        public Task StartAsync()
        {
            log.Add("start " + name);
            start?.Invoke();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            log.Add("dispose " + name);
            dispose?.Invoke();
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task BothFactoriesRunOnceBeforeStartAndStopOnlyDisposesOnceInReverseOrder()
    {
        var log = new List<string>();
        var caller = GameScopes.Create();
        Task<ServerHost> pending;
        using (GameScopes.Enter(caller))
        {
            Endpoints.RegisterGame(_ => throw new Exception("Leaked caller registration."));
            pending = ServerHost.StartAsync(() =>
            {
                var scope = Current;
                Assert.NotSame(caller, scope);
                void Check() => Assert.Same(scope, Current);
                Endpoints.RegisterGame(exchange =>
                {
                    Check();
                    Assert.NotNull(exchange);
                    log.Add("create game");
                    return new Probe("game", log, Check, Check);
                });
                Endpoints.RegisterParticipation(api =>
                {
                    Check();
                    Assert.NotNull(api);
                    log.Add("create api");
                    return new Probe("api", log, Check, Check);
                });
            });
            Assert.Same(caller, Current);
        }

        await using var host = await pending;
        Assert.Equal(["create game", "create api", "start game", "start api"], log);
        Task shutdown;
        using (GameScopes.Enter(caller))
        {
            shutdown = host.StopAsync();
            Assert.Same(caller, Current);
        }
        await Task.WhenAll(shutdown, host.StopAsync(), host.DisposeAsync().AsTask());
        Assert.Equal(["create game", "create api", "start game", "start api", "dispose api", "dispose game"], log);
    }

    [Fact]
    public async Task EachAdapterCanBeReplacedAloneAndBothUseTheSameSessionContract()
    {
        IGameExchange? exchange = null;
        IParticipationApi? api = null;
        await using var a = await ServerHost.StartAsync(() => Endpoints.RegisterGame(input =>
        {
            exchange = input;
            return new Probe("game", []);
        }));
        await using var b = await ServerHost.StartAsync(() => Endpoints.RegisterParticipation(input =>
        {
            api = input;
            return new Probe("api", []);
        }));
        Assert.IsType<Probe>(a.Game);
        Assert.IsType<Probe>(b.Participation);
        var participation = Assert.IsType<HttpParticipationEndpoint>(a.Participation).Api;
        var game = Assert.IsType<WebSocketGameEndpoint>(b.Game).Exchange;
        var player = participation.Register("alpha", "pass");
        Assert.Equal(player, exchange!.RequirePlayer(participation.Login("alpha", "pass")));
        var other = api!.Register("beta", "pass");
        Assert.Equal(other, game.RequirePlayer(api.Login("beta", "pass")));
    }

    [Theory]
    [InlineData("configure", "")]
    [InlineData("factory", "dispose game")]
    [InlineData("game", "start game,dispose api,dispose game")]
    [InlineData("api", "start game,start api,dispose api,dispose game")]
    public async Task CreationAndStartFailuresUnwindEveryOwnedResourceAndRestoreTheCaller(string fail, string expected)
    {
        var caller = GameScopes.Create();
        var log = new List<string>();
        var failure = new IOException(fail);
        void FailAt(string point)
        {
            if (fail == point) throw failure;
        }

        Task<ServerHost> pending;
        using (GameScopes.Enter(caller))
        {
            pending = ServerHost.StartAsync(() =>
            {
                FailAt("configure");
                Endpoints.RegisterGame(_ => new Probe("game", log, () => FailAt("game")));
                Endpoints.RegisterParticipation(_ =>
                {
                    FailAt("factory");
                    return new Probe("api", log, () => FailAt("api"));
                });
            });
            Assert.Same(caller, Current);
        }
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => pending));
        Assert.Equal(expected, string.Join(',', log));
    }

    [Fact]
    public async Task FailedSecondStartReleasesTheRealGameListener()
    {
        WebSocketGameEndpoint? game = null;
        var log = new List<string>();
        await Assert.ThrowsAsync<IOException>(() => ServerHost.StartAsync(() =>
        {
            Endpoints.RegisterGame(input => game = new WebSocketGameEndpoint(input));
            Endpoints.RegisterParticipation(_ => new Probe("api", log, () =>
            {
                Assert.True(game!.Address.Port > 0);
                throw new IOException("start");
            }));
        }));
        using var connection = new ClientWebSocket();
        using var deadline = new CancellationTokenSource(Timeout);
        await Assert.ThrowsAsync<WebSocketException>(() => connection.ConnectAsync(game!.Address, deadline.Token));
        Assert.Equal(["start api", "dispose api"], log);
    }

    [Fact]
    public async Task AbsentAdapterDoesNotStartTheFirstOrPreventItsDisposal()
    {
        var log = new List<string>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => ServerHost.StartAsync(() =>
        {
            Endpoints.RegisterGame(_ => new Probe("game", log));
            Endpoints.RegisterParticipation(_ => null!);
        }));
        Assert.Equal(["dispose game"], log);
        Assert.Throws<ArgumentNullException>(() => Endpoints.RegisterGame(null!));
        Assert.Throws<ArgumentNullException>(() => Endpoints.RegisterParticipation(null!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ADisposalErrorStillReleasesTheGameAndPreservesTheOriginalFailure(bool failStart)
    {
        var log = new List<string>();
        var startup = new IOException("startup");
        var cleanup = new IOException("cleanup");
        var pending = ServerHost.StartAsync(() =>
        {
            Endpoints.RegisterGame(_ => new Probe("game", log));
            Endpoints.RegisterParticipation(_ => new Probe("api", log,
                () => { if (failStart) throw startup; }, () => throw cleanup));
        });
        var errors = await Assert.ThrowsAsync<AggregateException>(async () =>
        {
            var host = await pending;
            await host.StopAsync();
        });
        Assert.Equal(failStart ? new[] { startup, cleanup } : new[] { cleanup }, errors.InnerExceptions);
        Assert.Equal(["start game", "start api", "dispose api", "dispose game"], log);
    }

    [Fact]
    public async Task SecondFactoryCanFailBeforeTheDefaultGameListenerEverBinds()
    {
        var failure = new IOException("create");
        WebSocketGameEndpoint? game = null;
        var pending = ServerHost.StartAsync(() =>
        {
            Endpoints.RegisterGame(input => game = new WebSocketGameEndpoint(input));
            Endpoints.RegisterParticipation(_ =>
            {
                Assert.Throws<InvalidOperationException>(() => game!.Address);
                throw failure;
            });
        });
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => pending));
    }

    private sealed class PendingEndpoint(object scope, Task start, Task dispose) : IParticipationEndpoint
    {
        public Task StartAsync()
        {
            Assert.Same(scope, Current);
            return start;
        }

        public ValueTask DisposeAsync()
        {
            Assert.Same(scope, Current);
            return new ValueTask(dispose);
        }
    }

    [Fact]
    public async Task AsyncFailureRestoresTheCallerBeforeAwaitAndWaitsForCleanup()
    {
        var caller = GameScopes.Create();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var log = new List<string>();
        Task<ServerHost> pending;
        using (GameScopes.Enter(caller))
        {
            pending = ServerHost.StartAsync(() =>
            {
                var scope = Current;
                Endpoints.RegisterGame(_ => new Probe("game", log, dispose: () => Assert.Same(scope, Current)));
                Endpoints.RegisterParticipation(_ => new PendingEndpoint(scope, started.Task, disposed.Task));
            });
            Assert.False(pending.IsCompleted);
            Assert.Same(caller, Current);
        }

        var error = new IOException("asynchronous startup");
        started.SetException(error);
        Assert.False(pending.IsCompleted);
        disposed.SetResult();
        Assert.Same(error, await Assert.ThrowsAsync<IOException>(() => pending.WaitAsync(Timeout)));
        Assert.Equal(["start game", "dispose game"], log);
    }
}
