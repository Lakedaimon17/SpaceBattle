using SpaceBattle.Lib;

namespace SpaceBattle.Server;

public sealed class ServerHost : IAsyncDisposable
{
    private readonly Lazy<Task> _shutdown;
    private readonly HostSessions _sessions;

    public IGameEndpoint Game { get; }
    public IParticipationEndpoint Participation { get; }
    public ChannelTraffic Traffic => _sessions.Counters.Snapshot;

    private ServerHost(IGameEndpoint game, IParticipationEndpoint participation, Lifetime lifetime)
    {
        _sessions = lifetime.Sessions;
        Game = game;
        Participation = participation;
        _shutdown = new Lazy<Task>(() => lifetime.ShutdownAsync());
    }

    public static async Task<ServerHost> StartAsync(Action? configure = null, GameChannelOptions? channel = null)
    {
        var defaults = GameScopes.CreateCatalog();
        using (GameScopes.Enter(defaults))
        {
            Endpoints.RegisterDefaults();
            Scheduling.RegisterDefaults();
        }

        var scope = GameScopes.Create(defaults);
        var lifetime = new Lifetime(scope, channel ?? new GameChannelOptions());
        try
        {
            IGameEndpoint game;
            IParticipationEndpoint participation;
            using (GameScopes.Enter(scope))
            {
                configure?.Invoke();
                lifetime.Sessions.Start(Ioc.Resolve<GameOwners>(Scheduling.Routes));
                game = lifetime.Resolve<IGameEndpoint>(Endpoints.Game, lifetime.Sessions.Game);
                participation = lifetime.Resolve<IParticipationEndpoint>(
                    Endpoints.Participation, lifetime.Sessions.Participation);
            }

            await lifetime.Invoke(game.StartAsync);
            await lifetime.Invoke(participation.StartAsync);
            return new ServerHost(game, participation, lifetime);
        }
        catch (Exception error)
        {
            await lifetime.ShutdownAsync(error);
            throw;
        }
    }

    // Trusted host driver. Neither endpoint receives this capability.
    public TickResult Advance(Guid gameId, params LocalOrder[] orders) =>
        _sessions.Advance(gameId, orders);

    public void Signal(Guid gameId, ICommand action) => _sessions.Signal(gameId, action);

    public Task StopAsync()
    {
        _sessions.CheckCaller();
        return _shutdown.Value;
    }
    public ValueTask DisposeAsync() => new(StopAsync());

    private sealed class Lifetime(object scope, GameChannelOptions channel)
    {
        private readonly Stack<IEndpoint> _owned = new();
        internal HostSessions Sessions { get; } = new(channel);

        internal T Resolve<T>(string key, object input) where T : class, IEndpoint
        {
            var endpoint = Ioc.Resolve<T>(key, input)
                ?? throw new InvalidOperationException($"The factory for {key} returned null.");
            _owned.Push(endpoint);
            return endpoint;
        }

        // The DLL stores the current scope per thread. Restore it before awaiting the result.
        internal T Invoke<T>(Func<T> operation)
        {
            using var entered = GameScopes.Enter(scope);
            return operation();
        }

        internal async Task ShutdownAsync(Exception? startupError = null)
        {
            await Sessions.CloseAsync().ConfigureAwait(false);
            var failures = new List<Exception>();
            while (_owned.TryPop(out var endpoint))
            {
                try { await Invoke(endpoint.DisposeAsync); }
                catch (Exception error) { failures.Add(error); }
            }

            if (failures.Count == 0) return;
            if (startupError is not null) failures.Insert(0, startupError);
            throw new AggregateException(failures);
        }
    }
}
