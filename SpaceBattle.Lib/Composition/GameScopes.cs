namespace SpaceBattle.Lib;

public static class GameScopes
{
    static GameScopes() => new App.Scopes.InitCommand().Execute();

    public static object Create() => Ioc.Resolve<object>("IoC.Scope.Create");

    public static object Create(object parent) => Ioc.Resolve<object>("IoC.Scope.Create", parent);

    internal static object CreateCatalog()
    {
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        var restore = Ioc.Resolve<App.ICommand>("IoC.Scope.Current.Set", caller);
        try
        {
            Ioc.Resolve<App.ICommand>("IoC.Scope.Current.Clear").Execute();
            return Create();
        }
        finally { restore.Execute(); }
    }

    public static IDisposable Enter(object scope)
    {
        var previous = Ioc.Resolve<object>("IoC.Scope.Current");
        var restore = Ioc.Resolve<App.ICommand>("IoC.Scope.Current.Set", previous);
        Ioc.Resolve<App.ICommand>("IoC.Scope.Current.Set", scope).Execute();
        return new RestoreScope(restore);
    }

    private sealed class RestoreScope(App.ICommand restore) : IDisposable
    {
        public void Dispose() => restore.Execute();
    }
}
