using System.Net.Http.Json;

namespace SpaceBattle.Agent;

internal sealed record Assignment(Guid GameId, LocalProgram Program)
{
    private sealed record Proposal(Guid Id, Match? Assignment);
    private sealed record Match(Guid GameId, Fleet Fleet);
    private sealed record Fleet(string PlayerId, Guid ProgramVersionId);
    private sealed record VersionInfo(Guid Id, string PlayerId, string Language, string Source);

    internal static async Task<Assignment> LoadAsync(HttpClient http, Guid proposalId, string file,
        CancellationToken cancel)
    {
        var proposal = await http.GetFromJsonAsync<Proposal>($"/proposals/{proposalId:D}", cancel);
        if (proposal?.Assignment is not { } match || proposal.Id != proposalId || match.GameId == Guid.Empty)
            throw new InvalidDataException("This proposal has no assigned battle.");
        var id = match.Fleet.ProgramVersionId;
        var version = await http.GetFromJsonAsync<VersionInfo>($"/programs/{id:D}", cancel);
        if (version is null || version.Id != id || version.PlayerId != match.Fleet.PlayerId)
            throw new InvalidDataException("The program does not belong to this assignment.");
        var program = await LocalProgram.VerifyAsync(file, version.Language, version.Source, cancel);
        return new Assignment(match.GameId, program);
    }
}
