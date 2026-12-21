using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using SpaceBattle.Lib;

namespace SpaceBattle.Server;

internal static class ParticipationJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    internal sealed record Credentials(string Login, string Password);
    private sealed record ProgramInput(string Language, string Source);
    private sealed record Rule(string Name, Dictionary<string, string>? Parameters)
    {
        internal RuleDescriptor Build() =>
            new(Name, (Parameters ?? []).Select(pair => (pair.Key, pair.Value)).ToArray());
    }

    private sealed record Configuration(int FleetCount, Rule?[] Rules)
    {
        internal BattleConfiguration Build() =>
            new(FleetCount, Required(Rules).Select(rule => Required(rule).Build()));
    }

    private sealed record ApplicationInput([property: JsonRequired] Guid ProgramVersionId,
        Configuration?[] Configurations);

    private static T Required<T>(T? value) where T : class => value ?? throw new JsonException();

    internal static T Parse<T>(byte[] body) where T : class =>
        Required(JsonSerializer.Deserialize<T>(body, Options));

    internal static IResult Reply(object value, int status = 200) =>
        Results.Json(value, Options, statusCode: status);

    internal static IResult Error(int status, string code) => Reply(new { code }, status);

    internal static IResult Upload(IParticipant player, byte[] body)
    {
        var input = Parse<ProgramInput>(body);
        return Reply(player.UploadProgram(input.Language, input.Source), 201);
    }

    internal static IResult Submit(IParticipant player, byte[] body)
    {
        var input = Parse<ApplicationInput>(body);
        var choices = Required(input.Configurations).Select(c => Required(c).Build()).ToArray();
        return Reply(player.SubmitApplication(input.ProgramVersionId, choices), 201);
    }
}
