namespace SpaceBattle.Lib;

internal static class MacroSpecifications
{
    internal static void RegisterCommon()
    {
        LocalGameComposition.Register("Game.Macro.Roots", _ => new[] { "Macro.Move", "Macro.Rotate" });
        LocalGameComposition.Register("Game.Step.Moves", args =>
        {
            var name = (string)args[0];
            return name.StartsWith("Commands.", StringComparison.Ordinal) &&
                Ioc.Resolve<bool>("Battle.IsMovement", name["Commands.".Length..]);
        });
        LocalGameComposition.Register("Game.Factory.Moves", args =>
            ((string)args[0]).StartsWith("Macro.", StringComparison.Ordinal)
                ? Ioc.Resolve<bool>("Game.Macro.Moves", args)
                : Ioc.Resolve<bool>("Game.Step.Moves", args));
    }

    // Validate the declarative graph without constructing commands or executing steps.
    internal static void Freeze()
    {
        var path = new HashSet<string>();
        var counts = new Dictionary<string, int>();
        var snapshots = new Dictionary<string, string[]>();
        foreach (var root in Ioc.Resolve<string[]>("Game.Macro.Roots")) Visit(root);
        LocalGameComposition.Register("Game.Macro.Moves", args => counts.GetValueOrDefault((string)args[0]) > 0);
        LocalGameComposition.Register("Game.Macro.Steps", args =>
            snapshots.TryGetValue((string)args[0], out var names) ? names.ToArray() :
                throw new ArgumentException($"Missing specification {args[0]}."));

        int Visit(string key)
        {
            if (counts.TryGetValue(key, out var count)) return count;
            if (!path.Add(key))
                throw new InvalidOperationException($"Cyclic macro specification at {key}.");

            var spec = "Specs." + key["Macro.".Length..];
            string[] steps;
            try { steps = snapshots[spec] = Ioc.Resolve<string[]>(spec).ToArray(); }
            catch (Exception error) when (RequiredDependency.IsMissing(error)) { steps = []; }

            foreach (var step in steps)
            {
                if (step.StartsWith("Macro.", StringComparison.Ordinal))
                    count += Visit(step);
                else if (Ioc.Resolve<bool>("Game.Step.Moves", step))
                    count++;
                if (count > 1)
                    throw new InvalidOperationException($"More than one movement in {key}.");
            }
            path.Remove(key);
            return counts[key] = count;
        }
    }
}
