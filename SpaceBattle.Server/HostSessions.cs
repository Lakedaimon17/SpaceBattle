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
    private readonly Dictionary<Guid, GameRoute> _routes = [];
    private readonly Dictionary<Guid, ReceiptJournal> _receipts = [];
    internal ChannelCounters Counters { get; } = new();

    internal HostSessions(GameChannelOptions channel)
    {
        _channel = channel;
        _service = new LocalParticipation(() =>
        {
            Ioc.Resolve<App.ICommand>("IoC.Register", "Step.Clock", (object[] _) => channel.Clock).Execute();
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

    internal void Signal(Guid gameId, ICommand action) => Use(service =>
    {
        service.Games.Schedule(gameId, action);
        if (_routes.TryGetValue(gameId, out var route))
        {
            if (!route.WaitingForReplies) route.AdvanceLocal([]);
        }
        else service.Games.Advance(gameId);
        return true;
    });

    internal TickResult Advance(Guid gameId, LocalOrder[] orders) => Use(service =>
    {
        if (_routes.TryGetValue(gameId, out var route)) return route.AdvanceLocal(orders);
        return service.Games.Advance(gameId, orders);
    });

    private IGameSubscription Subscribe(PlayerSession session, Guid id, GameRole role, long? lastSeen) =>
        UsePlayer(session, (service, player) =>
        {
            ArgumentOutOfRangeException.ThrowIfNegative(lastSeen.GetValueOrDefault(), nameof(lastSeen));
            var agent = role switch
            {
                GameRole.Agent => service.GetAgentState(player, id),
                GameRole.Observer => null,
                _ => throw new ArgumentOutOfRangeException(nameof(role))
            };
            var battle = agent?.Battle ?? service.Observe(id);
            if (!_routes.TryGetValue(id, out var route))
            {
                if (!_receipts.TryGetValue(id, out var journal))
                    _receipts.Add(id, journal = new ReceiptJournal(_channel.ReceiptSteps));
                route = new GameRoute(_gate, service, _channel, id, journal, Counters, () => _routes.Remove(id));
                _routes.Add(id, route);
            }
            return route.Attach(player, battle, agent, lastSeen);
        });

    internal void Close()
    {
        lock (_gate)
        {
            _closed = true;
            foreach (var route in _routes.Values.ToArray()) route.Close();
            _receipts.Clear();
            _players.Clear();
        }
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
