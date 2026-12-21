using SpaceBattle.Lib;
using SpaceBattle.Server;
using static SpaceBattle.Server.GameMessageType;
using static SpaceBattle.Tests.GameChannelTests;

namespace SpaceBattle.Tests;

public sealed class RecoveryTests
{
    [Fact]
    public async Task TwoSessionsRacingTheLastSeatReceiveOneDecisionAndOneEffect()
    {
        await using var host = await ServerHost.StartAsync();
        var duel = new Duel(host);
        using var first = new GameClient(duel.Game, duel.A.AccessToken);
        using var second = new GameClient(duel.Game, duel.Api.Login("pilot", "test-pass").AccessToken);
        await Task.WhenAll(first.Connect(host), second.Connect(host));
        foreach (var client in new[] { first, second })
        {
            await client.State(0, duel.Ship);
            await client.Read("request", 0);
        }
        using var b = duel.Exchange.Subscribe(duel.B, duel.Game, GameRole.Agent);
        b.Submit(new(duel.Game, 0, "Skip"));
        await Task.WhenAll(first.Order(0, "Move", duel.Ship), second.Order(0, "Move", duel.Ship));

        // The losing connection can already have state 1 and request 1 before its retry arrives.
        string? saved = null;
        foreach (var client in new[] { first, second })
        {
            var frames = new[] { await client.Receive(), await client.Receive(), await client.Receive() };
            var receipt = Assert.Single(frames, f => f.GetProperty("type").GetString() == "receipt");
            Assert.Equal(0, receipt.GetProperty("step").GetInt64());
            saved ??= receipt.GetProperty("receipt").GetRawText();
            Assert.Equal(saved, receipt.GetProperty("receipt").GetRawText());
            var state = Assert.Single(frames, f => f.GetProperty("type").GetString() == "state");
            Assert.Equal(1, state.GetProperty("step").GetInt64());
            Assert.Equal(1, state.GetProperty("battle").GetProperty("objects")
                .GetProperty(duel.Ship.ToString()).GetProperty("position")[0].GetInt32());
            Assert.Equal(saved, Assert.Single(state.GetProperty("outcomes").EnumerateArray())
                .GetProperty("receipt").GetRawText());
            var next = Assert.Single(frames, f => f.GetProperty("type").GetString() == "request");
            Assert.Equal(1, next.GetProperty("step").GetInt64());
            Assert.False(next.TryGetProperty("receipt", out _));
        }
    }

    [Fact]
    public async Task ReconnectBeforeAndAfterAcceptanceKeepsTheOriginalDeadline()
    {
        var clock = new ManualClock();
        await using var host = await ServerHost.StartAsync(channel: new(TimeSpan.FromSeconds(1), clock: clock));
        var duel = new Duel(host);
        using (var first = new GameClient(duel.Game, duel.A.AccessToken))
        {
            await first.Connect(host);
            await first.State(0, duel.Ship);
            await first.Read("request", 0);
        }
        clock.Milliseconds = 400;
        using (var second = new GameClient(duel.Game, duel.Api.Login("pilot", "test-pass").AccessToken))
        {
            await second.Connect(host, lastSeen: 0);
            Assert.False((await second.State(0, duel.Ship)).TryGetProperty("receipt", out _));
            var request = await second.Read("request", 0);
            Assert.False(request.TryGetProperty("receipt", out _));
            Assert.Equal(600, request.GetProperty("remainingMs").GetInt64());
            await second.Order(0, "Move", duel.Ship);
            await second.Read("receipt", 0);
        }
        clock.Milliseconds = 800;
        using var resumed = new GameClient(duel.Game, duel.Api.Login("pilot", "test-pass").AccessToken);
        await resumed.Connect(host, lastSeen: 0);
        var receipt = (await resumed.State(0, duel.Ship)).GetProperty("receipt");
        var open = await resumed.Read("request", 0);
        Assert.Equal(200, open.GetProperty("remainingMs").GetInt64());
        Assert.Equal(receipt.GetRawText(), open.GetProperty("receipt").GetRawText());
        await resumed.Send(new { parameters = new { }, objectId = duel.Ship, action = "Move",
            gameId = duel.Game, step = 0, version = 1 });
        Assert.Equal(receipt.GetRawText(), (await resumed.Read("receipt", 0)).GetProperty("receipt").GetRawText());
        using var observer = new GameClient(duel.Game, duel.A.AccessToken);
        await observer.Connect(host, "observer", lastSeen: 0);
        await observer.Public(0);
        clock.Milliseconds = 1000;
        clock.Wake();
        var next = await resumed.State(1, duel.Ship);
        Assert.False(next.TryGetProperty("receipt", out _));
        Assert.Equal(1, next.GetProperty("battle").GetProperty("objects")
            .GetProperty(duel.Ship.ToString()).GetProperty("position")[0].GetInt32());
        await observer.Public(1);
    }

    [Fact]
    public async Task ReconnectAtDeadlineClosesTheStepAndSilentStepsEvictOldReceipts()
    {
        Assert.Equal(64, new GameChannelOptions().ReceiptSteps);
        Assert.Throws<ArgumentOutOfRangeException>(() => new GameChannelOptions(receiptSteps: 0));
        var clock = new ManualClock();
        var options = new GameChannelOptions(TimeSpan.FromSeconds(1), clock: clock, receiptSteps: 1);
        await using var host = await ServerHost.StartAsync(channel: options);
        var duel = new Duel(host);
        IGameSubscription Connect(PlayerSession session, long seen) =>
            duel.Exchange.Subscribe(session, duel.Game, GameRole.Agent, seen);
        Assert.Throws<ArgumentOutOfRangeException>(() => Connect(duel.A, -1));
        var skip = new GameReply(duel.Game, 0, "Skip");
        using var a = Connect(duel.A, 0);
        Take(a, State, 0);
        Take(a, Request, 0);
        a.Submit(skip with { Step = 1 });
        Assert.Equal("future", Take(a, Error, 0).Code);
        a.Submit(skip);
        var original = Take(a, Receipt, 0).Receipt;
        a.Dispose();

        clock.Milliseconds = 1000; // No timer callback yet.
        using var recovered = Connect(duel.A, 0);
        Assert.Same(original, Take(recovered, State, 1).Receipt);
        Assert.Null(Take(recovered, Request, 1).Receipt);
        recovered.Submit(skip);
        Assert.Same(original, Take(recovered, Receipt, 0).Receipt);
        using var other = Connect(duel.B, 0);
        Assert.Null(Take(other, State, 1).Receipt);
        Take(other, Request, 1);
        other.Submit(skip);
        Assert.Equal("closed", Take(other, Error, 1).Code);

        clock.Milliseconds = 2000;
        clock.Wake();
        using var stale = Connect(duel.A, 0);
        var state = Take(stale, State, 2);
        Assert.Null(state.Receipt);
        Assert.Equal(ReplyEffect.TimedOut, Assert.Single(state.Outcomes!.Value).Effect);
        Take(stale, Request, 2);
        stale.Submit(skip);
        Assert.Equal("closed", Take(stale, Error, 2).Code);
        using var ahead = Connect(duel.A, long.MaxValue);
        Assert.Null(Take(ahead, State, 2).Receipt);
        Assert.Null(Take(ahead, Request, 2).Receipt);
    }

    [Fact]
    public async Task FinalReceiptSurvivesRemovalOfEverySubscriptionAndTheGameRoute()
    {
        await using var host = await ServerHost.StartAsync();
        var duel = new Duel(host);
        var shot = new GameReply(duel.Game, 0, "Fire", duel.Ship, new());
        using (var a = duel.Exchange.Subscribe(duel.A, duel.Game, GameRole.Agent))
        using (var b = duel.Exchange.Subscribe(duel.B, duel.Game, GameRole.Agent))
        {
            for (var n = 0; n < 5; n++)
            {
                var skip = new GameReply(duel.Game, n, "Skip");
                a.Submit(n == 0 ? shot : skip);
                b.Submit(skip);
            }
        }
        var player = duel.Api.Login("pilot", "test-pass");
        using var observer = duel.Exchange.Subscribe(player, duel.Game, GameRole.Observer, 0);
        var visible = Take(observer, State, 5);
        Assert.Null(visible.Receipt);
        Assert.Null(visible.Ships);
        Assert.Single(visible.Battle!.Hits);
        observer.Submit(shot);
        Assert.Equal("forbidden", Take(observer, Error, 5).Code);
        using var agent = duel.Exchange.Subscribe(player, duel.Game, GameRole.Agent, 0);
        var final = Take(agent, State, 5);
        Assert.Same(visible.Battle, final.Battle);
        Assert.Equal(0, final.Receipt!.Step);
        agent.Submit(shot);
        Assert.Same(final.Receipt, Take(agent, Receipt, 0).Receipt);
        agent.Submit(shot with { Action = "Move" });
        Assert.Equal("conflict", Take(agent, Error, 5).Code);
        agent.Submit(new(duel.Game, 5, "Skip"));
        Assert.Equal("closed", Take(agent, Error, 5).Code);
        Assert.False(agent.Messages.TryRead(out _));
        Assert.Single(duel.Api.For(player).GetHistory());
        Assert.Equal(1020, duel.Api.For(player).GetRatingTable()[0].Rating);
    }

    [Fact]
    public async Task TheSamePlayerAndShipInTwoGamesHaveIndependentReceipts()
    {
        await using var host = await ServerHost.StartAsync();
        var first = new Duel(host);
        var second = new Duel(host, first);
        Assert.Equal(first.Ship, second.Ship);
        var move = new GameReply(first.Game, 0, "Move", first.Ship, new());
        using var a = first.Exchange.Subscribe(first.A, first.Game, GameRole.Agent);
        using var b = first.Exchange.Subscribe(first.B, first.Game, GameRole.Agent);
        a.Submit(move);
        b.Submit(new(first.Game, 0, "Skip"));
        using var other = second.Exchange.Subscribe(second.A, second.Game, GameRole.Agent, 0);
        Assert.Null(Take(other, State, 0).Receipt);
        Assert.Null(Take(other, Request, 0).Receipt);
        other.Submit(move);
        Assert.Equal("forbidden", Take(other, Error, 0).Code);
        other.Submit(new(second.Game, 0, "Skip"));
        Assert.Equal(second.Game, Take(other, Receipt, 0).Receipt!.GameId);
        using var original = first.Exchange.Subscribe(first.A, first.Game, GameRole.Agent, 0);
        Assert.Equal(first.Game, Take(original, State, 1).Receipt!.GameId);
    }

    [Fact]
    public async Task LostReceiptSurvivesAClosedStepAndAChangeOfSession()
    {
        await using var host = await ServerHost.StartAsync();
        var duel = new Duel(host);
        var move = new GameReply(duel.Game, 0, "Move", duel.Ship, new());
        using (var a = duel.Exchange.Subscribe(duel.A, duel.Game, GameRole.Agent))
        {
            Take(a, State, 0);
            Take(a, Request, 0);
            a.Submit(move);
            // Disconnect without reading the receipt.
        }
        using var b = duel.Exchange.Subscribe(duel.B, duel.Game, GameRole.Agent);
        Take(b, State, 0);
        Assert.Null(Take(b, Request, 0).Receipt);
        b.Submit(new(duel.Game, 0, "Skip"));
        var other = Take(b, Receipt, 0).Receipt;
        Take(b, State, 1);
        Take(b, Request, 1);

        var session = duel.Api.Login("pilot", "test-pass");
        using var again = duel.Exchange.Subscribe(session, duel.Game, GameRole.Agent);
        var state = Take(again, State, 1);
        Assert.Equal(1, state.Battle!.Objects[duel.Ship].Position[0]);
        var accepted = Assert.Single(state.Outcomes!.Value).Receipt;
        Assert.Null(Take(again, Request, 1).Receipt);
        again.Submit(move);
        Assert.Same(accepted, Take(again, Receipt, 0).Receipt);
        again.Submit(new(duel.Game, 0, "Skip"));
        Assert.Equal("conflict", Take(again, Error, 1).Code);
        b.Submit(new(duel.Game, 0, "Skip"));
        Assert.Same(other, Take(b, Receipt, 0).Receipt);
        Assert.NotEqual(accepted, other);
        again.Submit(new(duel.Game, 1, "Skip"));
        b.Submit(new(duel.Game, 1, "Skip"));
        Take(again, Receipt, 1);
        Assert.Equal(1, Take(again, State, 2).Battle!.Objects[duel.Ship].Position[0]);
    }
}
