using System.Net.WebSockets;

namespace SpaceBattle.Observer;

internal static class ConsoleView
{
    internal static async Task RunAsync(ObserverFeed feed, long? seen, CancellationToken stop)
    {
        long displayed = -1, hits = 0;
        var retries = 0;
        while (true)
        {
            try
            {
                await foreach (var frame in feed.ReadAsync(seen, stop))
                {
                    if (frame.Number <= displayed) continue;
                    retries = 0;
                    displayed = frame.Number;
                    seen = displayed;
                    hits += frame.Hits.Length;
                    var result = frame.Outcome.Winner is { } winner ? $"winner={winner}" : frame.Outcome.Status;
                    var objects = frame.Objects.Select(pair =>
                        $"{pair.Value.Type} {pair.Key} ({string.Join(",", pair.Value.Position)})");
                    var events = frame.Hits.Select(h => $"hit#{h.Index} {h.Projectile} -> {h.Target}");
                    Console.WriteLine($"game={frame.GameId} tick={displayed} hits={hits} {result} | " +
                        string.Join(" | ", objects.Concat(events)));
                    if (frame.Outcome.IsFinished) return;
                }
            }
            catch (WebSocketException) when (displayed >= 0 && !stop.IsCancellationRequested) { }
            if (++retries > 5) throw new IOException("Observer disconnected.");
            await Task.Delay(TimeSpan.FromMilliseconds(500 * retries), stop);
        }
    }
}
