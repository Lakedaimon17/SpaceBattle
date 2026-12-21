namespace SpaceBattle.Lib;

public enum ReplyStatus { Accepted, Conflict, Closed, Future }
public enum StepState { Waiting, Ready, Claimed, Closed }

public sealed record ReplyDecision(Guid GameId, long Step, string PlayerId, ReplyStatus Status, long ExpectedStep);

// Null Reply means silence at the deadline. An explicit Skip has a reply but no order.
public sealed class StepAnswer
{
    private readonly PlayerOrder? _order;
    public string PlayerId { get; }
    public GameReply? Reply { get; }
    public ReplyDecision? Receipt { get; }
    public PlayerOrder? Order => Copy(_order);

    internal StepAnswer(string playerId, GameReply? reply, PlayerOrder? order, ReplyDecision? receipt)
    {
        PlayerId = playerId;
        Reply = reply;
        Receipt = receipt;
        _order = Copy(order);
    }

    private static PlayerOrder? Copy(PlayerOrder? order) =>
        order is null ? null : order with { Parameters = order.Parameters.ToArray() };
}

// The game owner serializes Receive, Poll and TakeReady, just like LocalGames.Advance.
public sealed class StepReceiver
{
    private readonly BattleTick _tick;
    private readonly TimeProvider _clock;
    private readonly long _start;
    private readonly Func<PlayerContext, string> _identify;
    private readonly Func<PlayerContext, GameReply, PlayerOrder?> _prepare;
    private readonly Dictionary<string, int> _seats;
    private readonly string[] _players;
    private readonly StepAnswer?[] _answers;
    private int _missing;
    private StepState _state;

    public Guid GameId { get; }
    public long Number { get; }
    public bool AllAnswered => _missing == 0;
    public int AnswerCount => _answers.Length - _missing;
    public TimeSpan Window { get; }
    public TimeSpan Remaining => TimeSpan.FromTicks(Math.Max(0, (Window - _clock.GetElapsedTime(_start)).Ticks));

    public ReplyDecision? ReceiptFor(PlayerContext context) =>
        _answers[Seat(_identify(context))]?.Receipt;

    private int Seat(string player) => _seats.TryGetValue(player, out var seat)
        ? seat : throw new UnauthorizedAccessException("Not a participant of the addressed battle.");

    internal StepReceiver(BattleAssignment game, BattleTick tick, TimeProvider clock, TimeSpan window,
        Func<PlayerContext, string> identify, Func<PlayerContext, GameReply, PlayerOrder?> prepare)
    {
        GameId = game.GameId;
        Number = tick.Published.Number;
        _tick = tick;
        _identify = identify;
        _prepare = prepare;
        _players = game.Fleets.Select(f => f.PlayerId).ToArray();
        _seats = _players.Select((id, index) => (id, index)).ToDictionary(p => p.id, p => p.index);
        _missing = _players.Length;
        _answers = new StepAnswer?[_missing];
        Window = window;
        _clock = clock;
        _start = clock.GetTimestamp();
    }

    internal bool BelongsTo(BattleTick tick) => ReferenceEquals(_tick, tick);

    public StepState Poll()
    {
        if (_tick.Stopped || _tick.Published.Number != Number) return StepState.Closed;
        if (_state == StepState.Waiting && _clock.GetElapsedTime(_start) >= Window)
            _state = StepState.Ready;
        return _state;
    }

    public ReplyDecision Receive(PlayerContext context, GameReply reply) =>
        TryReceive(context, reply, static () => true)
            ?? throw new InvalidOperationException("Game command queue is full.");

    // Null means the owner could not reserve work. The seat remains available for retry.
    public ReplyDecision? TryReceive(PlayerContext context, GameReply reply, Func<bool> reserveReady)
    {
        ArgumentNullException.ThrowIfNull(reply);
        var player = _identify(context);
        if (reply.GameId != GameId)
            throw new UnauthorizedAccessException("Not a participant of the addressed battle.");

        var seat = Seat(player);
        ReplyDecision Decide(ReplyStatus status) => new(GameId, reply.Step, player, status, Number);
        var state = Poll();
        if (reply.Step < Number) return Decide(ReplyStatus.Closed);
        if (reply.Step > Number) return Decide(ReplyStatus.Future);
        if (_answers[seat] is { } previous)
            return previous.Reply == reply ? previous.Receipt! : Decide(ReplyStatus.Conflict);
        if (state != StepState.Waiting) return Decide(ReplyStatus.Closed);

        var order = _prepare(context, reply);
        // Reading the clock at commit also covers a slow authorization check.
        if (Poll() != StepState.Waiting) return Decide(ReplyStatus.Closed);
        if (!_tick.TryReserve(order, reserveReady)) return null;
        var receipt = Decide(ReplyStatus.Accepted);
        _answers[seat] = new StepAnswer(player, reply, order, receipt);
        if (--_missing == 0) _state = StepState.Ready;
        return receipt;
    }

    public IReadOnlyList<StepAnswer>? TakeReady()
    {
        if (Poll() != StepState.Ready) return null;
        var batch = _players.Select((player, i) =>
            _answers[i] ?? new StepAnswer(player, null, null, null)).ToArray();
        _state = StepState.Claimed;
        _tick.ClaimAnswers();
        return Array.AsReadOnly(batch);
    }
}
