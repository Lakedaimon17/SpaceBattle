using SpaceBattle.Lib.Command;

namespace SpaceBattle.Lib;

public static class PropertyBindings
{
    internal static string Prefix(Type ability) => $"Properties.{ability.FullName}";
    internal static string Key(string prefix, string name, bool write) =>
        write ? $"{prefix}.{name}.Set" : $"{prefix}.{name}";

    public static void Getter<TAbility, TValue>(string name, Func<IDictionary<string, object>, TValue> read) =>
        Bind<TAbility, TValue>(name, false, read, args => read((IDictionary<string, object>)args[0])!);

    public static void Setter<TAbility, TValue>(string name, Func<IDictionary<string, object>, TValue, ICommand> write) =>
        Bind<TAbility, TValue>(name, true, write, args => write((IDictionary<string, object>)args[0], (TValue)args[1]));

    private static void Bind<TAbility, TValue>(string name, bool write, Delegate strategy, Func<object[], object> factory)
    {
        var ability = typeof(TAbility);
        var key = Key(Prefix(ability), name, write);
        PropertyAdapter.Validate(ability);
        var property = ability.GetProperty(name);
        if (property == null || property.PropertyType != typeof(TValue) || !(write ? property.CanWrite : property.CanRead))
            throw new ArgumentException($"{key}: no such accessor of type {typeof(TValue)}.");
        ArgumentNullException.ThrowIfNull(strategy, key);
        LocalGameComposition.Register(key, factory);
    }

    internal static void RegisterDefaults(Type ability, IReadOnlyDictionary<string, Func<object[], object>> getters)
    {
        var prefix = Prefix(ability);
        foreach (var property in ability.GetProperties())
        {
            if (property.CanRead)
            {
                var key = Key(prefix, property.Name, false);
                LocalGameComposition.Register(key, getters.TryGetValue(key, out var read) ? read :
                    args => Stored((IDictionary<string, object>)args[0], property.Name, property.PropertyType));
            }
            if (property.CanWrite)
                LocalGameComposition.Register(Key(prefix, property.Name, true), args =>
                    new Callback(() => Store((IDictionary<string, object>)args[0], property.Name, args[1])));
        }
    }

    internal static object Stored(IDictionary<string, object> target, string name, Type type)
    {
        if (!target.TryGetValue(name, out var value) || !type.IsInstanceOfType(value))
            throw new ArgumentException($"Expected {name} of type {type.Name}.", name);
        return value;
    }

    internal static void Store(IDictionary<string, object> target, string name, object value)
    {
        var existed = target.TryGetValue(name, out var previous);
        Recorder()?.Invoke(() =>
        {
            if (existed) target[name] = previous!;
            else target.Remove(name);
        });
        target[name] = value;
    }

    private static Action<Action>? Recorder()
    {
        // Standalone registrations have no game journal.
        try { return Ioc.Resolve<Action<Action>>("Game.Action.RecordUndo"); }
        catch (Exception error) when (RequiredDependency.IsMissing(error)) { return null; }
    }
}
