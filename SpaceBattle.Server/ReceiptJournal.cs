using SpaceBattle.Lib;

namespace SpaceBattle.Server;

// One journal per battle, guarded by the game lock. It outlives the last subscription.
internal sealed class ReceiptJournal(int retainedSteps)
{
    internal sealed record Entry(GameReply Reply, ReplyDecision Receipt);
    private readonly Dictionary<long, Dictionary<string, Entry>> _steps = [];

    internal bool Record(GameReply reply, ReplyDecision receipt)
    {
        if (!_steps.TryGetValue(receipt.Step, out var players))
            _steps.Add(receipt.Step, players = []);
        return players.TryAdd(receipt.PlayerId, new Entry(reply, receipt));
    }

    internal Entry? Find(long step, string playerId) =>
        _steps.GetValueOrDefault(step)?.GetValueOrDefault(playerId);

    // Called once per published tick, including ticks without any replies.
    internal void Published(long number) => _steps.Remove(number - retainedSteps - 1);
}
