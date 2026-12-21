using System.Diagnostics;
using SpaceBattle.Lib;
using Xunit.Abstractions;

namespace SpaceBattle.Tests;

// Report elapsed times, but gate acceptance only on observable results and the memory budget.
internal sealed class CollisionMeasurements(CollisionTable table, ITestOutputHelper output)
{
    private const int Warmups = 2;
    private const int Samples = 7;

    internal void Pair(string name, CollisionPath a, CollisionPath b)
    {
        const int count = 100_000;
        var times = new List<double>();
        for (int pass = 0; pass < Warmups + Samples; pass++)
        {
            int hits = 0;
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < count; i++)
                if (table.Query(a, b).HasValue) hits++;
            var elapsed = Stopwatch.GetElapsedTime(start);
            Assert.Equal(count, hits);
            if (pass >= Warmups) times.Add(elapsed.TotalNanoseconds / count);
        }
        output.WriteLine(FormattableString.Invariant(
            $"pair={name} count={count} samples={Samples} medianNs={times.Order().ElementAt(Samples / 2):F2}"));
    }

    private sealed class TimedPhase(ICommand phase, Action<double> record) : ICommand
    {
        public void Execute()
        {
            long start = Stopwatch.GetTimestamp();
            phase.Execute();
            record(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
    }

    internal void Scene(bool dense)
    {
        const int count = 300;
        var times = new List<double>();
        object common = null!;
        var games = new LocalGames(() =>
        {
            table.Register();
            common = Ioc.Resolve<object>("IoC.Scope.Current");
        });
        var game = Guid.NewGuid();
        games.Create(game, () =>
        {
            // Resolve the inherited factory, then execute its command in the game's own scope.
            Func<object[], object> measure = args =>
            {
                using var scope = GameScopes.Enter(common);
                return new TimedPhase(Ioc.Resolve<ICommand>("Battle.Contacts", args), times.Add);
            };
            Ioc.Resolve<App.ICommand>("IoC.Register", "Battle.Contacts", measure).Execute();
            for (int i = 0; i < count; i++)
            {
                // In the sparse scene only the first two discs touch. No pair has a game reaction.
                int x = dense ? i % 3 : i < 2 ? 2 * i : 8 * i;
                var item = new Dictionary<string, object>
                {
                    ["Type"] = "Rock", ["Radius"] = 1.0, ["Position"] = new Vector(x, 0)
                };
                Ioc.Resolve<ICommand>("Game.Registry.Add", new Guid(i, 0, 0, new byte[8]), item).Execute();
            }
        });

        int expected = dense ? count * (count - 1) / 2 : 1;
        for (int pass = 0; pass < Warmups + Samples; pass++)
        {
            var report = games.Advance(game).Collisions!;
            Assert.Equal(expected, report.CandidateCount);
            Assert.Equal(expected, report.Contacts.Count);
        }
        games.Finish(game);
        Assert.Equal(Warmups + Samples, times.Count);
        var median = times.Skip(Warmups).Order().ElementAt(Samples / 2);
        output.WriteLine(FormattableString.Invariant(
            $"sceneDense={dense} objects={count} pairs={expected} samples={Samples} medianMs={median:F4}"));
    }
}
