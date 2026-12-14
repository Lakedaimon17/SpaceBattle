namespace SpaceBattle.Lib;

internal static class RequiredDependency
{
    internal static bool IsMissing(Exception error) =>
        (error.Source, error.Message).Equals(("scopes", "The root scope has no a parent scope."));

    public static T Resolve<T>(string key, params object[] args)
    {
        try
        {
            return Ioc.Resolve<T>(key, args);
        }
        // The supplied scopes assembly reports an exhausted parent chain with an untyped exception.
        catch (Exception error) when (IsMissing(error))
        {
            throw new ArgumentException($"Unknown IoC dependency key {key}", error);
        }
    }
}
