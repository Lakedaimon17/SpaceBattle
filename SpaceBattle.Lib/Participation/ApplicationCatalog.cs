namespace SpaceBattle.Lib;

internal sealed class ApplicationCatalog
{
    private readonly Dictionary<Guid, BattleApplication> _applications = [];
    private readonly List<Guid> _submissionOrder = [];
    private readonly Dictionary<Guid, MatchProposal> _proposals = [];
    private readonly Dictionary<Guid, BattleAssignment> _assignments = [];

    internal BattleApplication Add(PlayerProgramVersion version, BattleConfiguration[] configurations)
    {
        var application = new BattleApplication(version, configurations);
        lock (_applications)
        {
            _applications.Add(application.Id, application);
            _submissionOrder.Add(application.Id);
        }
        return application;
    }

    internal BattleApplication Get(string playerId, Guid id)
    {
        lock (_applications) return Owned(playerId, id);
    }

    internal IReadOnlyList<BattleApplication> List(string playerId)
    {
        lock (_applications)
            return ForPlayer(playerId);
    }

    internal void Withdraw(string playerId, Guid id)
    {
        lock (_applications) Withdraw(Owned(playerId, id));
    }

    internal void Stop(string playerId)
    {
        lock (_applications)
        {
            foreach (var item in ForPlayer(playerId)) Withdraw(item);
        }
    }

    private BattleApplication[] ForPlayer(string playerId) =>
        _applications.Values.Where(item => item.PlayerId == playerId).ToArray();

    private BattleApplication Owned(string playerId, Guid id)
    {
        var item = _applications[id];
        if (item.PlayerId != playerId)
            throw new UnauthorizedAccessException("Only the owner can access this application.");
        return item;
    }

    private void Withdraw(BattleApplication item)
    {
        if (item.Status != ApplicationStatus.Active) return;
        _applications[item.Id] = item with { Status = ApplicationStatus.Withdrawn };
        var proposal = _proposals.Values.FirstOrDefault(p => p.IsOpen && p.Ids.Contains(item.Id));
        if (proposal is not null)
            _proposals[proposal.Id] = proposal with { Status = ProposalStatus.Cancelled };
    }

    internal MatchProposal? Match(IMatchStrategy strategy, MatchHistory history)
    {
        BattleApplication[] available;
        MatchHistory snapshot;
        lock (_applications)
        {
            var busy = _proposals.Values.Where(p => p.IsOpen).SelectMany(p => p.Ids).ToHashSet();
            available = _submissionOrder.Select(id => _applications[id])
                .Where(a => a.Status == ApplicationStatus.Active && !busy.Contains(a.Id)).ToArray();
            snapshot = history.WithDeclines(_proposals.Values);
        }

        var candidate = strategy.Select(Array.AsReadOnly(available), snapshot);
        if (candidate is null) return null;
        var roster = ValidateCandidate(candidate, available);
        if (roster is null) return null;

        lock (_applications)
        {
            // A strategy may have run concurrently with withdrawal, selection or decline.
            if (roster.Any(a => _applications[a.Id].Status != ApplicationStatus.Active)) return null;
            var ids = candidate.ApplicationIds;
            if (_proposals.Values.Any(p => p.IsOpen && p.Ids.Overlaps(ids))) return null;
            if (_proposals.Values.Any(p => p.Status == ProposalStatus.Declined && p.Ids.SetEquals(ids))) return null;
            var proposal = new MatchProposal(roster, candidate.Configuration);
            _proposals.Add(proposal.Id, proposal);
            return proposal;
        }
    }

    private static BattleApplication[]? ValidateCandidate(MatchCandidate candidate, BattleApplication[] available)
    {
        var ids = candidate.ApplicationIds;
        var rules = candidate.Configuration;
        if (ids.Count != rules.FleetCount) return null;
        var source = available.ToDictionary(a => a.Id);
        var roster = new BattleApplication[ids.Count];
        var players = new HashSet<string>();
        for (int i = 0; i < ids.Count; i++)
        {
            if (!source.TryGetValue(ids[i], out var item) || !players.Add(item.PlayerId) ||
                !item.Configurations.Contains(rules)) return null;
            roster[i] = item;
        }

        return roster;
    }

    internal IReadOnlyList<MatchProposal> Proposals(string playerId)
    {
        lock (_applications) return _proposals.Values.Where(p => p.Includes(playerId)).ToArray();
    }

    internal MatchProposal Proposal(string playerId, Guid id)
    {
        lock (_applications)
        {
            var proposal = _proposals[id];
            if (!proposal.Includes(playerId))
                throw new UnauthorizedAccessException("Only a proposal participant can access it.");
            return proposal;
        }
    }

    private MatchProposal Open(string playerId, Guid id)
    {
        var proposal = Proposal(playerId, id);
        if (!proposal.IsOpen) throw new InvalidOperationException("The proposal is closed.");
        return proposal;
    }

    internal void Confirm(string playerId, Guid id)
    {
        lock (_applications) _proposals[id] = Open(playerId, id).Confirm(playerId);
    }

    internal void Decline(string playerId, Guid id, Func<string, MatchProposal, bool> canDecline)
    {
        if (!canDecline(playerId, Open(playerId, id)))
            throw new UnauthorizedAccessException("Decline is not allowed for this player.");
        lock (_applications) _proposals[id] = Open(playerId, id) with { Status = ProposalStatus.Declined };
    }

    internal BattleAssignment Assign(Guid id, Guid proposalId, Guid gameId,
        Action<BattleAssignment> create, Action<Guid> finish)
    {
        // Serialize creation on the single-threaded host, but let players withdraw during setup.
        if (Monitor.IsEntered(_assignments))
            throw new InvalidOperationException("Cannot start another assignment during game setup.");

        lock (_assignments)
        {
            if (_assignments.TryGetValue(id, out var previous))
            {
                if (previous.ProposalId != proposalId || previous.GameId != gameId)
                    throw new InvalidOperationException("The assignment already identifies a different battle.");
                return previous;
            }
            if (_assignments.Values.Any(a => a.GameId == gameId))
                throw new InvalidOperationException("The game already belongs to another assignment.");

            MatchProposal proposal;
            lock (_applications) proposal = RequireConfirmed(proposalId);
            var assignment = new BattleAssignment(id, proposal, gameId);
            var assigned = proposal.Assign(assignment);

            // Create owns partial setup. Only a successful return gives this attempt a game to release.
            create(assignment);
            try
            {
                lock (_applications)
                {
                    RequireConfirmed(proposalId);
                    _assignments.Add(id, assignment);
                    _proposals[proposalId] = assigned;
                    foreach (var item in assigned.Applications) _applications[item.Id] = item;
                }
                return assignment;
            }
            catch
            {
                finish(gameId);
                throw;
            }
        }
    }

    internal BattleAssignment PublishedAssignment(Guid id)
    {
        lock (_applications) return _assignments[id];
    }

    private MatchProposal RequireConfirmed(Guid id)
    {
        var proposal = _proposals[id];
        if (proposal.Ids.Any(key => _applications[key].Status != ApplicationStatus.Active) ||
            proposal.Status != ProposalStatus.Confirmed)
            throw new InvalidOperationException("Assignment requires active applications and unanimous consent.");
        return proposal;
    }
}
