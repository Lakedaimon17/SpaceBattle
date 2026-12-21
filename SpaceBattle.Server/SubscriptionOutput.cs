using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;

namespace SpaceBattle.Server;

// Serialize dequeue with the write and its depth reading, never with a socket send or an await.
internal sealed class SubscriptionOutput(int capacity, ChannelCounters counters) : ChannelReader<GameMessage>
{
    private readonly Channel<GameMessage> _channel = Channel.CreateBounded<GameMessage>(capacity);

    internal bool TryWrite(GameMessage message)
    {
        lock (_channel)
        {
            if (!_channel.Writer.TryWrite(message))
            {
                counters.Overflow();
                return false;
            }
            counters.ObserveOutput(_channel.Reader.Count);
            return true;
        }
    }

    internal void Complete() => _channel.Writer.TryComplete();

    public override bool TryRead([MaybeNullWhen(false)] out GameMessage item)
    {
        lock (_channel) return _channel.Reader.TryRead(out item);
    }

    public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) =>
        _channel.Reader.WaitToReadAsync(cancellationToken);

    public override Task Completion => _channel.Reader.Completion;
    public override bool CanCount => _channel.Reader.CanCount;
    public override int Count => _channel.Reader.Count;
    public override bool CanPeek => _channel.Reader.CanPeek;
    public override bool TryPeek([MaybeNullWhen(false)] out GameMessage item) => _channel.Reader.TryPeek(out item);
}
