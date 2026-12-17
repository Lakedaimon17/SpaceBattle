using SpaceBattle.Lib.Command;

namespace SpaceBattle.Lib;

public sealed record ActionEffect(string Name, string Action, int? Duration,
    Func<IDictionary<string, object>, ICommand, ICommand> Decorate);

public static class ActionEffects
{
    private sealed record ActiveUntil(long Tick) : RegisterIoCDependencyGameRegistry.ILifetimeState;

    private static string Key(string name) => "Game.Lifetime.Effect." + name;

    internal static bool Active(IDictionary<string, object> item, string name, long time) =>
        item.TryGetValue(Key(name), out var value) && value is ActiveUntil end && time < end.Tick;

    internal static IReadOnlyDictionary<string, int?> Durations =>
        Ioc.Resolve<IReadOnlyDictionary<string, int?>>("Game.Action.Effects");

    internal static void RegisterCommon()
    {
        LocalGameComposition.Register("Game.Action.Effects", _ => new Dictionary<string, int?>());
        LocalGameComposition.Register("Commands.ActivateEffect", args =>
        {
            if (args is not [IDictionary<string, object> item, string name] ||
                !(Durations.TryGetValue(name, out var duration) ||
                  ContactReactions.Current.Durations.TryGetValue(name, out duration)))
                throw new ArgumentException("Expected a configured effect name.");
            var key = Key(name);
            return new Callback(() =>
            {
                if (item.TryGetValue(key, out var previous) && previous is not ActiveUntil)
                    throw new OrderRejectedException($"Effect storage {key} is already in use.");
                var until = duration is int ticks ? checked(Ioc.Resolve<long>("Battle.Time") + ticks) : long.MaxValue;
                PropertyBindings.Store(item, key, new ActiveUntil(until));
            });
        });
    }

    public static void Register(params ActionEffect[] rules)
    {
        foreach (var rule in rules)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(rule.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(rule.Action);
            ArgumentNullException.ThrowIfNull(rule.Decorate);
            if (rule.Duration is <= 0) throw new ArgumentOutOfRangeException(nameof(rule.Duration));
        }
        var durations = rules.ToDictionary(rule => rule.Name, rule => rule.Duration, StringComparer.Ordinal);
        var byAction = rules.Reverse().ToLookup(rule => rule.Action, StringComparer.Ordinal);
        LocalGameComposition.Register("Game.Action.Effects", _ => durations);
        LocalGameComposition.Register("Game.Action.Decorate", args =>
        {
            var item = (IDictionary<string, object>)args[0];
            var action = (string)args[1];
            var original = (ICommand)args[2];
            if (!byAction.Contains(action)) return original;
            return new Callback(() =>
            {
                var time = Ioc.Resolve<long>("Battle.Time");
                var step = original;
                foreach (var rule in byAction[action])
                    if (Active(item, rule.Name, time))
                        step = rule.Decorate(item, step);
                step.Execute();
            });
        });
    }
}
