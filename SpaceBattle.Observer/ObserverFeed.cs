using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace SpaceBattle.Observer;

// The viewer understands only the public fields of a v1 state.
internal sealed record VisibleObject(string Type, int[] Position);
internal sealed record Hit(Guid GameId, long Tick, int Index, Guid Projectile, Guid Target);
internal sealed record Result(string Status, string? Winner, bool IsFinished);
internal sealed record Snapshot(Guid GameId, long Number, Result Outcome,
    Dictionary<Guid, VisibleObject> Objects, Hit[] Hits);

internal sealed class ObserverFeed(Uri address, Guid game, string token)
{
    private sealed record State(int Version, string Type, Guid GameId, long Step, Snapshot Battle);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal async IAsyncEnumerable<Snapshot> ReadAsync(long? lastSeen,
        [EnumeratorCancellation] CancellationToken stop)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
        var resume = lastSeen.HasValue ? $"&lastSeen={lastSeen}" : "";
        await socket.ConnectAsync(new Uri(address, $"/games/{game:D}?role=observer{resume}"), stop);

        // A new connection always starts with an authoritative full snapshot, even at lastSeen.
        var buffer = new byte[8192];
        long previous = -1;
        while (true)
        {
            using var data = new MemoryStream();
            ValueWebSocketReceiveResult part;
            do
            {
                part = await socket.ReceiveAsync(buffer.AsMemory(), stop);
                if (part.MessageType == WebSocketMessageType.Close) yield break;
                if (part.MessageType != WebSocketMessageType.Text) throw new InvalidDataException();
                data.Write(buffer, 0, part.Count);
            } while (!part.EndOfMessage);

            var state = JsonSerializer.Deserialize<State>(data.GetBuffer().AsSpan(0, (int)data.Length), Json);
            if (state is not { Version: 1, Type: "state", Battle: { } frame } ||
                state.GameId != game || frame.GameId != game || state.Step != frame.Number ||
                frame.Number < 0 || frame.Hits.Where((h, i) =>
                    h.GameId != game || h.Tick != frame.Number || h.Index != i).Any())
                throw new InvalidDataException("Invalid observer frame.");
            if (frame.Number <= previous) continue;
            previous = frame.Number;
            yield return frame;
            if (frame.Outcome.IsFinished) yield break;
        }
    }
}
