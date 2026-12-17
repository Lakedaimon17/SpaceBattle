using System.Linq.Expressions;

namespace SpaceBattle.Lib;

public sealed class CommandGenerator
{
    private readonly Dictionary<(Type, string), Func<object[], object>> _adapters = new();
    private readonly Dictionary<(Type, Type, string), CommandFactory> _commands = new();
    private readonly IReadOnlyDictionary<string, Func<object[], object>> _defaultGetters;

    public CommandGenerator() : this(new Dictionary<string, Func<object[], object>>()) { }

    internal CommandGenerator(IReadOnlyDictionary<string, Func<object[], object>> defaultGetters) =>
        _defaultGetters = defaultGetters;

    private sealed class CommandFactory
    {
        private readonly string _adapterKey;
        private readonly Func<object, ICommand> _create;
        public Func<object[], object> Build { get; }

        public CommandFactory(string adapterKey, Func<object, ICommand> create)
        {
            _adapterKey = adapterKey;
            _create = create;
            Build = args => BuildStep(args, null);
        }

        public ICommand BuildStep(object[] args, Action<object>? validate)
        {
            var adapter = Ioc.Resolve<object>(_adapterKey, Target(args));
            if (adapter is PropertyAdapter) validate?.Invoke(adapter);
            return _create(adapter);
        }
    }

    private static string AdapterKey(Type ability) => $"Adapters.{ability.Name}";

    public Func<object[], object> PrepareAdapter(Type ability, string? propertyPrefix = null)
    {
        var prefix = propertyPrefix ?? PropertyBindings.Prefix(ability);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        lock (_adapters)
        {
            if (_adapters.TryGetValue((ability, prefix), out var cached)) return cached;
            var type = PropertyAdapter.Generate(ability, prefix);
            var target = Expression.Parameter(typeof(IDictionary<string, object>));
            var create = Expression.New(type.GetConstructors().Single(), target);
            var adapt = Expression.Lambda<Func<IDictionary<string, object>, object>>(create, target).Compile();
            return _adapters[(ability, prefix)] = args => adapt(Target(args));
        }
    }

    public Func<object[], object> PrepareCommand(Type command, Type ability, string adapterKey) =>
        PrepareFactory(command, ability, adapterKey).Build;

    private CommandFactory PrepareFactory(Type command, Type ability, string adapterKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(adapterKey);
        lock (_commands)
        {
            var key = (command, ability, adapterKey);
            if (_commands.TryGetValue(key, out var cached)) return cached;
            PropertyAdapter.Validate(ability);
            if (!typeof(ICommand).IsAssignableFrom(command) || command.IsAbstract || command.ContainsGenericParameters ||
                command.GetConstructors() is not [var constructor] ||
                constructor.GetParameters() is not [var parameter] || parameter.ParameterType != ability)
                throw new ArgumentException($"{command} must implement ICommand and have a single public constructor ({ability}).");

            var adapter = Expression.Parameter(typeof(object));
            var create = Expression.New(constructor, Expression.Convert(adapter, ability));
            var build = Expression.Lambda<Func<object, ICommand>>(
                Expression.Convert(create, typeof(ICommand)), adapter).Compile();
            return _commands[key] = new CommandFactory(adapterKey, build);
        }
    }

    private static IDictionary<string, object> Target(object[] args) =>
        args is [IDictionary<string, object> target, ..] ? target :
            throw new ArgumentException("Expected IDictionary<string, object> as first argument.");

    public void Register(string key, Type command, Type ability, Action<object>? onAdapt = null) =>
        RegisterCore(key, command, ability, onAdapt, null);

    internal void RegisterStep(string key, Type command, Type ability, Action<object> validate) =>
        RegisterCore(key, command, ability, null, validate);

    private void RegisterCore(string key, Type command, Type ability, Action<object>? onAdapt, Action<object>? validate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        try
        {
            var adapter = PrepareAdapter(ability);
            var factory = PrepareFactory(command, ability, AdapterKey(ability));
            RegisterAdapter(ability, args =>
            {
                var instance = adapter(args);
                onAdapt?.Invoke(instance);
                return instance;
            });
            LocalGameComposition.Register(key, validate == null ? factory.Build : args => factory.BuildStep(args, validate));
        }
        catch (Exception error)
        {
            throw new ArgumentException($"{key} ({command}, {ability}): {error.Message}", error);
        }
    }

    private static void CheckAdapterType(Type ability)
    {
        var key = AdapterKey(ability);
        Type inherited;
        try { inherited = Ioc.Resolve<Type>($"CodeGeneration.Type.{key}"); }
        catch (Exception error) when (RequiredDependency.IsMissing(error)) { return; }
        if (inherited != ability)
            throw new ArgumentException($"{key} is bound to {inherited}, incompatible with {ability}.");
    }

    internal static void RegisterTypedAdapter(Type ability, Func<object[], object> adapter)
    {
        CheckAdapterType(ability);
        LocalGameComposition.Register(AdapterKey(ability), adapter);
        LocalGameComposition.Register($"CodeGeneration.Type.{AdapterKey(ability)}", _ => ability);
    }

    internal void RegisterAdapter(Type ability, Func<object[], object> adapter)
    {
        RegisterTypedAdapter(ability, adapter);
        PropertyBindings.RegisterDefaults(ability, _defaultGetters);
    }
}
