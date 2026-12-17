namespace SpaceBattle.Lib;

public sealed record GameReply(Guid GameId, long Step, string Action,
    Guid? ObjectId = null, OrderParameters? Parameters = null);

public sealed record OrderParameters(string? Action = null, Guid? TargetId = null, int? Amount = null);

// Structural checks only. The addressed game decides whether the action is enabled and authorized.
public sealed class GameReplySchema
{
    private readonly Dictionary<string, Func<OrderParameters, bool>> _actions = new(StringComparer.Ordinal)
    {
        ["Move"] = Empty,
        ["Rotate"] = Empty,
        ["Fire"] = Empty,
        ["Refuel"] = p => p is { Action: null, TargetId: Guid id, Amount: > 0 } && id != Guid.Empty
    };

    private static bool Empty(OrderParameters p) => p == new OrderParameters();

    public void Register(string action, Func<OrderParameters, bool> accepts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        ArgumentNullException.ThrowIfNull(accepts);
        if (action is "Skip" or "Start" or "Stop")
            throw new ArgumentException("Reserved action.", nameof(action));
        _actions.Add(action, accepts);
    }

    public void Validate(GameReply reply)
    {
        if (reply.GameId == Guid.Empty || reply.Step < 0 || string.IsNullOrWhiteSpace(reply.Action))
            throw new FormatException("Invalid game, step or action.");

        if (reply.Action == "Skip")
        {
            if (reply.ObjectId != null || reply.Parameters != null)
                throw new FormatException("Skip has no object or parameters.");
            return;
        }

        if (reply.ObjectId.GetValueOrDefault() == Guid.Empty || reply.Parameters is not { } parameters)
            throw new FormatException("An order requires an object and parameters.");

        var action = reply.Action;
        if (action is "Start" or "Stop")
        {
            if (parameters.Action is not string nested || !_actions.TryGetValue(nested, out var accepts))
                throw new FormatException("Expected a known nested action.");
            var tail = parameters with { Action = null };
            if (action == "Stop" ? !Empty(tail) : !accepts(tail))
                throw new FormatException("Invalid nested parameters.");
        }
        else if (!_actions.TryGetValue(action, out var validate) || !validate(parameters))
            throw new FormatException("Unknown action or invalid parameters.");
    }
}
