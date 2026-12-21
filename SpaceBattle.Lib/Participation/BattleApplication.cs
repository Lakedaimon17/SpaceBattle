namespace SpaceBattle.Lib;

public enum ApplicationStatus { Active, Withdrawn, Assigned }

public sealed record BattleApplication
{
    public Guid Id { get; } = Guid.NewGuid();
    public string PlayerId { get; }
    public Guid ProgramVersionId { get; }
    public IReadOnlyList<BattleConfiguration> Configurations { get; }
    public ApplicationStatus Status { get; internal init; } = ApplicationStatus.Active;

    internal BattleApplication(PlayerProgramVersion version, BattleConfiguration[] configurations)
    {
        PlayerId = version.PlayerId;
        ProgramVersionId = version.Id;
        Configurations = Array.AsReadOnly(configurations);
    }
}
