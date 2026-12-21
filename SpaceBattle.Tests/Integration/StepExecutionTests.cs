using SpaceBattle.Lib;

namespace SpaceBattle.Tests;

public sealed class StepExecutionTests : ScopedTest
{
    private sealed class Identity : IPlayerIdentity
    {
        public string Register(string login, string password) => login;
        public string Verify(string login, string password) => login;
    }

    private sealed class Clock : TimeProvider
    {
        public long Now { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now;
    }

    private sealed class Command(Action execute) : ICommand
    {
        public void Execute() => execute();
    }

    private static object Scope => Ioc.Resolve<object>("IoC.Scope.Current");
    private static void Register(string key, Func<object[], object> factory) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", key, factory).Execute();

    private readonly Clock _clock = new();
    private LocalParticipation Service(Action? configure = null) => new(() =>
    {
        Register("Participation.Identity", _ => new Identity());
        Register("Step.Clock", _ => _clock);
        configure?.Invoke();
    });

    private sealed class Duel
    {
        public readonly LocalParticipation Service;
        public readonly PlayerContext A, B;
        public readonly Guid Id, Ship, Target;

        public Duel(LocalParticipation service, Guid? id = null, params RuleDescriptor[] rules)
        {
            Service = service;
            A = service.Login("pilot", "pass");
            B = service.Login("opponent", "pass");
            foreach (var player in new[] { A, B })
            {
                var version = service.UploadProgram(player, "python", "pass");
                service.SubmitApplication(player, version.Id, new BattleConfiguration(2,
                    [new("Victory.LastFleet"), .. rules]));
            }
            var proposal = Assert.IsType<MatchProposal>(service.Match());
            service.ConfirmProposal(A, proposal.Id);
            service.ConfirmProposal(B, proposal.Id);
            Id = id ?? Guid.NewGuid();
            var game = service.Assign(Guid.NewGuid(), proposal.Id, Id);
            Ship = game.Fleets[0].ShipId;
            Target = game.Fleets[1].ShipId;
        }

        public StepReceiver Open() => Service.OpenStep(Id, TimeSpan.FromTicks(10));
        public ObserverFrame View => Service.Observe(Id);
        public AgentFrame Agent => Service.GetAgentState(A, Id);

        public ReplyDecision Reply(StepReceiver step, PlayerContext player, string action = "Skip",
            OrderParameters? parameters = null) =>
            step.Receive(player, action == "Skip" ? new(Id, step.Number, action) :
                new(Id, step.Number, action, player == A ? Ship : Target, parameters ?? new()));

        public ObserverFrame Play(string action = "Skip", OrderParameters? parameters = null)
        {
            var step = Open();
            Reply(step, A, action, parameters);
            Reply(step, B);
            return Assert.IsType<ObserverFrame>(Service.AdvanceStep(step));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OneTransitionUsesAssignmentOrderAndPublishesSeparateImmutableViews(bool reverse)
    {
        var caller = Scope;
        var service = Service();
        var game = new Duel(service);
        var initial = game.Agent;
        Assert.Equal(0, initial.Battle.Number);
        Assert.Same(game.View, initial.Battle);
        Assert.Equal(2, initial.Battle.Objects.Count);
        Assert.Equal([8, 0], initial.Battle.Objects[game.Target].Position.ToArray());
        Assert.Equal(game.Ship, Assert.Single(initial.Ships).Id);
        Assert.Equal(new Angle(0, 8), initial.Ships[0].Course);
        Assert.Empty(initial.Outcomes);
        Assert.Throws<UnauthorizedAccessException>(() => service.GetAgentState(service.Login("stranger", "pass"), game.Id));
        Assert.Throws<UnauthorizedAccessException>(() => service.GetAgentState(Service().Login("pilot", "pass"), game.Id));

        var step = game.Open();
        var first = reverse ? game.B : game.A;
        var second = reverse ? game.A : game.B;
        var receipt = game.Reply(step, first, "Move");
        Assert.Null(service.AdvanceStep(step));
        Assert.Same(initial, game.Agent);
        var other = game.Reply(step, second, "Move");
        var view = service.AdvanceStep(step)!;
        Assert.Equal(1, view.Number);
        Assert.Equal(game.Id, view.GameId);
        Assert.Equal([1, 0], view.Objects[game.Ship].Position.ToArray());
        Assert.Equal([7, 0], view.Objects[game.Target].Position.ToArray());
        Assert.Equal([0, 0], initial.Battle.Objects[game.Ship].Position.ToArray());
        Assert.Equal(["pilot", "opponent"], service.Games.State(game.Id).Orders.Select(x => x.Participant));
        Assert.Same(view, game.Agent.Battle);
        Assert.Same(view, game.View);
        Assert.Same(receipt, Assert.Single(service.GetAgentState(first, game.Id).Outcomes).Receipt);
        Assert.Same(other, Assert.Single(service.GetAgentState(second, game.Id).Outcomes).Receipt);
        Assert.Equal(game.Target, Assert.Single(service.GetAgentState(game.B, game.Id).Ships).Id);
        Assert.Null(service.AdvanceStep(step));
        Assert.Same(view, game.View);
        Assert.Same(caller, Scope);
    }

    [Fact]
    public void FullQueueRollsBackNestedSendsAndFuelBeforeTheNextBattleRuns()
    {
        var sends = 0;
        var peak = 0;
        var service = Service(() => BattleRules.Register("TwoSends", _ => () =>
        {
            LocalGames.LimitCommands(1, count => peak = Math.Max(peak, count));
            Register("Game.Action.Decorate", args => new Command(() =>
            {
                ((ICommand)args[2]).Execute();
                var receiver = Ioc.Resolve<SpaceBattle.Lib.Interfaces.ICommandReceiver>("Game.Queue.Receiver");
                var extra = new Command(() => sends++);
                receiver.Receive(extra);
                receiver.Receive(extra);
            }));
        }));
        var fuel = new RuleDescriptor("FuelMovement", ("Cost", "2"));
        var a = new Duel(service, null, fuel, new RuleDescriptor("TwoSends"));
        var b = new Duel(service, null, fuel);
        var step = a.Open();
        var receipt = a.Reply(step, a.A, "Move");
        Assert.Throws<InvalidOperationException>(() => a.Reply(step, a.B, "Move"));
        Assert.Null(step.ReceiptFor(a.B));
        a.Reply(step, a.B);
        service.AdvanceStep(step);
        Assert.Equal(0, a.View.Objects[a.Ship].Position[0]);
        Assert.Equal(4, Assert.Single(a.Agent.Ships).Fuel);
        Assert.Equal(new ReplyOutcome(receipt, 1, ReplyEffect.Rejected, OrderFailure.RuleRejected),
            Assert.Single(a.Agent.Outcomes));
        a.Play();
        Assert.Equal(0, sends);
        Assert.Equal(1, peak);
        b.Play("Move");
        Assert.Equal(1, b.View.Objects[b.Ship].Position[0]);
        Assert.Equal(2, Assert.Single(b.Agent.Ships).Fuel);
    }

    [Fact]
    public void ExecutionFactoryWrapsOnlyTheConfiguredBattleAndReusesOneCommand()
    {
        var caller = Scope;
        var created = 0;
        var visits = new List<long>();
        var service = Service(() => BattleRules.Register("TraceExecution", _ => () =>
            Register("Battle.Execution", args =>
            {
                created++;
                var next = (Action)args[0];
                return new Command(() =>
                {
                    visits.Add(Ioc.Resolve<long>("Battle.Time"));
                    next();
                });
            })));
        var a = new Duel(service);
        var b = new Duel(service, null, new RuleDescriptor("TraceExecution"));
        Assert.Equal(a.Ship, b.Ship);
        var step = b.Open();
        b.Reply(step, b.A, "Move");
        b.Reply(step, b.B);
        Assert.Null(service.AdvanceStepCommand(step));
        Assert.Equal([1L], visits);
        Assert.Equal(0, b.View.Objects[b.Ship].Position[0]);
        Assert.Equal(1, a.Play("Move").Objects[a.Ship].Position[0]);
        Assert.Equal([1L], visits);
        Assert.Equal(1, service.AdvanceStepCommand(step)!.Objects[b.Ship].Position[0]);
        b.Play();
        Assert.Equal([1L, 1L, 2L], visits);
        Assert.Equal(1, created);
        Assert.Same(caller, Scope);
    }

    [Theory]
    [InlineData(true, "Skip")]
    [InlineData(false, "Move")]
    public void DirectTicksCannotConsumeAnUnclaimedReply(bool viaService, string action)
    {
        var game = new Duel(Service());
        var step = game.Open();
        var before = game.View;
        var receipt = game.Reply(step, game.A, action);
        void LocalTick()
        {
            if (viaService) game.Service.Advance(game.Id);
            else game.Service.Games.Advance(game.Id);
        }

        Assert.Throws<InvalidOperationException>(LocalTick);
        Assert.Equal(StepState.Waiting, step.Poll());
        Assert.Same(receipt, game.Reply(step, game.A, action));
        game.Reply(step, game.B);
        Assert.Throws<InvalidOperationException>(LocalTick);
        Assert.Equal(StepState.Ready, step.Poll());
        Assert.Same(before, game.View);
        Assert.Equal(1, game.Service.AdvanceStep(step)!.Number);
        var outcome = Assert.Single(game.Agent.Outcomes);
        Assert.Same(receipt, outcome.Receipt);
        Assert.Equal(action == "Skip" ? ReplyEffect.Skipped : ReplyEffect.Executed, outcome.Effect);
        LocalTick();
        Assert.Equal(2, game.View.Number);
    }

    [Fact]
    public void ManuallyClaimedOrderUsesItsSingleQueueSlotOnlyOnce()
    {
        var game = new Duel(Service(() => StartingFleets.Register(assignment =>
        {
            StartingFleets.Configure(assignment);
            LocalGames.LimitCommands(1, _ => { });
        })));
        var step = game.Open();
        game.Reply(step, game.A, "Move");
        game.Reply(step, game.B);
        var order = step.TakeReady()![0].Order!;

        var tick = game.Service.Advance(game.Id, order);
        Assert.Equal(OrderStatus.Executed, Assert.Single(tick.Orders).Status);
        Assert.Equal(new Vector(1, 0), tick.Positions[game.Ship]);
    }

    [Fact]
    public void NestedNetworkEntryCannotAttachItsReceiptsToALocalTick()
    {
        var game = new Duel(Service());
        var step = game.Open();
        // An unanswered step may be superseded locally. Its deadline expires inside the tick.
        game.Service.Games.Schedule(game.Id, new Command(() =>
        {
            Assert.Null(step.TryReceive(game.A, new(game.Id, 0, "Skip"), () => true));
            Assert.Equal(0, step.AnswerCount);
            _clock.Now = step.Window.Ticks;
            Assert.Throws<InvalidOperationException>(() => game.Service.AdvanceStepCommand(step));
            Assert.Equal(StepState.Ready, step.Poll());
        }));
        game.Service.Games.Advance(game.Id);
        Assert.Empty(game.Agent.Outcomes);
        Assert.Equal(StepState.Closed, step.Poll());
    }

    [Fact]
    public void PausedStepKeepsItsBatchRechecksRightsAndQueuesLaterSignalsForTheNextTick()
    {
        var caller = Scope;
        var allowed = true;
        var service = Service(() => StartingFleets.Register(assignment =>
        {
            StartingFleets.Configure(assignment);
            Register("Authorization.Check", args => (string)args[0] != "opponent" || allowed);
        }));
        var game = new Duel(service);
        var initial = game.View;
        var step = game.Open();
        Assert.Null(service.AdvanceStepCommand(step));
        var second = game.Reply(step, game.B, "Move");
        var first = game.Reply(step, game.A, "Move");
        var events = new List<long>();
        var signal = new Command(() => events.Add(Ioc.Resolve<long>("Battle.Time")));
        service.Games.Schedule(game.Id, new Command(() =>
        {
            Assert.Throws<InvalidOperationException>(() => service.AdvanceStepCommand(step));
            Assert.Throws<InvalidOperationException>(() => service.Games.Schedule(game.Id, signal));
            signal.Execute();
        }));
        Assert.Null(service.AdvanceStepCommand(step));
        Assert.Same(caller, Scope);
        Assert.Equal(StepState.Claimed, step.Poll());
        Assert.Null(step.TakeReady());
        Assert.Null(service.AdvanceStep(step));
        Assert.Throws<InvalidOperationException>(() => service.Games.Advance(game.Id));
        Assert.Same(first, game.Reply(step, game.A, "Move"));
        allowed = false;
        service.Games.Schedule(game.Id, signal);
        Assert.Null(service.AdvanceStepCommand(step));
        Assert.Empty(events);
        Assert.Null(service.AdvanceStepCommand(step));
        Assert.Equal([1L], events);
        Assert.Same(initial, game.View);
        Assert.Equal(0, service.Games.State(game.Id).Number);
        var next = service.AdvanceStepCommand(step)!;
        Assert.Equal(1, next.Number);
        Assert.Equal(1, next.Objects[game.Ship].Position[0]);
        Assert.Equal(8, next.Objects[game.Target].Position[0]);
        Assert.Equal(["pilot", "opponent"], service.Games.State(game.Id).Orders.Select(x => x.Participant));
        Assert.Same(first, Assert.Single(game.Agent.Outcomes).Receipt);
        Assert.Equal(new ReplyOutcome(second, 1, ReplyEffect.Rejected, OrderFailure.AccessDenied),
            Assert.Single(service.GetAgentState(game.B, game.Id).Outcomes));
        Assert.Null(service.AdvanceStepCommand(step));
        game.Play();
        Assert.Equal([1L, 2L], events);
        var taken = game.Open();
        game.Reply(taken, game.A);
        game.Reply(taken, game.B);
        Assert.NotNull(taken.TakeReady());
        Assert.Null(service.AdvanceStepCommand(taken));
        Assert.Same(caller, Scope);
    }

    [Fact]
    public void ForeignStepWithIdenticalIdentifiersCannotBeClaimed()
    {
        var game = new Duel(Service());
        var foreign = new Duel(Service(), game.Id);
        var step = game.Open();
        game.Reply(step, game.A);
        game.Reply(step, game.B);
        Assert.Throws<UnauthorizedAccessException>(() => foreign.Service.AdvanceStep(step));
        Assert.Equal(StepState.Ready, step.Poll());
        Assert.Equal(0, foreign.View.Number);
        Assert.Equal(1, game.Service.AdvanceStep(step)!.Number);
    }

    [Fact]
    public void TwoSkipsRunTheReadyRepeatAndScheduledEventAndTimeoutHasNoReceipt()
    {
        var game = new Duel(Service(), null, new RuleDescriptor("Meteorites", ("Count", "1")));
        game.Play("Start", new("Move"));
        var step = game.Open();
        var skip = game.Reply(step, game.A);
        game.Reply(step, game.B);
        var next = game.Service.AdvanceStep(step)!;
        Assert.Equal(2, next.Number);
        Assert.Equal([1, 0], next.Objects[game.Ship].Position.ToArray());
        var rock = Assert.Single(next.Objects, p => p.Value.Type == "Meteorite");
        Assert.Equal([-4, 4], rock.Value.Position.ToArray());
        Assert.Equal(new ReplyOutcome(skip, 2, ReplyEffect.Skipped), Assert.Single(game.Agent.Outcomes));
        var silent = game.Open();
        _clock.Now = 10;
        var third = game.Service.AdvanceStep(silent)!;
        Assert.Equal([2, 0], third.Objects[game.Ship].Position.ToArray());
        Assert.Equal([-3, 4], third.Objects[rock.Key].Position.ToArray());
        Assert.Equal(new ReplyOutcome(null, 3, ReplyEffect.TimedOut), Assert.Single(game.Agent.Outcomes));
        Assert.Null(game.Service.AdvanceStep(silent));
    }

    [Fact]
    public void InsufficientFuelRejectsOnlyTheAcceptedMoveAndDoesNotChangePositionOrBalance()
    {
        var game = new Duel(Service(), null, new RuleDescriptor("FuelMovement", ("Cost", "4")));
        game.Play("Move");
        var before = game.Agent;
        Assert.Equal(0, Assert.Single(before.Ships).Fuel);
        var step = game.Open();
        var move = game.Reply(step, game.A, "Move");
        var turn = game.Reply(step, game.B, "Rotate");
        Assert.Equal(ReplyStatus.Accepted, move.Status);
        var after = game.Service.AdvanceStep(step)!;
        Assert.Equal(2, after.Number);
        Assert.Equal(before.Battle.Objects[game.Ship].Position.ToArray(), after.Objects[game.Ship].Position.ToArray());
        Assert.Equal(0, Assert.Single(game.Agent.Ships).Fuel);
        Assert.Equal(new ReplyOutcome(move, 2, ReplyEffect.Rejected, OrderFailure.InsufficientFuel),
            Assert.Single(game.Agent.Outcomes));
        var opponent = game.Service.GetAgentState(game.B, game.Id);
        Assert.Equal(new Angle(5, 8), Assert.Single(opponent.Ships).Course);
        Assert.Equal(new ReplyOutcome(turn, 2, ReplyEffect.Executed), Assert.Single(opponent.Outcomes));
    }

    [Fact]
    public void DeferredOrderRetainsItsReceiptAcrossTheQueueAheadOfANewOrder()
    {
        var game = new Duel(Service());
        var seed = new PlayerOrder(game.A, "Move", game.Ship);
        var one = game.Service.Advance(game.Id, seed, seed);
        Assert.Equal(OrderStatus.Deferred, one.Orders[1].Status);
        var step = game.Open();
        var receipt = game.Reply(step, game.A, "Move");
        game.Reply(step, game.B);
        game.Service.AdvanceStep(step);
        Assert.Equal(new ReplyOutcome(receipt, 2, ReplyEffect.Deferred), Assert.Single(game.Agent.Outcomes));
        Assert.Equal([2, 0], game.View.Objects[game.Ship].Position.ToArray());
        var next = game.Open();
        var rotate = game.Reply(next, game.A, "Rotate");
        game.Reply(next, game.B);
        game.Service.AdvanceStep(next);
        Assert.Collection(game.Agent.Outcomes,
            outcome => Assert.Equal(new ReplyOutcome(receipt, 3, ReplyEffect.Executed), outcome),
            outcome => Assert.Equal(new ReplyOutcome(rotate, 3, ReplyEffect.Executed), outcome));
        Assert.Equal([3, 0], game.View.Objects[game.Ship].Position.ToArray());
        Assert.Same(receipt, game.Reply(step, game.A, "Move"));
        Assert.Null(game.Service.AdvanceStep(step));
        game.Play();
        Assert.DoesNotContain(game.Agent.Outcomes, x => x.Receipt == receipt);
        Assert.Equal([3, 0], game.View.Objects[game.Ship].Position.ToArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LostAccessOrMissingObjectRejectsOnlyItsOrder(bool remove)
    {
        var allowed = true;
        object scope = null!;
        var service = Service(() => StartingFleets.Register(assignment =>
        {
            StartingFleets.Configure(assignment);
            Register("Authorization.Check", args => (string)args[0] != "pilot" || allowed);
            scope = Scope;
            Register("Battle.Evaluate", _ => BattleOutcome.InProgress);
        }));
        var game = new Duel(service);
        var step = game.Open();
        var move = game.Reply(step, game.A, "Move");
        var other = game.Reply(step, game.B, "Move");
        if (remove)
        {
            using var entered = GameScopes.Enter(scope);
            Ioc.Resolve<ICommand>("Game.Registry.Delete", game.Ship).Execute();
        }
        else allowed = false;
        var result = service.AdvanceStep(step)!;
        Assert.Equal(new ReplyOutcome(move, 1, ReplyEffect.Rejected,
            remove ? OrderFailure.MissingTarget : OrderFailure.AccessDenied), Assert.Single(game.Agent.Outcomes));
        Assert.Equal(new ReplyOutcome(other, 1, ReplyEffect.Executed),
            Assert.Single(service.GetAgentState(game.B, game.Id).Outcomes));
        Assert.Equal([7, 0], result.Objects[game.Target].Position.ToArray());
    }

    [Fact]
    public void FailureToBuildAnAcceptedActionHidesInternalDetails()
    {
        var service = Service(() => StartingFleets.Register(assignment =>
        {
            StartingFleets.Configure(assignment);
            Register("Commands.Move", _ => throw new InvalidOperationException("Internal diagnostic"));
        }));
        var game = new Duel(service);
        game.Play("Move");
        var issue = Assert.Single(game.Agent.Outcomes);
        Assert.Equal(ReplyEffect.Rejected, issue.Effect);
        Assert.Equal(OrderFailure.RuleRejected, issue.Reason);
        Assert.DoesNotContain("Internal diagnostic", issue.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACommittedHitAndFinalFrameSurviveFailedAccountingAndRetry(bool sliced)
    {
        var caller = Scope;
        var fail = true;
        var shots = 0;
        var service = Service(() =>
        {
            Register("Participation.Statistics", args =>
            {
                if (fail) throw new IOException("Storage unavailable.");
                return ((PlayerStatistics)args[1]).After((string)args[0], ((BattleResult)args[2]).Outcome);
            });
            StartingFleets.Register(assignment =>
            {
                StartingFleets.Configure(assignment);
                Register("Fire.Compose", args =>
                {
                    shots++;
                    return args[1];
                });
            });
        });
        var game = new Duel(service);
        var first = game.Play("Fire");
        var shot = Assert.Single(first.Objects, p => p.Value.Type == "Projectile").Key;
        for (var n = 2; n <= 4; n++) Assert.Empty(game.Play().Hits);
        var last = game.Open();
        game.Reply(last, game.A);
        game.Reply(last, game.B);
        if (sliced)
        {
            Assert.Null(service.AdvanceStepCommand(last));
            Assert.Equal(4, game.View.Number);
            Assert.Same(caller, Scope);
            Assert.Throws<IOException>(() => service.AdvanceStepCommand(last));
            Assert.Null(service.AdvanceStepCommand(last));
        }
        else Assert.Throws<IOException>(() => service.AdvanceStep(last));
        Assert.Same(caller, Scope);
        Assert.Throws<KeyNotFoundException>(() => service.Games.State(game.Id));
        Assert.Throws<KeyNotFoundException>(() => service.GetResult(game.A, game.Id));
        Assert.Empty(service.GetHistory(game.A));
        Assert.All(service.GetRatingTable(game.A), x => Assert.Equal(1000, x.Rating));
        var final = game.View;
        Assert.Equal(BattleOutcome.Victory(game.A.PlayerId), final.Outcome);
        Assert.Equal(5, final.Number);
        Assert.Equal(new HitEvent(game.Id, 5, 0, shot, game.Target), Assert.Single(final.Hits));
        Assert.Equal(game.Ship, Assert.Single(final.Objects).Key);
        Assert.Same(final, game.Agent.Battle);
        Assert.Empty(service.GetAgentState(game.B, game.Id).Ships);
        Assert.Throws<UnauthorizedAccessException>(() => service.GetAgentState(service.Login("third", "pass"), game.Id));
        Assert.Null(service.AdvanceStep(last));
        fail = false;
        var result = service.RetryResult(game.Id);
        Assert.Equal(final.Number, result.TickNumber);
        Assert.Equal(final.Outcome, result.Outcome);
        Assert.Same(result, service.RetryResult(game.Id));
        Assert.Same(result, Assert.Single(service.GetHistory(game.A)));
        Assert.Same(final, game.View);
        Assert.Contains(new RatingEntry(game.A.PlayerId, 1020), service.GetRatingTable(game.A));
        Assert.Contains(new RatingEntry(game.B.PlayerId, 980), service.GetRatingTable(game.A));
        Assert.Equal(1, shots);
        Assert.Single(first.Objects, p => p.Value.Type == "Projectile");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AContactWithoutACommittedHitDoesNotProduceAHitEvent(bool rollBack)
    {
        var attempts = 0;
        var service = Service(() => StartingFleets.Register(assignment =>
        {
            StartingFleets.Configure(assignment);
            if (rollBack)
            {
                Register("Battle.Hit", args => new Command(() =>
                {
                    attempts++;
                    Ioc.Resolve<ICommand>("Game.Registry.Delete", args[1]).Execute();
                    throw new InvalidOperationException("Failed after removal.");
                }));
                Register("ExceptionHandler", _ => Ioc.Resolve<ICommand>("Commands.Empty"));
            }
            else ContactReactions.Register("Projectile", "Ship", _ => new Command(() => attempts++));
        }));
        var game = new Duel(service);
        var shot = Assert.Single(game.Play("Fire").Objects, p => p.Value.Type == "Projectile").Key;
        for (var i = 0; i < 4; i++) game.Play();
        Assert.Equal(1, attempts);
        Assert.Empty(game.View.Hits);
        Assert.Equal(BattleOutcome.InProgress, game.View.Outcome);
        Assert.Contains(game.Target, game.View.Objects.Keys);
        Assert.Contains(shot, game.View.Objects.Keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedProjectionAfterAHitKeepsThePreviousTickAndDoesNotStopTheNeighbor(bool sliced)
    {
        var caller = Scope;
        var service = Service(() => BattleRules.Register("BrokenView", _ => () =>
            Register("Step.Projection", args =>
            {
                var frame = StepProjection.Capture((BattleAssignment)args[0], (TickResult)args[1],
                    (IReadOnlyList<StepAnswer>)args[2]);
                if (frame.Observer.Hits.Length > 0) throw new IOException("Cannot project this hit.");
                return frame;
            })));
        var normal = new Duel(service);
        var broken = new Duel(service, null, new RuleDescriptor("BrokenView"));
        Assert.Equal(normal.Ship, broken.Ship);
        broken.Play("Fire");
        for (var i = 0; i < 3; i++) broken.Play();
        var previous = broken.Agent;
        var local = service.Games.State(broken.Id);
        Assert.Equal(4, previous.Battle.Number);
        if (sliced)
        {
            var last = broken.Open();
            broken.Reply(last, broken.A);
            broken.Reply(last, broken.B);
            Assert.Null(service.AdvanceStepCommand(last));
            Assert.Same(previous, broken.Agent);
            Assert.Same(caller, Scope);
            normal.Play("Fire");
            Assert.Throws<IOException>(() => service.AdvanceStepCommand(last));
            Assert.Equal(StepState.Closed, last.Poll());
            Assert.Throws<InvalidOperationException>(() => service.Games.Schedule(broken.Id, new Command(() => { })));
        }
        else Assert.Throws<IOException>(() => broken.Play());
        Assert.Same(caller, Scope);
        Assert.Same(previous, broken.Agent);
        Assert.Same(local, service.Games.State(broken.Id));
        Assert.Empty(broken.View.Hits);
        Assert.Contains(broken.Target, broken.View.Objects.Keys);
        Assert.Throws<InvalidOperationException>(() => broken.Open());
        Assert.Throws<KeyNotFoundException>(() => service.RetryResult(broken.Id));
        Assert.Empty(service.GetHistory(broken.A));
        if (!sliced) normal.Play("Fire");
        for (var i = 0; i < 4; i++) normal.Play();
        Assert.Single(normal.View.Hits);
        Assert.Equal(normal.Id, Assert.Single(service.GetHistory(broken.A)).GameId);
        Assert.Same(previous, broken.Agent);
        Assert.Same(caller, Scope);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HandledFailureAfterMovementRollsBackBothPositionAndFuelBeforePublishing(bool sliced)
    {
        var changed = false;
        var service = Service(() => StartingFleets.Register(assignment =>
        {
            StartingFleets.Configure(assignment);
            Register("Game.Action.Decorate", args => new Command(() =>
            {
                ((ICommand)args[2]).Execute();
                var ship = (IDictionary<string, object>)args[0];
                changed = (int)ship["Fuel"] == 2 && (Vector)ship["Position"] == new Vector(1, 0);
                throw new IOException("After both writes.");
            }));
            Register("ExceptionHandler", _ => Ioc.Resolve<ICommand>("Commands.Empty"));
        }));
        var game = new Duel(service, null, new RuleDescriptor("FuelMovement", ("Cost", "2")));
        if (sliced)
        {
            var previous = game.Agent;
            var step = game.Open();
            game.Reply(step, game.A, "Move");
            game.Reply(step, game.B);
            Assert.Null(service.AdvanceStepCommand(step));
            Assert.True(changed);
            Assert.Same(previous, game.Agent);
            Assert.Equal(1, service.AdvanceStepCommand(step)!.Number);
        }
        else game.Play("Move");
        Assert.True(changed);
        Assert.Equal([0, 0], game.View.Objects[game.Ship].Position.ToArray());
        Assert.Equal(4, Assert.Single(game.Agent.Ships).Fuel);
        Assert.Equal(ReplyEffect.Rejected, Assert.Single(game.Agent.Outcomes).Effect);
    }

    [Fact]
    public void AnUnaddressedRegistryEntryAndANeutralShipDoNotExposePrivateState()
    {
        var hidden = Guid.NewGuid();
        var neutral = Guid.NewGuid();
        var service = Service(() => StartingFleets.Register(assignment =>
        {
            StartingFleets.Configure(assignment);
            Ioc.Resolve<ICommand>("Game.Registry.Add", hidden, new Dictionary<string, object>
            {
                ["Position"] = new Vector(0, 12), ["Secret"] = "hidden"
            }).Execute();
            Ioc.Resolve<ICommand>("Game.Registry.Add", neutral, new Dictionary<string, object>
            {
                ["Position"] = new Vector(0, 16), ["Type"] = "Ship", ["Fleet"] = "neutral",
                ["Owner"] = Guid.Empty, ["Ammo"] = 8, ["Radius"] = .25
            }).Execute();
        }));
        var game = new Duel(service);
        Assert.DoesNotContain(hidden, game.View.Objects.Keys);
        Assert.Equal("Ship", game.View.Objects[neutral].Type);
        Assert.Equal(game.Ship, Assert.Single(game.Agent.Ships).Id);
        Assert.Equal(3, game.Agent.Ships[0].Ammo);
        Assert.Equal(game.Target, Assert.Single(service.GetAgentState(game.B, game.Id).Ships).Id);
    }

    [Fact]
    public void LosingTheRecipientGrantAfterAcceptanceRejectsOnlyTheTransfer()
    {
        var allowed = true;
        var service = Service(() => StartingFleets.Register(assignment =>
        {
            StartingFleets.Configure(assignment);
            Register("Authorization.Check", args => (string)args[1] != "ReceiveFuel" || allowed);
        }));
        var game = new Duel(service, null, new RuleDescriptor("Refueling", ("Capacity", "4"),
            ("MaxDistance", "1"), ("MaxAmount", "2")));
        var tanker = Assert.Single(game.Agent.Ships, s => s.Id != game.Ship);
        var step = game.Open();
        var transfer = step.Receive(game.A, new(game.Id, 0, "Refuel", tanker.Id, new(null, game.Ship, 1)));
        game.Reply(step, game.B, "Move");
        allowed = false;
        var view = service.AdvanceStep(step)!;
        Assert.Equal(new ReplyOutcome(transfer, 1, ReplyEffect.Rejected, OrderFailure.AccessDenied),
            Assert.Single(game.Agent.Outcomes));
        Assert.Equal(4, Assert.Single(game.Agent.Ships, s => s.Id == tanker.Id).Fuel);
        Assert.Equal(2, Assert.Single(game.Agent.Ships, s => s.Id == game.Ship).Fuel);
        Assert.Equal([7, 0], view.Objects[game.Target].Position.ToArray());
    }
}
