namespace SpaceBattle.Server;

public sealed class InMemoryGameEndpoint(IGameExchange exchange) : IGameEndpoint
{
    // The host owns the routes and closes their subscriptions. No listener to bind.
    public Task StartAsync() => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public IGameSubscription Subscribe(string accessToken, Guid gameId, GameRole role, long? lastSeen = null) =>
        exchange.Subscribe(exchange.Authenticate(accessToken), gameId, role, lastSeen);
}
