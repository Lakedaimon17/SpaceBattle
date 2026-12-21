using SpaceBattle.Lib.Command;

namespace SpaceBattle.Lib;

public sealed record ContactContext(FrameContact Contact, IDictionary<string, object> First,
    IDictionary<string, object> Second);

public static class ContactReactions
{
    internal static ReactionRules Current => Ioc.Resolve<ReactionRules>("Battle.Reactions");

    public static void Register(string first, string second, Func<ContactContext, ICommand> factory,
        string? effect = null, int? duration = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        Current.Add(first, second, effect, duration, (context, _) => factory(context));
    }

    public static void Destroy(string first, string second, string? effect = null, int? duration = null) =>
        Register(first, second, DestroyPair, effect, duration);

    internal static ICommand DestroyPair(ContactContext context) =>
        new Callback(() =>
        {
            var registry = RegisterIoCDependencyGameRegistry.Registry();
            foreach (var id in new[] { context.Contact.First, context.Contact.Second })
                if (registry.ContainsKey(id)) Ioc.Resolve<ICommand>("Game.Registry.Delete", id).Execute();
        });

    public static void Bounce(string first, string second, double restitution = 1,
        string? effect = null, int? duration = null)
    {
        if (restitution is not (>= 0 and <= 1)) throw new ArgumentOutOfRangeException(nameof(restitution));
        var rules = Current;
        rules.Add(first, second, effect, duration, (context, velocities) =>
            new Callback(() => velocities.Bounce(context, restitution)));
        rules.NeedsNormals = true;
    }

    public static void Ghost(string name, int? duration = null, Func<ContactContext, bool>? applies = null)
    {
        var rules = Current;
        rules.AddEffect(name, duration);
        rules.Ghosts.Add((name, applies ?? (_ => true)));
    }
}

internal delegate ICommand ReactionFactory(ContactContext contact, VelocityChanges velocities);

internal sealed class ReactionRules
{
    private readonly Dictionary<(string, string), ReactionFactory> _fallbacks = new();
    private readonly Dictionary<(string, string), ReactionFactory> _defaults = new();
    private readonly Dictionary<(string, string), List<(string Name, ReactionFactory Create)>> _overrides = new();
    internal readonly List<(string Name, Func<ContactContext, bool> Applies)> Ghosts = [];
    internal readonly Dictionary<string, int?> Durations = new(StringComparer.Ordinal);
    internal bool NeedsNormals { get; set; }
    internal bool HasPairs => _fallbacks.Count + _defaults.Count + _overrides.Count != 0;

    private static (string, string) Pair(string left, string right) =>
        string.CompareOrdinal(left, right) <= 0 ? (left, right) : (right, left);

    internal void Fallback(string first, string second, Func<ContactContext, ICommand> factory) =>
        _fallbacks.Add(Pair(first, second), (context, _) => factory(context));

    internal void AddEffect(string name, int? duration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (duration is <= 0) throw new ArgumentOutOfRangeException(nameof(duration));
        Durations.Add(name, duration);
    }

    internal void Add(string first, string second, string? effect, int? duration, ReactionFactory create)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(first);
        ArgumentException.ThrowIfNullOrWhiteSpace(second);
        var pair = Pair(first, second);
        if (effect == null)
        {
            if (duration != null) throw new ArgumentException("A timed reaction needs an effect name.");
            _defaults.Add(pair, create);
            return;
        }
        AddEffect(effect, duration);
        if (!_overrides.TryGetValue(pair, out var choices)) _overrides[pair] = choices = [];
        choices.Insert(0, (effect, create));
    }

    internal void Validate(CollisionTable? table)
    {
        if (NeedsNormals && table == null)
            throw new InvalidOperationException("Bounce requires a prepared profile with contact normals.");
        if (Durations.Keys.Any(ActionEffects.Durations.ContainsKey))
            throw new ArgumentException("Effect names must be unique within a game.");
    }

    internal bool Allows(ContactContext context, long time)
    {
        foreach (var (name, applies) in Ghosts)
            if (Active(context, name, time) && applies(context)) return false;
        return true;
    }

    internal ReactionFactory? Find(ContactContext context, string first, string second, long time)
    {
        var pair = Pair(first, second);
        if (_overrides.TryGetValue(pair, out var choices))
            foreach (var (name, create) in choices)
                if (Active(context, name, time)) return create;
        return _defaults.GetValueOrDefault(pair) ?? _fallbacks.GetValueOrDefault(pair);
    }

    private static bool Active(ContactContext context, string name, long time) =>
        ActionEffects.Active(context.First, name, time) || ActionEffects.Active(context.Second, name, time);
}
