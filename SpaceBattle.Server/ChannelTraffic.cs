namespace SpaceBattle.Server;

public readonly record struct ChannelTraffic(long Admitted, long Busy, long Accepted,
    int PeakInput, int PeakOutput);

internal sealed class ChannelCounters
{
    private readonly object _sync = new();
    private ChannelTraffic _totals;

    internal ChannelTraffic Snapshot { get { lock (_sync) return _totals; } }

    // Reserve before taking the host lock so a busy channel can reject a frame immediately.
    internal bool TryEnter(ref int depth, int capacity)
    {
        lock (_sync)
        {
            if (depth == capacity)
            {
                _totals = _totals with { Busy = _totals.Busy + 1 };
                return false;
            }
            _totals = _totals with
            {
                Admitted = _totals.Admitted + 1,
                PeakInput = Math.Max(_totals.PeakInput, ++depth)
            };
            return true;
        }
    }

    internal void Leave(ref int depth)
    {
        lock (_sync) depth--;
    }

    internal void Accepted()
    {
        lock (_sync) _totals = _totals with { Accepted = _totals.Accepted + 1 };
    }

    internal void ObserveOutput(int depth)
    {
        lock (_sync) _totals = _totals with { PeakOutput = Math.Max(_totals.PeakOutput, depth) };
    }
}
