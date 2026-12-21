using System.Security.Cryptography;
using SpaceBattle.Lib;

namespace SpaceBattle.Server;

public sealed class PlayerSession
{
    internal PlayerSession(string playerId) => PlayerId = playerId;
    public string PlayerId { get; }
    public string AccessToken { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
}

public interface ISessionAccess
{
    PlayerSession Authenticate(string accessToken);
}

public interface IParticipationApi : ISessionAccess
{
    string Register(string login, string password);
    PlayerSession Login(string login, string password);
    IParticipant For(PlayerSession session);
}

public interface IGameExchange : ISessionAccess
{
    string RequirePlayer(PlayerSession session);
    IGameSubscription Subscribe(PlayerSession session, Guid gameId, GameRole role, long? lastSeen = null);
}

internal sealed class HostSessions
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (PlayerSession Session, PlayerContext Context)> _players = [];
    private bool _closed;
    private readonly LocalParticipation _service;
    private readonly GameChannelOptions _channel;
    private GameOwners _owners = null!;
    internal void Start(GameOwners owners)
    {
        _owners = owners;
        owners.Configure(_channel, Counters);
    }
    internal void CheckCaller() => _owners.CheckCaller();

    // Called inside the participation transaction that confirms the last seat.
    internal void Assign(LocalParticipation service, Guid proposal) => _owners.Assign(service, proposal);
    internal ChannelCounters Counters { get; } = new();

    internal HostSessions(GameChannelOptions channel)
    {
        _channel = channel;
        _service = new LocalParticipation(() =>
        {
            Ioc.Resolve<App.ICommand>("IoC.Register", "Step.Clock", (object[] _) => channel.Clock).Execute();
            StartingFleets.Register(assignment =>
            {
                LocalGames.LimitCommands(channel.CommandCapacity, Counters.Commands);
                Ioc.Resolve<App.ICommand>("IoC.Register", "Step.Projection", (object[] args) =>
                {
                    var projection = StepProjection.Capture(assignment, (TickResult)args[1],
                        (IReadOnlyList<StepAnswer>)args[2]);
                    Counters.Published(projection);
                    return projection;
                }).Execute();
                StartingFleets.Configure(assignment);
            });
        });
    }

    internal IParticipationApi Participation => new ParticipationApi(this);
    internal IGameExchange Game => new GameExchange(this);

    internal T Use<T>(Func<LocalParticipation, T> action)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            return action(_service);
        }
    }

    private (PlayerSession Session, PlayerContext Context) Find(string token) =>
        _players.TryGetValue(token, out var entry)
            ? entry : throw new UnauthorizedAccessException("Unknown session for this host.");

    internal T UsePlayer<T>(PlayerSession session, Func<LocalParticipation, PlayerContext, T> action) =>
        Use(service => action(service, Find(session.AccessToken).Context));

    internal void Signal(Guid gameId, ICommand action)
    {
        ArgumentNullException.ThrowIfNull(action);
        Drive(gameId, [], action);
    }

    internal TickResult Advance(Guid gameId, LocalOrder[] orders) => Drive(gameId, orders, null)!;

    private TickResult? Drive(Guid gameId, LocalOrder[] orders, ICommand? signal)
    {
        CheckCaller();
        var address = Use(_ => _owners[gameId]);
        return address.Drive(_service, orders, signal);
    }

    private IGameSubscription Subscribe(PlayerSession session, Guid id, GameRole role, long? lastSeen)
    {
        CheckCaller();
        var (address, player) = UsePlayer(session, (_, context) => (_owners[id], context));
        return address.Subscribe(_service, player, role, lastSeen, _channel, Counters);
    }

    internal Task CloseAsync()
    {
        lock (_gate)
        {
            _closed = true;
            _players.Clear();
        }
        return _owners?.StopAsync() ?? Task.CompletedTask;
    }

    private sealed class ParticipationApi(HostSessions host) : IParticipationApi
    {
        public PlayerSession Authenticate(string accessToken) => host.Use(_ => host.Find(accessToken).Session);
        public IParticipant For(PlayerSession session) => new Participant(host, session);

        public string Register(string login, string password) =>
            host.Use(service => service.Register(login, password));

        public PlayerSession Login(string login, string password) => host.Use(service =>
        {
            var context = service.Login(login, password);
            var session = new PlayerSession(context.PlayerId);
            host._players.Add(session.AccessToken, (session, context));
            return session;
        });
    }

    private sealed class GameExchange(HostSessions host) : IGameExchange
    {
        public PlayerSession Authenticate(string accessToken) => host.Use(_ => host.Find(accessToken).Session);
        public string RequirePlayer(PlayerSession session) =>
            host.UsePlayer(session, (service, player) => service.RequirePlayer(player));
        public IGameSubscription Subscribe(PlayerSession session, Guid gameId, GameRole role, long? lastSeen = null) =>
            host.Subscribe(session, gameId, role, lastSeen);
    }
}
