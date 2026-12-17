namespace SpaceBattle.Lib;

public sealed class LocalParticipation
{
    private readonly object _scope;
    private readonly object _issuer = new();
    private readonly IPlayerIdentity _identity;
    private readonly ProgramCatalog _programs = new();
    private readonly ApplicationCatalog _applications = new();
    private readonly ResultCatalog _results;

    public LocalGames Games { get; } = new(() =>
        LocalGameComposition.Register("Participation.Assignment", _ =>
            throw new UnauthorizedAccessException("This game has no assignment.")));

    public LocalParticipation(Action? configure = null)
    {
        var defaults = GameScopes.CreateCatalog();
        using (GameScopes.Enter(defaults))
        {
            var accounts = new MemoryPlayerIdentity();
            Ioc.Resolve<App.ICommand>("IoC.Register", "Participation.Identity",
                (object[] _) => accounts).Execute();
            LocalGameComposition.Register("Step.Clock", _ => TimeProvider.System);
            ProgramValidators.RegisterDefaults();
            BattleRules.RegisterDefaults();
            Matchmaking.RegisterDefaults(ReadMeetings, CanDecline);
            Ratings.RegisterDefaults();
            LocalGameComposition.Register("Participation.Statistics", args =>
                ((PlayerStatistics)args[1]).After((string)args[0], ((BattleResult)args[2]).Outcome));
            StartingFleets.Register(StartingFleets.Configure);
        }

        _scope = GameScopes.Create(defaults);
        using var entered = GameScopes.Enter(_scope);
        configure?.Invoke();
        _identity = Ioc.Resolve<IPlayerIdentity>("Participation.Identity");
        _results = new ResultCatalog((player, previous, result) =>
            Ioc.Resolve<PlayerStatistics>("Participation.Statistics", player, previous, result),
            Ioc.Resolve<IRatingSystem>("Participation.RatingSystem"));
    }

    // During configuration the service has no results yet.
    private MatchHistory ReadMeetings() => _results?.Meetings ?? new MatchHistory();

    private bool CanDecline(string playerId, MatchProposal proposal) =>
        _results.Ratings.CanDecline(playerId, proposal);

    public string Register(string login, string password)
    {
        Validate(login, password);
        using var entered = GameScopes.Enter(_scope);
        return Enroll(_identity.Register(login, password));
    }

    public PlayerContext Login(string login, string password)
    {
        Validate(login, password);
        using var entered = GameScopes.Enter(_scope);
        var id = _identity.Verify(login, password)
            ?? throw new UnauthorizedAccessException("Invalid login or password.");
        return new PlayerContext(Enroll(id), _issuer);
    }

    public string RequirePlayer(PlayerContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!ReferenceEquals(context.Issuer, _issuer))
            throw new UnauthorizedAccessException("This player context belongs to another service.");
        return context.PlayerId;
    }

    public PlayerProgramVersion UploadProgram(PlayerContext context, string language, string source)
    {
        var playerId = RequirePlayer(context);
        using var entered = GameScopes.Enter(_scope);
        var code = ProgramValidators.Validate(language, source);
        return _programs.Add(playerId, code, source);
    }

    public PlayerProgramVersion GetProgram(PlayerContext context, Guid versionId) =>
        _programs.Get(RequirePlayer(context), versionId);

    public PlayerProgramVersion? GetLatestProgram(PlayerContext context) =>
        _programs.Latest(RequirePlayer(context));

    public (BattleConfiguration Configuration, Action Configure) PrepareConfiguration(BattleConfiguration configuration)
    {
        using var entered = GameScopes.Enter(_scope);
        return BattleRules.Prepare(configuration);
    }

    public BattleApplication SubmitApplication(PlayerContext context, Guid versionId,
        params BattleConfiguration[] configurations)
    {
        var version = GetProgram(context, versionId);
        ArgumentNullException.ThrowIfNull(configurations);
        if (configurations.Length == 0)
            throw new ArgumentException("Expected at least one configuration.", nameof(configurations));
        var choices = configurations.Select(item => PrepareConfiguration(item).Configuration).ToArray();
        return _applications.Add(version, choices);
    }

    public BattleApplication GetApplication(PlayerContext context, Guid applicationId) =>
        _applications.Get(RequirePlayer(context), applicationId);

    public IReadOnlyList<BattleApplication> GetApplications(PlayerContext context) =>
        _applications.List(RequirePlayer(context));

    public void WithdrawApplication(PlayerContext context, Guid applicationId) =>
        _applications.Withdraw(RequirePlayer(context), applicationId);

    public void StopParticipation(PlayerContext context) =>
        _applications.Stop(RequirePlayer(context));

    public MatchProposal? Match()
    {
        using var entered = GameScopes.Enter(_scope);
        return _applications.Match(Ioc.Resolve<IMatchStrategy>("Participation.Match"),
            Ioc.Resolve<MatchHistory>("Participation.History"));
    }

    public MatchProposal GetProposal(PlayerContext context, Guid proposalId) =>
        _applications.Proposal(RequirePlayer(context), proposalId);

    public IReadOnlyList<MatchProposal> GetProposals(PlayerContext context) =>
        _applications.Proposals(RequirePlayer(context));

    public void ConfirmProposal(PlayerContext context, Guid proposalId) =>
        _applications.Confirm(RequirePlayer(context), proposalId);

    public void DeclineProposal(PlayerContext context, Guid proposalId)
    {
        var playerId = RequirePlayer(context);
        using var entered = GameScopes.Enter(_scope);
        _applications.Decline(playerId, proposalId,
            Ioc.Resolve<Func<string, MatchProposal, bool>>("Participation.CanDecline"));
    }

    public BattleAssignment Assign(Guid assignmentId, Guid proposalId, Guid gameId)
    {
        using var entered = GameScopes.Enter(_scope);
        return _applications.Assign(assignmentId, proposalId, gameId, CreateGame, Games.Finish);
    }

    private void CreateGame(BattleAssignment assignment)
    {
        var rules = BattleRules.Prepare(assignment.Configuration);
        var configureFleets = Ioc.Resolve<Action<BattleAssignment>>("Participation.CreateGame");
        var clock = Ioc.Resolve<TimeProvider>("Step.Clock");
        Games.Create(assignment.GameId, () =>
        {
            LocalGameComposition.Register("Participation.Assignment", _ =>
                _applications.PublishedAssignment(assignment.Id));
            LocalGameComposition.Register("Battle.Completed", _ => (Action<TickResult>)(tick =>
            {
                _results.Capture(assignment, tick);
                RetryResult(assignment.GameId);
            }));
            RegisterSteps(assignment, clock);
            rules.Configure();
            configureFleets(assignment);
        });
    }

    private void RegisterSteps(BattleAssignment assignment, TimeProvider clock)
    {
        var actions = new StepActions(assignment.Configuration);
        LocalGameComposition.Register("Step.Action", _ => actions);

        PlayerOrder? Prepare(PlayerContext context, GameReply reply)
        {
            using var entered = Games.Enter(assignment.GameId);
            var order = Ioc.Resolve<StepActions>("Step.Action").Prepare(context, reply);
            if (order is not null) PrepareOrder(assignment, order);
            return order;
        }

        StepReceiver? current = null;
        LocalGameComposition.Register("Step.Receiver", args =>
        {
            var tick = Ioc.Resolve<BattleTick>("Battle.Tick");
            tick.CheckActive();
            if (current?.Number != tick.Published.Number)
                current = new StepReceiver(assignment, tick, clock, (TimeSpan)args[0], RequirePlayer, Prepare);
            return current;
        });
    }

    public StepReceiver OpenStep(Guid gameId, TimeSpan window)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(window, TimeSpan.Zero);
        using var entered = Games.Enter(gameId);
        Ioc.Resolve<BattleAssignment>("Participation.Assignment");
        return Ioc.Resolve<StepReceiver>("Step.Receiver", window);
    }

    public TickResult Advance(Guid gameId, params PlayerOrder[] orders) =>
        Games.AdvancePrepared(gameId, () =>
        {
            var assignment = Ioc.Resolve<BattleAssignment>("Participation.Assignment");
            return orders.Select(order => PrepareOrder(assignment, order)).ToArray();
        });

    private LocalOrder PrepareOrder(BattleAssignment assignment, PlayerOrder order)
    {
        ArgumentNullException.ThrowIfNull(order);
        var player = RequirePlayer(order.Context);
        if (!assignment.Fleets.Any(fleet => fleet.PlayerId == player))
            throw new UnauthorizedAccessException("Only assigned players can issue orders.");

        var local = new LocalOrder(player, order.Action, order.ObjectId, order.Parameters.ToArray());
        LocalGameComposition.CheckOrder(local);
        return local;
    }

    public BattleResult RecordResult(Guid gameId, TickResult tick)
    {
        ArgumentNullException.ThrowIfNull(tick);
        if (!tick.Outcome.IsFinished) throw new InvalidOperationException("The battle is still in progress.");
        using var entered = GameScopes.Enter(_scope);
        return _results.Publish(gameId, tick);
    }

    public BattleResult RetryResult(Guid gameId)
    {
        using var entered = GameScopes.Enter(_scope);
        return _results.Publish(gameId);
    }

    public BattleResult GetResult(PlayerContext context, Guid gameId) =>
        _results.Get(RequirePlayer(context), gameId);

    public IReadOnlyList<BattleResult> GetHistory(PlayerContext context) =>
        _results.History(RequirePlayer(context));

    public PlayerStatistics GetStatistics(PlayerContext context) =>
        _results.Statistics(RequirePlayer(context));

    public IReadOnlyList<RatingEntry> GetRatingTable(PlayerContext context)
    {
        RequirePlayer(context);
        using var entered = GameScopes.Enter(_scope);
        return Array.AsReadOnly(_results.Ratings.Table().ToArray());
    }

    private static void Validate(string login, string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(login);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
    }

    private string Enroll(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidOperationException("The identity provider returned an empty player ID.");
        _results.Enroll(id);
        return id;
    }
}
