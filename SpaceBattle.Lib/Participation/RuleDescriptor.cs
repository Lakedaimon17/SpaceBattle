using System.Collections.ObjectModel;

namespace SpaceBattle.Lib;

public sealed class RuleDescriptor
{
    public string Name { get; }
    public IReadOnlyDictionary<string, string> Parameters { get; }

    public RuleDescriptor(string name, params (string Key, string Value)[] parameters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(parameters);
        Name = name;
        var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in parameters)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            values.Add(key, value);
        }
        Parameters = new ReadOnlyDictionary<string, string>(values);
    }

    public override bool Equals(object? obj) => obj is RuleDescriptor other &&
        Name == other.Name && Parameters.SequenceEqual(other.Parameters);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Name);
        foreach (var pair in Parameters) hash.Add(pair);
        return hash.ToHashCode();
    }
}
