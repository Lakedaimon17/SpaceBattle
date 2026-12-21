using System.Collections.Immutable;
using System.Threading.Channels;
using SpaceBattle.Lib;

namespace SpaceBattle.Server;

public enum GameRole { Agent, Observer }
public enum GameMessageType { State, Request, Receipt, Error }

public sealed record GameMessage(GameMessageType Type, Guid GameId, long Step,
    ObserverFrame? Battle = null, ImmutableArray<AgentShip>? Ships = null,
    ImmutableArray<ReplyOutcome>? Outcomes = null, long? RemainingMs = null,
    ReplyDecision? Receipt = null, string? Code = null)
{
    public int Version { get; } = 1;
}

public sealed class GameChannelOptions
{
    public TimeSpan Window { get; }
    public int Capacity { get; }
    public int ReceiptSteps { get; }
    public int InputCapacity { get; }
    public int RouterCapacity { get; }
    public int WorkerCapacity { get; }
    public int CommandCapacity { get; }
    public int ReadyCapacity { get; }
    public TimeProvider Clock { get; }

    public GameChannelOptions(TimeSpan? window = null, int capacity = 64, TimeProvider? clock = null,
        int receiptSteps = 64, int inputCapacity = 8, int routerCapacity = 128,
        int workerCapacity = 64, int commandCapacity = 64, int readyCapacity = 64)
    {
        Window = window ?? TimeSpan.FromSeconds(30);
        ArgumentOutOfRangeException.ThrowIfLessThan(Window, TimeSpan.FromMilliseconds(1));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Window.TotalMilliseconds, uint.MaxValue - 1d);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 2); // Initial state and request.
        ArgumentOutOfRangeException.ThrowIfLessThan(receiptSteps, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(inputCapacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(routerCapacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(workerCapacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(commandCapacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(readyCapacity, 1);
        RouterCapacity = routerCapacity;
        WorkerCapacity = workerCapacity;
        CommandCapacity = commandCapacity;
        ReadyCapacity = readyCapacity;
        InputCapacity = inputCapacity;
        ReceiptSteps = receiptSteps;
        Capacity = capacity;
        Clock = clock ?? TimeProvider.System;
    }
}

public interface IGameSubscription : IDisposable
{
    ChannelReader<GameMessage> Messages { get; }
    CancellationToken Disconnected { get; }
    void Submit(GameReply reply);
    void InvalidMessage();
}
