using SpaceBattle.Lib;

public abstract class ScopedTest : IDisposable
{
    private readonly IDisposable _scope = GameScopes.Enter(GameScopes.Create());

    public virtual void Dispose() => _scope.Dispose();
}
