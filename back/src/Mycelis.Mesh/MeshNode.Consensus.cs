using Microsoft.Extensions.Logging;

namespace Mycelis.Mesh;

/// <summary>
/// The metadata agreement (Paxos over the elected controller): the election only says who may propose; ballots say
/// whose proposals count.
/// <list type="bullet">
/// <item>Before its first change, a controller takes a ballot above every term it has seen and asks its active peers to
/// promise it (prepare). With a majority of promises (itself included) it finishes the most advanced proposal they
/// accepted beyond its own metadata, if any, under its ballot: a change a majority accepted, which its controller may
/// have confirmed before dying, is therefore never lost nor replaced by another change of the same version.</item>
/// <item>A node accepts a proposal only under a ballot at least as high as the one it promised; it saves its promise
/// and the proposal it accepted (<see cref="MeshStorage.SaveConsensus"/>) before it answers, so a restart does not
/// make it forget them.</item>
/// <item>A controller whose proposal is refused (a majority promised a later controller) prepares again before its next
/// change.</item>
/// </list>
/// </summary>
public sealed partial class MeshNode
{
    // Under metadataSync: the highest ballot this node promised and the last proposal it accepted, saved before any answer.
    private MetadataConsensus consensus = MetadataConsensus.Empty;

    // The highest term seen in any ballot (prepares, proposals, promises, its own saved state).
    private long highestTerm;

    // Under metadataSync: the ballot this node prepared as controller; null until it prepares (again).
    private MetadataBallot? preparedBallot;

    /// <summary>This node's state in the metadata agreement (tests, monitoring).</summary>
    internal MetadataConsensus Consensus
    {
        get
        {
            lock (metadataSync)
            {
                return consensus;
            }
        }
    }

    private void RestoreConsensus(MetadataConsensus? saved)
    {
        lock (metadataSync)
        {
            consensus = saved ?? MetadataConsensus.Empty;
        }

        NoteTerm(Math.Max(saved?.Promised?.Term ?? 0, saved?.AcceptedBallot?.Term ?? 0));
    }

    private void NoteTerm(long term)
    {
        long seen;
        do
        {
            seen = Volatile.Read(ref highestTerm);
            if (term <= seen)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref highestTerm, term, seen) != seen);
    }

    /// <summary>Call under <see cref="metadataSync"/>.</summary>
    private bool TrySaveConsensus(MetadataConsensus next)
    {
        if (storage is null)
        {
            return true;
        }

        try
        {
            storage.SaveConsensus(next);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogError(e, "Could not save the metadata agreement state");
            return false;
        }
    }

    /// <summary>This node stopped being controller: it prepares again if it becomes controller again.</summary>
    private void ForgetPreparedBallot()
    {
        lock (metadataSync)
        {
            preparedBallot = null;
        }
    }

    /// <summary>
    /// The controller's prepare step, under <see cref="changeGate"/>: true once a majority promised this node's ballot
    /// and the most advanced proposal they accepted is committed. At once when already prepared and no later ballot was
    /// promised here since.
    /// </summary>
    private async Task<bool> EnsurePreparedAsync(CancellationToken cancellationToken)
    {
        MetadataBallot ballot;
        MetadataConsensus own;
        lock (metadataSync)
        {
            if (preparedBallot is { } prepared && consensus.Promised == prepared)
            {
                return true;
            }

            ballot = new MetadataBallot(Math.Max(Volatile.Read(ref highestTerm), consensus.Promised?.Term ?? 0) + 1, Self);
            var next = consensus with { Promised = ballot };
            if (!TrySaveConsensus(next))
            {
                return false;
            }

            consensus = own = next;
            preparedBallot = null;
        }

        NoteTerm(ballot.Term);
        var needed = ControllerElection.Quorum(Topology.Nodes.Count) - 1;
        PeerConnection[] targets;
        lock (sync)
        {
            targets = [.. connections.Values.Where(c => health.IsActive(c.Remote))];
        }

        var answers = targets
            .Select(c => (Connection: c, Answer: RequestFromPeerAsync(c, MessageKind.MetadataPrepare, id => ConsensusMessages.Prepare(id, ballot), cancellationToken)))
            .ToList();
        List<(PeerConnection Connection, MetadataConsensus State, long Version)> promises = [];
        while (promises.Count < needed && answers.Count > 0)
        {
            await Task.WhenAny(answers.Select(a => a.Answer)).ConfigureAwait(false);
            foreach (var done in answers.Where(a => a.Answer.IsCompleted).ToList())
            {
                answers.Remove(done);
                if (await done.Answer.ConfigureAwait(false) is { } body
                    && ConsensusMessages.TryParsePromise(body, out var promised, out var state, out var version))
                {
                    NoteTerm(state.Promised?.Term ?? 0);
                    if (promised)
                    {
                        promises.Add((done.Connection, state, version));
                    }
                }
            }
        }

        if (promises.Count < needed)
        {
            logger.LogWarning("Ballot {Ballot} not promised by a majority", ballot);
            return false;
        }

        var ahead = promises.Where(p => p.Version > Metadata.Version).OrderByDescending(p => p.Version).Take(1).ToList();
        if (ahead is [var behind])
        {
            // A peer holds newer metadata than this controller: catch up first (the election will follow).
            logger.LogInformation("Metadata v{Version} on {Peer} is ahead of this controller's v{Own}: catching up", behind.Version, behind.Connection.Remote, Metadata.Version);
            _ = SendQuietlyAsync(behind.Connection, MessageKind.MetadataRequest, []);
            return false;
        }

        // The most advanced proposal accepted beyond this node's metadata, its own included: an earlier controller may
        // have committed it (a majority accepted it) and died before anyone learned it.
        var unfinished = promises.Select(p => p.State).Append(own)
            .Where(s => s.Accepted is { } accepted && accepted.Version > Metadata.Version)
            .OrderByDescending(s => s.Accepted!.Version).ThenByDescending(s => s.AcceptedBallot)
            .FirstOrDefault();
        lock (metadataSync)
        {
            preparedBallot = ballot;
        }

        logger.LogInformation("Ballot {Ballot} promised by a majority", ballot);
        if (unfinished?.Accepted is { } pending)
        {
            logger.LogInformation("Finishing metadata v{Version}, accepted under ballot {Ballot}", pending.Version, unfinished.AcceptedBallot);
            if (await CommitAsync(pending, cancellationToken).ConfigureAwait(false) != CollectionChangeStatus.Done)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Accepts <paramref name="proposed"/> here under <paramref name="ballot"/> (saved), then sends it to every active
    /// peer, and returns <c>true</c> as soon as enough of them accepted it to make, with this node, a majority of all
    /// the nodes; <c>false</c> if they did not within <see cref="MeshOptions.ForwardTimeout"/>.
    /// </summary>
    private async Task<bool> ProposeAsync(MeshMetadata proposed, MetadataBallot ballot, CancellationToken cancellationToken)
    {
        lock (metadataSync)
        {
            if (ballot < consensus.Promised)
            {
                return false;
            }

            var next = new MetadataConsensus(ballot, ballot, proposed);
            if (!TrySaveConsensus(next))
            {
                return false;
            }

            consensus = next;
        }

        var needed = ControllerElection.Quorum(Topology.Nodes.Count) - 1;
        PeerConnection[] targets;
        lock (sync)
        {
            targets = [.. connections.Values.Where(c => health.IsActive(c.Remote))];
        }

        var body = proposed.Serialize();
        var answers = targets
            .Select(c => RequestFromPeerAsync(c, MessageKind.MetadataProposal, id => ConsensusMessages.Proposal(id, ballot, body), cancellationToken))
            .ToList();

        var accepted = 0;
        while (accepted < needed && answers.Count > 0)
        {
            var answer = await Task.WhenAny(answers).ConfigureAwait(false);
            answers.Remove(answer);
            if (await answer.ConfigureAwait(false) is [1])
            {
                accepted++;
            }
        }

        return accepted >= needed;
    }

    /// <summary>
    /// A peer proposes new metadata. Accepted (and saved) if this node is active, it is newer than this node's
    /// metadata, and its ballot is at least the one this node promised. An accepted proposal is not applied: the
    /// controller's push commits it.
    /// </summary>
    private bool AcceptProposal(MeshMetadata proposed, MetadataBallot ballot, NodeAddress from)
    {
        NoteTerm(ballot.Term);
        if (!IsActive || ballot.Node != from)
        {
            return false;
        }

        lock (metadataSync)
        {
            if (proposed.Version <= Metadata.Version || ballot < consensus.Promised)
            {
                return false;
            }

            var next = new MetadataConsensus(ballot, ballot, proposed);
            if (!TrySaveConsensus(next))
            {
                return false;
            }

            consensus = next;
            return true;
        }
    }

    private void OnMetadataProposal(PeerConnection connection, ReadOnlySpan<byte> body)
    {
        if (!ConsensusMessages.TryParseProposal(body, out var id, out var ballot, out var proposed))
        {
            logger.LogWarning("Ignored invalid metadata proposal from {Remote}", connection.Remote);
            return;
        }

        var accepted = AcceptProposal(proposed, ballot, connection.Remote);
        if (!accepted)
        {
            logger.LogInformation("Refused metadata v{Version} proposed by {Remote} under ballot {Ballot}", proposed.Version, connection.Remote, ballot);
        }

        _ = SendQuietlyAsync(connection, MessageKind.MetadataProposalAck, WithId(id, [accepted ? (byte)1 : (byte)0]));
    }

    /// <summary>A controller asks for a promise: given (and saved) if its ballot is at least the one promised so far.</summary>
    private void OnMetadataPrepare(PeerConnection connection, ReadOnlySpan<byte> body)
    {
        if (!ConsensusMessages.TryParsePrepare(body, out var id, out var ballot))
        {
            logger.LogWarning("Ignored invalid metadata prepare from {Remote}", connection.Remote);
            return;
        }

        NoteTerm(ballot.Term);
        bool promised;
        MetadataConsensus state;
        long version;
        lock (metadataSync)
        {
            promised = IsActive && ballot.Node == connection.Remote && ballot >= consensus.Promised;
            if (promised && ballot != consensus.Promised)
            {
                var next = consensus with { Promised = ballot };
                promised = TrySaveConsensus(next);
                if (promised)
                {
                    consensus = next;
                }
            }

            state = consensus;
            version = Metadata.Version;
        }

        _ = SendQuietlyAsync(connection, MessageKind.MetadataPromise, ConsensusMessages.Promise(id, promised, state, version));
    }
}
