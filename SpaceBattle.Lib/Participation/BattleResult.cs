namespace SpaceBattle.Lib;

public sealed record BattleResult(BattleAssignment Assignment, BattleOutcome Outcome, long TickNumber)
{
    public Guid GameId => Assignment.GameId;
}

public readonly record struct PlayerStatistics(int Wins, int Losses, int Draws)
{
    public int Played => Wins + Losses + Draws;

    public PlayerStatistics After(string playerId, BattleOutcome outcome)
    {
        if (!outcome.IsFinished) throw new InvalidOperationException("Expected a final outcome.");
        if (outcome.Status == BattleStatus.Draw) return this with { Draws = Draws + 1 };
        return outcome.Winner == playerId
            ? this with { Wins = Wins + 1 }
            : this with { Losses = Losses + 1 };
    }
}
