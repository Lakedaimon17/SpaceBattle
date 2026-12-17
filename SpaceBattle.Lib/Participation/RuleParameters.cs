using System.Globalization;

namespace SpaceBattle.Lib;

public sealed class RuleParameters
{
    private readonly BattleConfiguration _configuration;
    private readonly RuleDescriptor _rule;
    private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

    internal RuleParameters(BattleConfiguration configuration, RuleDescriptor rule)
    {
        _configuration = configuration;
        _rule = rule;
    }

    public int FleetCount => _configuration.FleetCount;
    public bool HasRule(string name) => _configuration.Rules.Any(rule => rule.Name == name);

    public string this[string key]
    {
        get
        {
            if (_values.TryGetValue(key, out var normalized)) return normalized;
            if (!_rule.Parameters.TryGetValue(key, out var value))
                throw new ArgumentException($"Missing parameter {_rule.Name}.{key}.");
            return _values[key] = value;
        }
    }

    public int Integer(string key, int minimum)
    {
        if (!int.TryParse(this[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            throw new ArgumentException($"Expected an integer for {key}.");
        ArgumentOutOfRangeException.ThrowIfLessThan(value, minimum, key);
        _values[key] = value.ToString(CultureInfo.InvariantCulture);
        return value;
    }

    public double Number(string key, double minimum)
    {
        if (!double.TryParse(this[key], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
            !double.IsFinite(value))
            throw new ArgumentException($"Expected a finite number for {key}.");
        ArgumentOutOfRangeException.ThrowIfLessThan(value, minimum, key);
        if (value == 0) value = 0d; // Both signs of zero describe the same distance.
        _values[key] = value.ToString("R", CultureInfo.InvariantCulture);
        return value;
    }

    internal RuleDescriptor Normalized()
    {
        if (_values.Count != _rule.Parameters.Count)
            throw new ArgumentException($"Unexpected parameter for {_rule.Name}.");
        return new RuleDescriptor(_rule.Name, _values.Select(p => (p.Key, p.Value)).ToArray());
    }
}
