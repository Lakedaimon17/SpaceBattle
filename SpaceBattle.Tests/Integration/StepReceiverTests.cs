using System.Buffers;
using SpaceBattle.Lib;

namespace SpaceBattle.Tests;

public sealed class StepReceiverTests : ScopedTest
{
    private sealed class Clock : TimeProvider
    {
        public long Now { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now;
    }

    private sealed class Identity : IPlayerIdentity
    {
        public string Register(string login, string password) => login;
        public string Verify(string login, string password) => login;
    }

    private readonly Clock _clock = new() { Now = 100 };
    private static readonly TimeSpan Window = TimeSpan.FromTicks(10);
    private static object Scope => Ioc.Resolve<object>("IoC.Scope.Current");
    private static void Register(string key, Func<object[], object> factory) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", key, factory).Execute();

    private LocalParticipation Service(Action? setup = null) => new(() =>
    {
        Register("Participation.Identity", _ => new Identity());
        Register("Step.Clock", _ => _clock);
        setup?.Invoke();
    });

    private static BattleAssignment Assign(LocalParticipation service, params RuleDescriptor[] extra)
    {
        var rules = new BattleConfiguration(2, [new("Victory.LastFleet"), .. extra]);
        var players = new[] { service.Login("z", "pass"), service.Login("a", "pass") };
        foreach (var player in players)
        {
            var program = service.UploadProgram(player, "python", "pass");
            service.SubmitApplication(player, program.Id, rules);
        }
        var proposal = Assert.IsType<MatchProposal>(service.Match());
        foreach (var player in players) service.ConfirmProposal(player, proposal.Id);
        return service.Assign(Guid.NewGuid(), proposal.Id, Guid.NewGuid());
    }

    [Fact]
    public void TwoDecodedOrdersKeepThePublishedStateAndAreClaimedOnceInAssignmentOrder()
    {
        var caller = Scope;
        var service = Service();
        var game = Assign(service);
        var id = game.GameId;
        var before = service.Games.State(id);
        var step = service.OpenStep(id, Window);
        Assert.Equal(0, step.Number);
        Assert.Equal(id, step.GameId);
        var a = service.Login("a", "pass");
        var z = service.Login("z", "pass");
        GameCodecs.RegisterJson(new GameReplySchema());
        var codec = Ioc.Resolve<IGameCodec>("Endpoint.Codec");
        var fire = new GameReply(id, 0, "Fire", game.Fleets[1].ShipId, new());
        var receipt = step.Receive(a, codec.Decode(new ReadOnlySequence<byte>(codec.Encode(fire))));
        Assert.Equal(ReplyStatus.Accepted, receipt.Status);
        Assert.Equal(a.PlayerId, receipt.PlayerId);
        Assert.Equal(StepState.Waiting, step.Poll());
        Assert.Null(step.TakeReady());
        Assert.Same(before, service.Games.State(id));
        Assert.Same(receipt, step.Receive(service.Login("a", "pass"), fire));
        Assert.Equal(ReplyStatus.Conflict, step.Receive(a, new(id, 0, "Skip")).Status);
        Assert.Equal(StepState.Waiting, step.Poll());
        _clock.Now = 109;
        Assert.Equal(ReplyStatus.Accepted,
            step.Receive(z, new(id, 0, "Start", game.Fleets[0].ShipId, new("Move"))).Status);
        Assert.Equal(StepState.Ready, step.Poll());
        _clock.Now = 120;
        Assert.Same(receipt, step.Receive(a, fire));
        var batch = step.TakeReady()!;
        Assert.Equal(["z", "a"], batch.Select(answer => answer.PlayerId));
        Assert.Equal(["Move"], batch[0].Order!.Parameters);
        batch[0].Order!.Parameters[0] = "Fire";
        Assert.Equal(["Move"], batch[0].Order!.Parameters);
        Assert.Equal(fire, batch[1].Reply);
        Assert.Equal(StepState.Claimed, step.Poll());
        Assert.Null(step.TakeReady());
        Assert.Same(step, service.OpenStep(id, Window));
        Assert.Same(before, service.Games.State(id));
        Assert.Same(caller, Scope);
    }

    [Theory]
    [InlineData(109, true)]
    [InlineData(110, false)]
    [InlineData(111, false)]
    public void LateTimerCannotExtendTheWindowOrReplaceASkip(long at, bool accepted)
    {
        var service = Service();
        var game = Assign(service);
        var step = service.OpenStep(game.GameId, Window);
        var z = service.Login("z", "pass");
        var a = service.Login("a", "pass");
        var skip = new GameReply(game.GameId, 0, "Skip");
        var first = step.Receive(z, skip);
        _clock.Now = 105;
        Assert.Same(step, service.OpenStep(game.GameId, Window * 2));
        Assert.Equal(Window, step.Window);
        _clock.Now = at;
        var second = step.Receive(a, skip);
        Assert.Equal(accepted ? ReplyStatus.Accepted : ReplyStatus.Closed, second.Status);
        Assert.Equal(StepState.Ready, step.Poll());
        _clock.Now += 100;
        Assert.Same(first, step.Receive(z, skip));
        var answers = step.TakeReady()!;
        Assert.Equal(skip, answers[0].Reply);
        Assert.Equal(accepted ? skip : null, answers[1].Reply);
        Assert.All(answers, x => Assert.Null(x.Order));
        Assert.Null(step.TakeReady());
        Assert.Equal(0, service.Games.State(game.GameId).Number);
    }

    [Fact]
    public void TimerAloneClosesAnEmptyStepWithoutReceipts()
    {
        var service = Service();
        var game = Assign(service);
        var step = service.OpenStep(game.GameId, Window);
        _clock.Now = 109;
        Assert.Equal(StepState.Waiting, step.Poll());
        _clock.Now = 110;
        Assert.Equal(StepState.Ready, step.Poll());
        var batch = step.TakeReady()!;
        Assert.Equal(2, batch.Count);
        Assert.All(batch, answer =>
        {
            Assert.Null(answer.Reply);
            Assert.Null(answer.Order);
            Assert.Equal(ReplyStatus.Closed, step.Receive(service.Login(answer.PlayerId, "pass"),
                new(game.GameId, 0, "Skip")).Status);
        });
    }

    [Fact]
    public void TimeSpentCheckingTheOrderCountsAgainstTheDeadline()
    {
        var service = Service(() => StartingFleets.Register(game =>
        {
            StartingFleets.Configure(game);
            Register("Authorization.Check", _ =>
            {
                _clock.Now = 110;
                return true;
            });
        }));
        var battle = Assign(service);
        var step = service.OpenStep(battle.GameId, Window);
        var order = new GameReply(battle.GameId, 0, "Move", battle.Fleets[0].ShipId, new());
        Assert.Equal(ReplyStatus.Closed, step.Receive(service.Login("z", "pass"), order).Status);
        Assert.All(step.TakeReady()!, answer => Assert.Null(answer.Reply));
    }

    [Fact]
    public void InvalidAddressIdentityAndOrderLeaveTheSeatFreeAndPreserveQueuedWork()
    {
        var caller = Scope;
        var service = Service();
        var game = Assign(service);
        var id = game.GameId;
        var z = service.Login("z", "pass");
        var a = service.Login("a", "pass");
        var ship = game.Fleets[0].ShipId;
        var other = game.Fleets[1].ShipId;
        var move = new PlayerOrder(z, "Move", ship);
        var before = service.Advance(id, move, move, new PlayerOrder(a, "Start", other, "Move"));
        Assert.Equal(OrderStatus.Deferred, before.Orders[1].Status);
        var step = service.OpenStep(id, Window);
        Assert.Equal(1, step.Number);
        var skip = new GameReply(id, 1, "Skip");
        Assert.Throws<UnauthorizedAccessException>(() => step.Receive(z, skip with { GameId = Guid.NewGuid() }));
        Assert.Throws<UnauthorizedAccessException>(() => step.Receive(service.Login("other", "pass"), skip));
        Assert.Throws<UnauthorizedAccessException>(() => step.Receive(Service().Login("z", "pass"), skip));
        Assert.Throws<ArgumentNullException>(() => step.Receive(null!, skip));
        Assert.Throws<ArgumentNullException>(() => step.Receive(z, null!));
        Assert.Equal(ReplyStatus.Closed, step.Receive(z, skip with { Step = 0 }).Status);
        var future = step.Receive(z, skip with { Step = 2 });
        Assert.Equal(ReplyStatus.Future, future.Status);
        Assert.Equal(1, future.ExpectedStep);
        Assert.Throws<UnauthorizedAccessException>(() => step.Receive(z, new(id, 1, "Move", other, new())));
        Assert.Throws<UnauthorizedAccessException>(() => step.Receive(z, new(id, 1, "Move", Guid.NewGuid(), new())));
        Assert.Throws<FormatException>(() => step.Receive(z, new(id, 1, "Skip", ship)));
        Assert.Throws<FormatException>(() => step.Receive(z, new(id, 1, "Game.Registry.Delete", ship, new())));
        Assert.Throws<FormatException>(() => step.Receive(z, new(id, 1, "Stop", ship, new("Refuel"))));
        Assert.Same(caller, Scope);
        Assert.Same(before, service.Games.State(id));
        Assert.Equal(ReplyStatus.Accepted, step.Receive(z, skip).Status);
        Assert.Equal(StepState.Waiting, step.Poll());
        Assert.Equal(ReplyStatus.Accepted, step.Receive(a, skip).Status);
        Assert.All(step.TakeReady()!, answer => Assert.Equal(skip, answer.Reply));
        var next = service.Advance(id);
        Assert.Equal(new Vector(2, 0), next.Positions[ship]);
        Assert.Equal(new Vector(7, 0), next.Positions[other]);
        var renewed = service.OpenStep(id, Window);
        Assert.NotSame(step, renewed);
        Assert.Equal(2, renewed.Number);
        Assert.Equal(StepState.Waiting, renewed.Poll());
        Assert.Equal(ReplyStatus.Accepted, renewed.Receive(z, new(id, 2, "Rotate", ship, new())).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RefuelChecksTheRecipientAndLimitBeforeAcceptingEitherForm(bool start)
    {
        var caller = Scope;
        var permitted = false;
        var service = Service(() => StartingFleets.Register(game =>
        {
            StartingFleets.Configure(game);
            Register("Authorization.Check", args => (string)args[1] != "ReceiveFuel" || permitted);
        }));
        var battle = Assign(service, new RuleDescriptor("Refueling", ("Capacity", "4"),
            ("MaxDistance", "1"), ("MaxAmount", "2")));
        var fleet = battle.Fleets[0];
        var step = service.OpenStep(battle.GameId, Window);
        var z = service.Login("z", "pass");
        GameReply Transfer(int amount) => new(battle.GameId, 0, start ? "Start" : "Refuel", fleet.TankerId,
            new(start ? "Refuel" : null, fleet.ShipId, amount));
        Assert.Throws<FormatException>(() => step.Receive(z, Transfer(3)));
        Assert.Throws<UnauthorizedAccessException>(() => step.Receive(z, Transfer(1)));
        Assert.Same(caller, Scope);
        permitted = true;
        var order = Transfer(2);
        var accepted = step.Receive(z, order);
        Assert.Equal(ReplyStatus.Accepted, accepted.Status);
        permitted = false;
        Assert.Same(accepted, step.Receive(z, order));
        step.Receive(service.Login("a", "pass"), new(battle.GameId, 0, "Skip"));
        var parameters = step.TakeReady()![0].Order!.Parameters;
        Assert.Equal(start ? new object[] { "Refuel", fleet.ShipId, 2 } : [fleet.ShipId, 2], parameters);
        Assert.Equal(0, service.Games.State(battle.GameId).Number);
    }

    [Fact]
    public void AnIndependentActionInOneBattleDoesNotConstructCommandsOrWakeTheOther()
    {
        var caller = Scope;
        var constructions = 0;
        var service = Service(() => BattleRules.Register("Radar", _ => () =>
        {
            var actions = Ioc.Resolve<StepActions>("Step.Action");
            actions.Register("Scan", p => p is { Amount: > 0, TargetId: null, Action: "Move" },
                p => [p.Amount!.Value]);
            Register("Game.Action.Permission", args => (string)args[0] == "Scan" ? "Rotate" : (string)args[0]);
            Register("Commands.Scan", _ =>
            {
                constructions++;
                return Ioc.Resolve<ICommand>("Commands.Empty");
            });
        }));
        var a = Assign(service);
        var b = Assign(service, new RuleDescriptor("Radar"));
        Assert.Equal(a.Fleets[0].ShipId, b.Fleets[0].ShipId);
        var first = service.OpenStep(a.GameId, Window);
        var second = service.OpenStep(b.GameId, Window);
        var z = service.Login("z", "pass");
        var rival = service.Login("a", "pass");
        var scan = new GameReply(a.GameId, 0, "Scan", a.Fleets[0].ShipId, new("Move", Amount: 4));
        Assert.Throws<FormatException>(() => first.Receive(z, scan));
        Assert.Throws<FormatException>(() => second.Receive(z, scan with { GameId = b.GameId, Parameters = new() }));
        Assert.Same(caller, Scope);
        Assert.Equal(ReplyStatus.Accepted, second.Receive(z, scan with { GameId = b.GameId }).Status);
        Assert.Equal(ReplyStatus.Accepted, second.Receive(rival, new(b.GameId, 0, "Skip")).Status);
        Assert.Equal(0, constructions);
        var batch = second.TakeReady()!;
        var order = batch[0].Order!;
        Assert.Equal([4], order.Parameters);
        Assert.Equal(OrderStatus.Executed, Assert.Single(service.Advance(b.GameId, order).Orders).Status);
        Assert.Equal(1, constructions);
        Assert.Throws<FormatException>(() => first.Receive(z, scan));
        Assert.Equal(StepState.Waiting, first.Poll());
        Assert.Equal(0, service.Games.State(a.GameId).Number);
        Assert.Equal(ReplyStatus.Accepted, first.Receive(z,
            new(a.GameId, 0, "Stop", a.Fleets[0].ShipId, new("Move"))).Status);
        _clock.Now = 110;
        Assert.Equal(["Move"], first.TakeReady()![0].Order!.Parameters);
        Assert.Same(caller, Scope);
    }

    [Fact]
    public void OldReceiversCannotAcceptOrReleaseWorkForAnAdvancedOrReplacedGame()
    {
        var service = Service();
        var game = Assign(service);
        var id = game.GameId;
        var z = service.Login("z", "pass");
        Assert.Throws<ArgumentOutOfRangeException>(() => service.OpenStep(id, TimeSpan.Zero));
        Assert.Throws<KeyNotFoundException>(() => service.OpenStep(Guid.NewGuid(), Window));
        var old = service.OpenStep(id, Window);
        service.Advance(id);
        Assert.Equal(ReplyStatus.Closed, old.Receive(z, new(id, 0, "Skip")).Status);
        Assert.Null(old.TakeReady());
        var active = service.OpenStep(id, Window);
        _clock.Now = 110;
        Assert.Equal(StepState.Ready, active.Poll());
        service.Games.Finish(id);
        service.Games.Create(id, () => StartingFleets.Configure(game));
        Assert.Equal(StepState.Closed, active.Poll());
        Assert.Null(active.TakeReady());
        Assert.Throws<UnauthorizedAccessException>(() => service.OpenStep(id, Window));
    }
}
