namespace SpaceBattle.Lib;

public sealed class BattleConfiguration
{
    public int FleetCount { get; }
    public IReadOnlyList<RuleDescriptor> Rules { get; }

    public BattleConfiguration(int fleetCount, IEnumerable<RuleDescriptor> rules)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(fleetCount, 2);
        ArgumentNullException.ThrowIfNull(rules);
        var byName = new SortedDictionary<string, RuleDescriptor>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            ArgumentNullException.ThrowIfNull(rule);
            byName.Add(rule.Name, rule);
        }
        if (byName.Keys.Count(name => name.StartsWith("Victory.", StringComparison.Ordinal)) != 1)
            throw new ArgumentException("Expected one victory condition.", nameof(rules));

        FleetCount = fleetCount;
        Rules = Array.AsReadOnly(byName.Values.ToArray());
    }

    public override bool Equals(object? obj) => obj is BattleConfiguration other &&
        FleetCount == other.FleetCount && Rules.SequenceEqual(other.Rules);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(FleetCount);
        foreach (var rule in Rules) hash.Add(rule);
        return hash.ToHashCode();
    }
}
