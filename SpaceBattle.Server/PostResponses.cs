using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;

namespace SpaceBattle.Server;

// Scope keys to a player across connections and sessions. Store the response before sending it.
internal sealed class PostResponses
{
    private sealed record Entry(string Target, byte[] Digest, IResult Response);
    private readonly Dictionary<(string Player, string Key), Entry> _saved = [];

    internal IResult Execute(string player, HttpRequest request, byte[] body, Func<IResult> apply)
    {
        if (!request.Headers.TryGetValue("Idempotency-Key", out var keys)) return apply();
        // Multiple field lines may have been coalesced by an HTTP client or intermediary.
        var value = keys.ToString();
        if (string.IsNullOrWhiteSpace(value) || value.Contains(','))
            return ParticipationJson.Error(400, "invalid_key");

        var key = (player, value);
        var target = request.Path + request.QueryString;
        var digest = SHA256.HashData(body);
        lock (_saved)
        {
            if (_saved.TryGetValue(key, out var previous))
                return previous.Target == target && digest.AsSpan().SequenceEqual(previous.Digest)
                    ? previous.Response : ParticipationJson.Error(409, "key_conflict");

            var result = apply();
            _saved.Add(key, new Entry(target, digest, result));
            return result;
        }
    }
}
