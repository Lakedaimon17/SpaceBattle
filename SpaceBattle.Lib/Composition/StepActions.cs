using System.Globalization;

namespace SpaceBattle.Lib;

// Per-game allowlist. No command factory is resolved from an incoming action name.
public sealed class StepActions
{
    private readonly GameReplySchema _schema = new();
    private readonly Dictionary<string, Func<OrderParameters, object[]>> _arguments = new(StringComparer.Ordinal)
    {
        ["Move"] = _ => [],
        ["Rotate"] = _ => [],
        ["Fire"] = _ => []
    };

    internal StepActions(BattleConfiguration configuration)
    {
        var rule = configuration.Rules.FirstOrDefault(r => r.Name == "Refueling");
        if (rule is null) return;
        var limit = int.Parse(rule.Parameters["MaxAmount"], CultureInfo.InvariantCulture);
        _arguments.Add("Refuel", p => p.Amount > limit
            ? throw new FormatException("Refueling amount exceeds the limit for this battle.")
            : [p.TargetId!.Value, p.Amount!.Value]);
    }

    public void Register(string name, Func<OrderParameters, bool> accepts, Func<OrderParameters, object[]> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        _schema.Register(name, accepts);
        _arguments.Add(name, arguments);
    }

    internal PlayerOrder? Prepare(PlayerContext context, GameReply reply)
    {
        _schema.Validate(reply);
        if (reply.Action == "Skip") return null;
        var parameters = reply.Parameters!;
        var name = reply.Action is "Start" or "Stop" ? parameters.Action! : reply.Action;
        if (!_arguments.TryGetValue(name, out var convert))
            throw new FormatException("Action is disabled for this battle.");
        object[] arguments = reply.Action switch
        {
            "Start" => [name, .. convert(parameters with { Action = null })],
            "Stop" => [name],
            _ => convert(parameters)
        };
        return new PlayerOrder(context, reply.Action, reply.ObjectId!.Value, arguments);
    }
}
