namespace SpaceBattle.Lib;

internal sealed class ProgramCatalog
{
    private readonly Dictionary<Guid, PlayerProgramVersion> _versions = [];
    private readonly Dictionary<string, PlayerProgramVersion> _latest = new(StringComparer.Ordinal);

    internal PlayerProgramVersion Add(string playerId, string language, string source)
    {
        lock (_versions)
        {
            int number = checked((_latest.GetValueOrDefault(playerId)?.Number ?? 0) + 1);
            var version = new PlayerProgramVersion(number, playerId, language, source);
            _versions.Add(version.Id, version);
            _latest[playerId] = version;
            return version;
        }
    }

    internal PlayerProgramVersion Get(string playerId, Guid versionId)
    {
        lock (_versions)
        {
            var version = _versions[versionId];
            if (version.PlayerId != playerId)
                throw new UnauthorizedAccessException("Only the owner can read this program.");
            return version;
        }
    }

    internal PlayerProgramVersion? Latest(string playerId)
    {
        lock (_versions) return _latest.GetValueOrDefault(playerId);
    }
}
