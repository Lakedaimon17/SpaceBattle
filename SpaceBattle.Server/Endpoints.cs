using SpaceBattle.Lib;

namespace SpaceBattle.Server;

public interface IEndpoint : IAsyncDisposable
{
    Task StartAsync();
}

public interface IGameEndpoint : IEndpoint { }
public interface IParticipationEndpoint : IEndpoint { }

public static class Endpoints
{
    internal const string Game = "Endpoint.Game";
    internal const string Participation = "Endpoint.Participation";

    internal static void RegisterDefaults()
    {
        GameCodecs.RegisterJson(new GameReplySchema());
        RegisterGame(exchange => new WebSocketGameEndpoint(exchange));
        RegisterParticipation(api => new HttpParticipationEndpoint(api));
    }

    public static void RegisterGame(Func<IGameExchange, IGameEndpoint> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        Ioc.Resolve<App.ICommand>("IoC.Register", Game,
            (object[] args) => create((IGameExchange)args[0])).Execute();
    }

    public static void RegisterParticipation(Func<IParticipationApi, IParticipationEndpoint> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        Ioc.Resolve<App.ICommand>("IoC.Register", Participation,
            (object[] args) => create((IParticipationApi)args[0])).Execute();
    }
}
