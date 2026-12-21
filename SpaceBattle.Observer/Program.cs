using System.Globalization;
using SpaceBattle.Observer;

if (args.Length is < 3 or > 4 || args[0] is not ("console" or "browser") ||
    !Uri.TryCreate(args[1], UriKind.Absolute, out var address) || !address.IsLoopback ||
    address.Scheme is not ("ws" or "wss") || address.UserInfo.Length != 0 ||
    !Guid.TryParse(args[2], out var game) || game == Guid.Empty ||
    args.Length == 4 && !long.TryParse(args[3], NumberStyles.None, CultureInfo.InvariantCulture, out _))
{
    Console.Error.WriteLine("Usage: SpaceBattle.Observer console|browser <loopback-ws-url> <game-id> [lastSeen]");
    Console.Error.WriteLine("Provide the access token on stdin.");
    return 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    var token = await Console.In.ReadLineAsync(stop.Token);
    ArgumentException.ThrowIfNullOrWhiteSpace(token);
    long? seen = args.Length == 4 ? long.Parse(args[3], CultureInfo.InvariantCulture) : null;
    var feed = new ObserverFeed(address, game, token);
    if (args[0] == "browser") await BrowserView.RunAsync(feed, seen, stop.Token);
    else await ConsoleView.RunAsync(feed, seen, stop.Token);
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
catch (Exception error)
{
    Console.Error.WriteLine($"Observer stopped: {error.GetType().Name}");
    return 1;
}
