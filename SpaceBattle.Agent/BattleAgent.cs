using System.Buffers;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using SpaceBattle.Lib;

namespace SpaceBattle.Agent;

internal sealed class BattleAgent(Assignment assignment, IGameCodec codec)
{
    internal async Task RunAsync(Uri address, string token, CancellationToken cancel)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
        await socket.ConnectAsync(new Uri(address, $"games/{assignment.GameId:D}?role=agent"), cancel);
        JsonElement state = default;
        byte[]? pending = null;
        long pendingStep = -1;
        var budget = TimeSpan.Zero;
        var elapsed = new Stopwatch();
        int backoff = 0;
        var buffer = new byte[8192];
        while (true)
        {
            var message = await ReceiveAsync(socket, buffer, cancel);
            if (message.GetProperty("version").GetInt32() != 1 ||
                message.GetProperty("gameId").GetGuid() != assignment.GameId)
                throw new InvalidDataException("Unexpected game or protocol version.");
            Console.WriteLine(message.GetRawText());
            switch (message.GetProperty("type").GetString())
            {
                case "state":
                    pending = null;
                    state = message;
                    if (state.GetProperty("battle").GetProperty("outcome").GetProperty("isFinished").GetBoolean())
                        return;
                    break;
                case "request":
                    if (state.ValueKind != JsonValueKind.Object ||
                        state.GetProperty("step").GetInt64() != message.GetProperty("step").GetInt64())
                        throw new InvalidDataException("A request must follow the matching state.");
                    if (!message.TryGetProperty("receipt", out _))
                    {
                        pendingStep = message.GetProperty("step").GetInt64();
                        budget = TimeSpan.FromMilliseconds(message.GetProperty("remainingMs").GetInt64());
                        elapsed.Restart();
                        backoff = 10;
                        pending = await DecideAsync(state, message, cancel);
                        if (pending is not null)
                            await socket.SendAsync(pending.AsMemory(), WebSocketMessageType.Text, true, cancel);
                    }
                    state = default;
                    break;
                case "error" when pending is not null && message.GetProperty("code").GetString() == "busy"
                    && message.GetProperty("step").GetInt64() == pendingStep:
                    // Retry the encoded decision only. A program may have side effects or use randomness.
                    if (elapsed.Elapsed + TimeSpan.FromMilliseconds(backoff) >= budget) break;
                    await Task.Delay(backoff, cancel);
                    backoff = Math.Min(200, backoff * 2);
                    if (elapsed.Elapsed < budget)
                        await socket.SendAsync(pending.AsMemory(), WebSocketMessageType.Text, true, cancel);
                    break;
                case "receipt":
                case "error":
                    pending = null;
                    break;
            }
        }
    }

    private async Task<byte[]?> DecideAsync(JsonElement state, JsonElement request, CancellationToken cancel)
    {
        var step = request.GetProperty("step").GetInt64();
        var remaining = request.GetProperty("remainingMs").GetInt64();
        if (remaining <= 0) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(remaining));
        try
        {
            var output = await assignment.Program.RunAsync(state, request, deadline.Token);
            var reply = codec.Decode(new ReadOnlySequence<byte>(output));
            if (reply.GameId != assignment.GameId || reply.Step != step ||
                reply.ObjectId is Guid id && !state.GetProperty("ships").EnumerateArray()
                    .Any(ship => ship.GetProperty("id").GetGuid() == id))
                throw new FormatException("Unexpected target or step.");
            deadline.Token.ThrowIfCancellationRequested();
            return codec.Encode(reply);
        }
        catch (Exception error) when (!cancel.IsCancellationRequested &&
            error is OperationCanceledException or FormatException or IOException or InvalidDataException
                or System.ComponentModel.Win32Exception or UnauthorizedAccessException or System.Text.DecoderFallbackException)
        {
            var code = deadline.IsCancellationRequested ? "timeout" : "failed";
            Console.WriteLine(JsonSerializer.Serialize(new { type = "programError", gameId = assignment.GameId, step, code }));
            return null;
        }
    }

    private static async Task<JsonElement> ReceiveAsync(ClientWebSocket socket, byte[] buffer, CancellationToken cancel)
    {
        using var message = new MemoryStream();
        ValueWebSocketReceiveResult frame;
        do
        {
            frame = await socket.ReceiveAsync(buffer.AsMemory(), cancel);
            if (frame.MessageType != WebSocketMessageType.Text)
                throw new InvalidDataException("Game channel closed or sent a non-text message.");
            message.Write(buffer, 0, frame.Count);
        } while (!frame.EndOfMessage);
        return JsonSerializer.Deserialize<JsonElement>(message.GetBuffer().AsSpan(0, (int)message.Length));
    }
}
