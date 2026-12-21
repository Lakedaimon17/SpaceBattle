using SpaceBattle.Lib.Interfaces;

namespace SpaceBattle.Lib;

public class RegisterIoCDependencyGameRegistry : ICommand
{
    private const string RepeatPrefix = "repeatable";
    internal interface ILifetimeState { }

    private static string[] LifetimeKeys(IDictionary<string, object> item) =>
        item.Where(pair => pair.Value is ILifetimeState).Select(pair => pair.Key).ToArray();

    internal static void Unbind(IDictionary<string, object> item)
    {
        foreach (var key in LifetimeKeys(item)) item.Remove(key);
        item.Remove(AddObjectToRegistryCommand.Binding);
    }

    private static string[] RepeatKeys(IDictionary<string, object> item) =>
        item.Where(pair => pair.Value is ICommandInjectable && pair.Key.StartsWith(RepeatPrefix, StringComparison.Ordinal))
            .Select(pair => pair.Key).ToArray();

    internal static void StopRepeats(IDictionary<string, object> item)
    {
        foreach (var key in RepeatKeys(item))
            Ioc.Resolve<ICommand>("Actions.Stop", item, key[RepeatPrefix.Length..]).Execute();
    }

    internal static void ReleaseAll()
    {
        var registry = Registry();
        foreach (var item in registry.Values)
        {
            // Teardown revokes membership without executing game rules.
            foreach (var key in RepeatKeys(item)) item.Remove(key);
            Unbind(item);
        }
        registry.Clear();
    }

    internal static Action CaptureRemoval(Guid id)
    {
        var registry = Registry();
        var item = registry[id];
        var state = LifetimeKeys(item).ToDictionary(key => key, key => item[key]);
        var repeats = RepeatKeys(item).Select(key =>
        {
            var shell = item[key];
            var restore = Ioc.Resolve<Action>("Actions.Capture", shell);
            return (key, shell, restore);
        }).ToArray();

        return () =>
        {
            registry[id] = item;
            item[AddObjectToRegistryCommand.Binding] = id;
            foreach (var (key, value) in state) item[key] = value;
            foreach (var (key, shell, restore) in repeats)
            {
                item[key] = shell;
                restore();
            }
        };
    }

    internal static Dictionary<Guid, IDictionary<string, object>> Registry() =>
        Ioc.Resolve<Dictionary<Guid, IDictionary<string, object>>>("Game.Registry");

    public void Execute()
    {
        RegisterStorage();
        RegisterOperations();
    }

    internal static void RegisterStorage()
    {
        var objects = new Dictionary<Guid, IDictionary<string, object>>();
        Ioc.Resolve<App.ICommand>("IoC.Register", "Game.Registry", (object[] _) => objects).Execute();
    }

    internal static void RegisterOperations(Action<Guid, IDictionary<string, object>>? onAdding = null,
        Func<ActionJournal>? journal = null)
    {
        Ioc.Resolve<App.ICommand>("IoC.Register", "Game.Registry.Add",
            (Func<object[], object>)(args =>
            {
                var id = (Guid)args[0];
                var obj = (IDictionary<string, object>)args[1];
                return new AddObjectToRegistryCommand(id, obj, onAdding);
            })
        ).Execute();

        Ioc.Resolve<App.ICommand>("IoC.Register", "Game.Registry.Delete",
            (Func<object[], object>)(args =>
            {
                var id = (Guid)args[0];
                return new DeleteObjectFromRegistryCommand(id, journal?.Invoke());
            })
        ).Execute();

        Ioc.Resolve<App.ICommand>("IoC.Register", "Game.Registry.GetObject",
            (Func<object[], object>)(args =>
            {
                var id = (Guid)args[0];
                var registry = Ioc.Resolve<Dictionary<Guid, IDictionary<string, object>>>("Game.Registry");
                if (!registry.TryGetValue(id, out var obj))
                    throw new KeyNotFoundException($"Object with id {id} not found.");
                return obj;
            })
        ).Execute();
    }
}
