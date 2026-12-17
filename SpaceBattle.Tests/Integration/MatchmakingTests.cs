using SpaceBattle.Lib;

namespace SpaceBattle.Tests;

public sealed class MatchmakingTests : ScopedTest
{
    private static object Scope => Ioc.Resolve<object>("IoC.Scope.Current");
    private static BattleConfiguration Rules(int cost = 1, int fleets = 2) =>
        new(fleets, [new("Victory.LastFleet"), new("FuelMovement", ("Cost", cost.ToString()))]);

    private sealed class Identity : IPlayerIdentity
    {
        public string Register(string login, string password) => throw new NotSupportedException();
        public string Verify(string login, string password) => login;
    }

    private sealed class Strategy(Func<IReadOnlyList<BattleApplication>, MatchHistory, MatchCandidate?> select)
        : IMatchStrategy
    {
        public MatchCandidate? Select(IReadOnlyList<BattleApplication> applications, MatchHistory history) =>
            select(applications, history);
    }

    private static LocalParticipation Create(Action? configure = null) => new(() =>
    {
        Ioc.Resolve<App.ICommand>("IoC.Register", "Participation.Identity", (object[] _) => new Identity()).Execute();
        configure?.Invoke();
    });

    private static BattleApplication Add(LocalParticipation service, string name, params BattleConfiguration[] choices)
    {
        var player = service.Login(name, "pass");
        var version = service.UploadProgram(player, "python", "pass");
        return service.SubmitApplication(player, version.Id, choices.Length == 0 ? [Rules()] : choices);
    }

    private static MatchProposal Expect(LocalParticipation service, params BattleApplication[] roster)
    {
        var result = Assert.IsType<MatchProposal>(service.Match());
        Assert.Equal(roster.Select(a => a.Id), result.Applications.Select(a => a.Id));
        Assert.Equal(ProposalStatus.Pending, result.Status);
        Assert.Empty(result.ConfirmedPlayers);
        return result;
    }

    [Fact]
    public void RealPlayersConfirmOneVersionAndOneSharedConfigurationExactlyOnce()
    {
        var caller = Scope;
        var service = new LocalParticipation();
        service.Register("a", "pass");
        service.Register("b", "pass");
        var one = service.Login("a", "pass");
        var two = service.Login("b", "pass");
        var a = Add(service, "a", Rules(1), Rules(2));
        var b = Add(service, "b", Rules(3), Rules(2));
        service.UploadProgram(one, "python", "pass # v2");
        var proposal = Expect(service, a, b);
        Assert.NotEqual(Guid.Empty, proposal.Id);
        Assert.Equal(Rules(2), proposal.Configuration);
        Assert.Equal(a.ProgramVersionId, proposal.Applications[0].ProgramVersionId);
        Assert.Throws<NotSupportedException>(() => ((IList<BattleApplication>)proposal.Applications).Clear());
        Assert.Null(service.Match());
        service.ConfirmProposal(one, proposal.Id);
        var afterFirstVote = service.GetProposal(two, proposal.Id);
        service.ConfirmProposal(one, proposal.Id);
        var partial = service.GetProposal(two, proposal.Id);
        Assert.Equal(afterFirstVote, partial);
        Assert.Equal(one.PlayerId, Assert.Single(partial.ConfirmedPlayers));
        Assert.Equal(ProposalStatus.Pending, partial.Status);
        service.ConfirmProposal(two, proposal.Id);
        service.ConfirmProposal(two, proposal.Id);
        var agreed = Assert.Single(service.GetProposals(one));
        Assert.Equal(ProposalStatus.Confirmed, agreed.Status);
        Assert.True(agreed.ConfirmedPlayers.SetEquals([one.PlayerId, two.PlayerId]));
        Assert.Empty(proposal.ConfirmedPlayers);
        Assert.Single(partial.ConfirmedPlayers);
        Assert.Null(service.Match());
        Assert.Same(caller, Scope);
    }

    [Fact]
    public void EmptyIncompatibleAndSameOwnerRequestsCannotFormABattle()
    {
        var service = Create();
        Assert.Null(service.Match());
        Add(service, "a");
        Add(service, "a");
        Add(service, "b", Rules(2));
        Add(service, "c", Rules(1, 3));
        Add(service, "d", Rules(1, int.MaxValue));
        Assert.Null(service.Match());
    }

    [Fact]
    public void OneRequestCanAcceptSeveralFleetSizesWithoutMixingThem()
    {
        var service = Create();
        var a = Add(service, "a", Rules(1, 3), Rules(2));
        var b = Add(service, "b", Rules(2));
        var proposal = Expect(service, a, b);
        Assert.Equal(Rules(2), proposal.Configuration);
    }

    [Fact]
    public void PairwiseCompatibilityDoesNotReplaceOneCommonConfigurationForThreeFleets()
    {
        var service = Create();
        var x = Rules(1, 3);
        var y = Rules(2, 3);
        var z = Rules(3, 3);
        var a = Add(service, "a", x, y);
        var b = Add(service, "b", y, z);
        Add(service, "c", x, z);
        Assert.Null(service.Match());
        var d = Add(service, "d", z, x, y);
        var proposal = Expect(service, a, b, d);
        Assert.Equal(y, proposal.Configuration);
        service.ConfirmProposal(service.Login("b", "pass"), proposal.Id);
        service.ConfirmProposal(service.Login("a", "pass"), proposal.Id);
        var last = service.Login("d", "pass");
        Assert.Equal(ProposalStatus.Pending, service.GetProposal(last, proposal.Id).Status);
        service.ConfirmProposal(last, proposal.Id);
        Assert.Equal(ProposalStatus.Confirmed, service.GetProposal(last, proposal.Id).Status);
    }

    [Theory]
    [InlineData("b", "c")]
    [InlineData("c", "b")]
    public void FewerPreviousMeetingsWinRegardlessOfPairOrder(string frequent, string expected)
    {
        var history = new MatchHistory(("a", "b"), ("c", "a"), (frequent, "a"));
        var service = Create(() => Matchmaking.RegisterHistory(() => history));
        var a = Add(service, "a", Rules(1), Rules(2));
        var b = Add(service, "b", Rules(1));
        var c = Add(service, "c", Rules(2));
        Expect(service, a, expected == "b" ? b : c);
        Assert.Equal(2, history.Meetings("a", frequent));
        Assert.Equal(0, history.Meetings("b", "c"));
    }

    [Fact]
    public void GlobalMinimumIncludesEveryPairAndCanExcludeTheOldestRequest()
    {
        var service = Create(() => Matchmaking.RegisterHistory(() =>
            new MatchHistory(("a", "b"), ("a", "c"), ("a", "d"), ("b", "c"))));
        var group = Rules(2, 3);
        Add(service, "a", group);
        var b = Add(service, "b", group);
        var c = Add(service, "c", group);
        var d = Add(service, "d", group);
        Expect(service, b, c, d);
    }

    [Fact]
    public void SubmissionOrderBreaksTiesBeforeChoiceOrder()
    {
        var service = Create();
        var x = Rules(2);
        var y = Rules(1);
        var a = Add(service, "z", x, y, y);
        var b = Add(service, "y", y);
        Add(service, "x", x);
        Assert.Equal(y, Expect(service, a, b).Configuration);
        var another = Create();
        var first = Add(another, "z", x, y);
        var second = Add(another, "a", y, x);
        Assert.Equal(x, Expect(another, first, second).Configuration);
    }

    [Fact]
    public void DeclineKeepsApplicationsButExcludesTheSameIdsEvenWithDifferentRules()
    {
        var service = Create(() => Matchmaking.RegisterDeclinePolicy((_, _) => true));
        var one = service.Login("a", "pass");
        var two = service.Login("b", "pass");
        var a = Add(service, "a", Rules(1), Rules(2));
        var b = Add(service, "b", Rules(1), Rules(2));
        var declined = Expect(service, a, b);
        service.ConfirmProposal(one, declined.Id);
        service.DeclineProposal(two, declined.Id);
        Assert.Equal(ProposalStatus.Declined, service.GetProposal(one, declined.Id).Status);
        Assert.Equal(ApplicationStatus.Active, service.GetApplication(one, a.Id).Status);
        Assert.Equal(ApplicationStatus.Active, service.GetApplication(two, b.Id).Status);
        Assert.Null(service.Match());
        Assert.Throws<InvalidOperationException>(() => service.ConfirmProposal(one, declined.Id));
        Assert.Throws<InvalidOperationException>(() => service.DeclineProposal(two, declined.Id));
        var c = Add(service, "c", Rules(2));
        var next = Expect(service, a, c);
        Assert.NotEqual(declined.Id, next.Id);
        service.WithdrawApplication(one, a.Id);
        Assert.Equal(ProposalStatus.Cancelled, service.GetProposal(one, next.Id).Status);
        Assert.Equal(ProposalStatus.Declined, service.GetProposal(one, declined.Id).Status);
        service.StopParticipation(service.Login("c", "pass"));
        var replacement = Add(service, "a");
        Expect(service, b, replacement);
    }

    [Fact]
    public void WithdrawalInvalidatesAllVotesAndReleasesTheRemainingParticipants()
    {
        var service = Create();
        var one = service.Login("a", "pass");
        var two = service.Login("b", "pass");
        var a = Add(service, "a");
        var b = Add(service, "b");
        var first = Expect(service, a, b);
        service.ConfirmProposal(one, first.Id);
        service.ConfirmProposal(two, first.Id);
        service.WithdrawApplication(two, b.Id);
        Assert.Equal(ProposalStatus.Cancelled, service.GetProposal(one, first.Id).Status);
        var replacement = Add(service, "b");
        var next = Expect(service, a, replacement);
        Assert.NotEqual(first.Id, next.Id);
        Assert.Throws<InvalidOperationException>(() => service.ConfirmProposal(one, first.Id));
        Assert.Empty(service.GetProposal(one, next.Id).ConfirmedPlayers);
    }

    [Fact]
    public void StoppingCancelsAllOpenProposalsWithoutAffectingOtherPlayers()
    {
        var service = Create();
        var a = Add(service, "a");
        var b = Add(service, "b");
        var other = Add(service, "a");
        var c = Add(service, "c");
        var first = Expect(service, a, b);
        var second = Expect(service, other, c);
        var d = Add(service, "d");
        var e = Add(service, "e");
        var unaffected = Expect(service, d, e);
        var player = service.Login("a", "pass");
        service.StopParticipation(player);
        service.StopParticipation(player);
        Assert.Equal(2, service.GetProposals(player).Count);
        Assert.Equal(ProposalStatus.Cancelled, service.GetProposal(player, first.Id).Status);
        Assert.Equal(ProposalStatus.Cancelled, service.GetProposal(player, second.Id).Status);
        Assert.Equal(ProposalStatus.Pending, service.GetProposal(service.Login("d", "pass"), unaffected.Id).Status);
        Expect(service, b, c);
        Assert.Null(service.Match());
    }

    [Fact]
    public void OnlyParticipantsFromTheIssuingServiceCanReadConfirmOrDecline()
    {
        var service = Create();
        var a = Add(service, "a");
        var b = Add(service, "b");
        var proposal = Expect(service, a, b);
        var outsider = service.Login("c", "pass");
        var foreign = Create().Login("a", "pass");
        Assert.Empty(service.GetProposals(outsider));
        Assert.Throws<UnauthorizedAccessException>(() => service.GetProposals(foreign));
        foreach (var other in new[] { outsider, foreign })
        {
            Assert.Throws<UnauthorizedAccessException>(() => service.GetProposal(other, proposal.Id));
            Assert.Throws<UnauthorizedAccessException>(() => service.ConfirmProposal(other, proposal.Id));
            Assert.Throws<UnauthorizedAccessException>(() => service.DeclineProposal(other, proposal.Id));
        }
        var owner = service.Login("a", "pass");
        Assert.Throws<KeyNotFoundException>(() => service.GetProposal(owner, Guid.Empty));
        Assert.Empty(service.GetProposal(owner, proposal.Id).ConfirmedPlayers);
    }

    [Fact]
    public void StrategyAndHistoryAreLocalAndAnExceptionLeavesTheQueueUntouched()
    {
        var caller = Scope;
        var normal = Create();
        bool fail = true;
        int reads = 0;
        var custom = Create(() =>
        {
            var owner = Scope;
            Matchmaking.RegisterHistory(() =>
            {
                reads++;
                return new MatchHistory(("a", "c"));
            });
            Matchmaking.Register(new Strategy((items, history) =>
            {
                Assert.Same(owner, Scope);
                Assert.Equal(1, history.Meetings("c", "a"));
                Assert.Throws<NotSupportedException>(() => ((IList<BattleApplication>)items).Clear());
                if (fail) throw new FormatException("Invalid strategy.");
                return new MatchCandidate([items[0].Id, items[2].Id], Rules());
            }));
        });
        var a = Add(custom, "a");
        Add(custom, "b");
        var c = Add(custom, "c");
        Assert.Throws<FormatException>(() => custom.Match());
        Assert.Same(caller, Scope);
        Assert.Empty(custom.GetProposals(custom.Login("a", "pass")));
        var first = Add(normal, "a");
        var second = Add(normal, "b");
        Add(normal, "c");
        Expect(normal, first, second);
        fail = false;
        Expect(custom, a, c);
        Assert.Equal(2, reads);
        Assert.Same(caller, Scope);
    }

    [Fact]
    public void IncorrectStrategyCannotPublishAnInvalidOccupiedOrDeclinedRoster()
    {
        MatchCandidate? answer = null;
        var service = Create(() =>
        {
            Matchmaking.RegisterDeclinePolicy((_, _) => true);
            Matchmaking.Register(new Strategy((_, _) => answer));
        });
        var a = Add(service, "a");
        var same = Add(service, "a");
        var b = Add(service, "b");
        var c = Add(service, "c", Rules(2));
        MatchProposal? Try(BattleConfiguration config, params Guid[] ids)
        {
            answer = new MatchCandidate(ids, config);
            return service.Match();
        }
        Assert.Null(Try(Rules(), a.Id));
        Assert.Null(Try(Rules(), a.Id, Guid.NewGuid()));
        Assert.Null(Try(Rules(), a.Id, a.Id));
        Assert.Null(Try(Rules(), a.Id, same.Id));
        Assert.Null(Try(Rules(), a.Id, c.Id));
        Assert.Null(Try(Rules(2), a.Id, b.Id));
        var one = service.Login("a", "pass");
        Assert.Empty(service.GetProposals(one));
        var proposal = Assert.IsType<MatchProposal>(Try(Rules(), a.Id, b.Id));
        Assert.Null(Try(Rules(), same.Id, b.Id));
        service.DeclineProposal(one, proposal.Id);
        Assert.Null(Try(Rules(), b.Id, a.Id));
        Assert.Single(service.GetProposals(one));
    }

    [Fact]
    public void WithdrawalWhileStrategyRunsCannotPublishAStaleCandidate()
    {
        Action withdraw = null!;
        var service = Create(() => Matchmaking.Register(new Strategy((items, _) =>
        {
            var otherThread = new Thread(() => withdraw());
            otherThread.Start();
            Assert.True(otherThread.Join(TimeSpan.FromSeconds(5)), "Selection blocked withdrawal.");
            return new MatchCandidate([items[0].Id, items[1].Id], Rules());
        })));
        var a = Add(service, "a");
        Add(service, "b");
        var one = service.Login("a", "pass");
        withdraw = () => service.WithdrawApplication(one, a.Id);
        Assert.Null(service.Match());
        Assert.Empty(service.GetProposals(one));
        Assert.Equal(ApplicationStatus.Withdrawn, service.GetApplication(one, a.Id).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NestedSelectionCannotPublishTheSameRosterTwice(bool decline)
    {
        Action duringSelection = () => { };
        var service = Create(() =>
        {
            Matchmaking.RegisterDeclinePolicy((_, _) => true);
            Matchmaking.Register(new Strategy((items, _) =>
            {
                duringSelection();
                return new MatchCandidate([items[0].Id, items[1].Id], Rules());
            }));
        });
        var a = Add(service, "a");
        var b = Add(service, "b");
        var one = service.Login("a", "pass");
        duringSelection = () =>
        {
            duringSelection = () => { };
            var inner = Expect(service, a, b);
            if (decline) service.DeclineProposal(one, inner.Id);
        };
        Assert.Null(service.Match());
        Assert.Single(service.GetProposals(one));
    }

    [Fact]
    public void DeclinePolicyChecksMembershipAndRestoresCallerOnFailure()
    {
        var caller = Scope;
        int calls = 0;
        var service = Create(() => Matchmaking.RegisterDeclinePolicy((id, proposal) =>
        {
            Assert.NotSame(caller, Scope);
            Assert.Equal(ProposalStatus.Pending, proposal.Status);
            calls++;
            return id == "b";
        }));
        var a = Add(service, "a");
        var b = Add(service, "b");
        var proposal = Expect(service, a, b);
        var one = service.Login("a", "pass");
        var two = service.Login("b", "pass");
        Assert.Throws<UnauthorizedAccessException>(() => service.DeclineProposal(service.Login("c", "pass"), proposal.Id));
        Assert.Throws<UnauthorizedAccessException>(() => service.DeclineProposal(one, proposal.Id));
        Assert.Equal(ProposalStatus.Pending, service.GetProposal(two, proposal.Id).Status);
        Assert.Same(caller, Scope);
        service.DeclineProposal(two, proposal.Id);
        Assert.Equal(ProposalStatus.Declined, service.GetProposal(one, proposal.Id).Status);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void WithdrawalDuringDeclinePolicyCannotBeOverwritten()
    {
        Action cancel = null!;
        var service = Create(() => Matchmaking.RegisterDeclinePolicy((_, _) =>
        {
            cancel();
            return true;
        }));
        var a = Add(service, "a");
        var b = Add(service, "b");
        var proposal = Expect(service, a, b);
        var one = service.Login("a", "pass");
        cancel = () => service.WithdrawApplication(one, a.Id);
        Assert.Throws<InvalidOperationException>(() => service.DeclineProposal(one, proposal.Id));
        Assert.Equal(ProposalStatus.Cancelled, service.GetProposal(one, proposal.Id).Status);
    }

    [Fact]
    public void InvalidRegistrationsFailDuringSetupAndRestoreTheCaller()
    {
        var caller = Scope;
        Assert.Throws<ArgumentNullException>(() => Create(() => Matchmaking.Register(null!)));
        Assert.Throws<ArgumentNullException>(() => Create(() => Matchmaking.RegisterHistory(null!)));
        Assert.Throws<ArgumentNullException>(() => Create(() => Matchmaking.RegisterDeclinePolicy(null!)));
        Assert.Same(caller, Scope);
    }
}
