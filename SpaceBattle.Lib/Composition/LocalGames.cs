using SpaceBattle.Lib.Command;

namespace SpaceBattle.Lib;

public sealed class LocalGames
{
    private readonly object _common;
    private readonly Dictionary<Guid, object> _games = new();

    public LocalGames(Action? configureCommon = null)
    {
        var defaults = GameScopes.CreateCatalog();
        using (GameScopes.Enter(defaults))
        {
            LocalGameComposition.RegisterCommon();
        }

        _common = GameScopes.Create(defaults);
        using var entered = GameScopes.Enter(_common);
        configureCommon?.Invoke();
    }

    public void Create(Guid gameId, Action? configureGame = null)
    {
        if (_games.ContainsKey(gameId))
            throw new ArgumentException($"Game {gameId} is already active.", nameof(gameId));

        var scope = GameScopes.Create(_common);
        using var entered = GameScopes.Enter(scope);
        LocalGameComposition.RegisterGameState();
        try
        {
            configureGame?.Invoke();
            MacroSpecifications.Freeze();
            Ioc.Resolve<BattleTick>("Battle.Tick").Initialize();
            _games.Add(gameId, scope);
        }
        catch
        {
            CloseCurrentGame();
            throw;
        }
    }

    public void Execute(Guid gameId, string participant, string action, Guid objectId, params object[] parameters)
    {
        using var entered = GameScopes.Enter(_games[gameId]);
        Ioc.Resolve<BattleTick>("Battle.Tick").ExecuteImmediate(
            new LocalOrder(participant, action, objectId, parameters));
    }

    internal static ICommand Build(LocalOrder order) => Ioc.Resolve<ICommand>("Game.Order",
        order.Participant, order.Action, order.ObjectId, order.Parameters);

    public TickResult Advance(Guid gameId, params LocalOrder[] orders) =>
        AdvancePrepared(gameId, () => orders);

    public void Schedule(Guid gameId, ICommand action)
    {
        ArgumentNullException.ThrowIfNull(action);
        using var entered = Enter(gameId);
        Ioc.Resolve<BattleTick>("Battle.Tick").Schedule(action);
    }

    internal IDisposable Enter(Guid gameId) => GameScopes.Enter(_games[gameId]);

    internal TickResult AdvancePrepared(Guid gameId, Func<LocalOrder[]> prepare)
    {
        using var entered = Enter(gameId);
        var orders = prepare();
        var result = Ioc.Resolve<BattleTick>("Battle.Tick").Advance(orders);
        if (result.Outcome.IsFinished)
        {
            var completed = Ioc.Resolve<Action<TickResult>>("Battle.Completed");
            Finish(gameId);
            completed(result);
        }
        return result;
    }

    public TickResult State(Guid gameId)
    {
        using var entered = GameScopes.Enter(_games[gameId]);
        return Ioc.Resolve<BattleTick>("Battle.Tick").Published;
    }

    public void Finish(Guid gameId)
    {
        if (!_games.Remove(gameId, out var scope)) return;
        using var entered = GameScopes.Enter(scope);
        CloseCurrentGame();
    }

    private static void CloseCurrentGame()
    {
        Ioc.Resolve<BattleTick>("Battle.Tick").Close();
        RegisterIoCDependencyGameRegistry.ReleaseAll();
    }
}
