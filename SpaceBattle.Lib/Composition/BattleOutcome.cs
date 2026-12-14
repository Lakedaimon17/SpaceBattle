namespace SpaceBattle.Lib;

public enum BattleStatus { InProgress, Victory, Draw }

public readonly record struct BattleOutcome
{
    public BattleStatus Status { get; }
    public string? Winner { get; }
    public bool IsFinished => Status != BattleStatus.InProgress;

    public static BattleOutcome InProgress => default;
    public static BattleOutcome Draw => new(BattleStatus.Draw, null);

    public static BattleOutcome Victory(string winner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(winner);
        return new BattleOutcome(BattleStatus.Victory, winner);
    }

    private BattleOutcome(BattleStatus status, string? winner)
    {
        Status = status;
        Winner = winner;
    }
}
