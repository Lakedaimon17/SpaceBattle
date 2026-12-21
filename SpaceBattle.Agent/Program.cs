using System.Net.Http.Headers;
using SpaceBattle.Agent;
using SpaceBattle.Lib;

if (args.Length < 4 || args.Length % 2 != 0)
{
    Console.Error.WriteLine("Usage: SpaceBattle.Agent <http-url> <ws-url> <proposal-id> <local-file> [...]");
    Console.Error.WriteLine("Provide the player access token on stdin.");
    return 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    var participation = new Uri(args[0]);
    var game = new Uri(args[1]);
    if (participation.Scheme is not ("http" or "https") || game.Scheme is not ("ws" or "wss") ||
        (!participation.IsLoopback && participation.Scheme != "https") ||
        (!game.IsLoopback && game.Scheme != "wss"))
        throw new ArgumentException("Expected loopback or encrypted endpoints.");
    var token = await Console.In.ReadLineAsync(stop.Token);
    ArgumentException.ThrowIfNullOrWhiteSpace(token);
    using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = participation };
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    var jobs = args.Skip(2).Chunk(2).Select(async pair =>
    {
        var proposal = Guid.Parse(pair[0]);
        var assignment = await Assignment.LoadAsync(http, proposal, pair[1], stop.Token);
        var agent = new BattleAgent(assignment, new JsonGameCodec(new GameReplySchema()));
        await agent.RunAsync(game, token, stop.Token);
    });
    await Task.WhenAll(jobs);
    return 0;
}
catch (Exception error)
{
    // Neither failed HTTP responses nor program output belong in the diagnostic stream.
    Console.Error.WriteLine(error is InvalidDataException ? error.Message : $"Agent stopped: {error.GetType().Name}");
    return 1;
}
