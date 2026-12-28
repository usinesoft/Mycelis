using Microsoft.Extensions.Logging;

namespace Mycelis.Mesh;

/// <summary>
/// <b>Streamed feeds</b> (<see cref="DataChangeKind.FeedPage"/>): a feed too large for one frame comes in pages, in
/// order, each one request. At the first page the master takes the collection's <c>Writes</c> (no other change until
/// the feed ends), reserves the next version and starts building the new content aside; each page is checked (store,
/// product), sent to the replicas that took every page so far, and added on the master meanwhile; the master answers
/// once its replicas took it, so neither side runs ahead. The last page completes the content everywhere (indexes
/// built), then the master switches it in, tells its replicas to switch (<see cref="FeedStep.Commit"/>) and answers
/// Done or NotReplicated. A replica that misses a page leaves the feed and catches up afterwards (version notice). A
/// feed whose sender stops sending is dropped after <see cref="MeshOptions.FeedSessionTimeout"/>, and nothing changes.
/// No key may be fed twice (InvalidItem, found at the latest by the last page); there is no Unchanged check.
/// </summary>
public sealed partial class MeshNode
{
    /// <summary>A streamed feed on its collection's master: holds the collection's <c>Writes</c> until it ends.</summary>
    private sealed class MasterFeed(
        ulong id, CollectionState state, string collection, long version, LineageSegment[] lineage, CollectionFeed feed, List<PeerConnection> replicas,
        List<DataEntry>? gathered)
    {
        public ulong Id { get; } = id;

        public CollectionState State { get; } = state;

        public string Collection { get; } = collection;

        public long Version { get; } = version;

        public LineageSegment[] Lineage { get; } = lineage;

        public CollectionFeed Feed { get; } = feed;

        /// <summary>The peers that took every page so far.</summary>
        public List<PeerConnection> Replicas { get; set; } = replicas;

        /// <summary>Every entry, when the node's storage saves whole copies of this store.</summary>
        public List<DataEntry>? Gathered { get; } = gathered;

        /// <summary>One page at a time.</summary>
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public int NextPage { get; set; }

        public bool Ended { get; set; }

        public long LastUsed;
    }

    /// <summary>A streamed feed a replica receives from its master.</summary>
    private sealed class ReplicaFeed(ulong id, NodeAddress master, long version, LineageSegment[] lineage, CollectionFeed feed, List<DataEntry>? gathered)
    {
        public ulong Id { get; } = id;

        public NodeAddress Master { get; } = master;

        public long Version { get; } = version;

        public LineageSegment[] Lineage { get; } = lineage;

        public CollectionFeed Feed { get; } = feed;

        public List<DataEntry>? Gathered { get; } = gathered;

        public Lock Gate { get; } = new();

        public int NextPage { get; set; }

        /// <summary>The last page was added: the content is complete, waiting for the commit.</summary>
        public bool Completed { get; set; }

        public bool Ended { get; set; }

        public long LastUsed;
    }

    /// <summary>The master's side of a page of a streamed feed.</summary>
    private async Task<DataChangeResult> FeedPageAsMasterAsync(CollectionState state, string collection, DataChange change, CancellationToken cancellationToken)
    {
        var stream = change.Stream;
        MasterFeed? session;
        if (stream.Page == 0 && stream.Step != FeedStep.Commit)
        {
            await EnsureReadyAsync(state, collection, cancellationToken).ConfigureAwait(false);
            await state.Writes.WaitAsync(cancellationToken).ConfigureAwait(false);
            var refused = StartMasterFeed(state, collection, stream.Id, out session);
            if (session is null)
            {
                state.Writes.Release();
                return refused!;
            }
        }
        else
        {
            session = Volatile.Read(ref state.MasterFeed);
            if (session is null || session.Id != stream.Id)
            {
                return new DataChangeResult(DataChangeStatus.Interrupted, Read(state, s => s.Version), Metadata.MasterOf(collection));
            }
        }

        await session.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (session.Ended)
            {
                return new DataChangeResult(DataChangeStatus.Interrupted, Read(state, s => s.Version), Self);
            }

            // The rest of the page goes on whatever happens to the caller: the replicas must see the same pages.
            var result = await FeedPageCoreAsync(session, change).ConfigureAwait(false);
            if (result.Status != DataChangeStatus.Done || stream.Step == FeedStep.Last)
            {
                EndMasterFeed(session);
            }

            return result;
        }
        finally
        {
            session.Gate.Release();
        }
    }

    /// <summary>Under <c>Writes</c>: starts the feed, or returns why not (and no session).</summary>
    private DataChangeResult? StartMasterFeed(CollectionState state, string collection, ulong id, out MasterFeed? session)
    {
        session = null;
        if (!IsActive || Metadata.MasterOf(collection) != Self || !state.Ready)
        {
            return new DataChangeResult(DataChangeStatus.NotMaster, Read(state, s => s.Version), Metadata.MasterOf(collection));
        }

        long version;
        LineageSegment[] lineage;
        CollectionFeed feed;
        lock (state.Sync)
        {
            version = state.Store.Version + 1;
            lineage = state.Lineage;
            feed = state.Store.BeginFeed(version);
        }

        List<PeerConnection> replicas;
        lock (sync)
        {
            replicas = [.. connections.Values.Where(c => health.IsActive(c.Remote))];
        }

        session = new MasterFeed(id, state, collection, version, lineage, feed, replicas, storage is not null && !state.Store.PersistsItself ? [] : null);
        Volatile.Write(ref session.LastUsed, timeProvider.GetTimestamp());
        Volatile.Write(ref state.MasterFeed, session);
        logger.LogDebug("{Collection} v{Version}: streamed feed started", collection, version);
        return null;
    }

    /// <summary>Checks and takes a page (replicas and here at once); the last one also switches the content in.</summary>
    private async Task<DataChangeResult> FeedPageCoreAsync(MasterFeed session, DataChange change)
    {
        var (state, collection, version) = (session.State, session.Collection, session.Version);
        var stream = change.Stream;
        DataChangeResult Result(DataChangeStatus status) => new(status, version - 1, Self);
        if (stream.Page != session.NextPage || stream.Step == FeedStep.Commit)
        {
            return Result(DataChangeStatus.Interrupted);
        }

        if (!IsActive || Metadata.MasterOf(collection) != Self || !state.Ready)
        {
            return new DataChangeResult(DataChangeStatus.NotMaster, version - 1, Metadata.MasterOf(collection));
        }

        var items = change.Items;
        if (!items.All(item => item is not null && state.Store.CanPut(item)))
        {
            return Result(DataChangeStatus.InvalidItem);
        }

        if (Validate(collection, change) is { } reason)
        {
            return new DataChangeResult(DataChangeStatus.Rejected, version - 1, Self, reason);
        }

        if (Sealed(collection, change, out var sealError) is not { } stored)
        {
            return new DataChangeResult(DataChangeStatus.Rejected, version - 1, Self, sealError);
        }

        change = stored;
        items = stored.Items;

        var last = stream.Step == FeedStep.Last;
        var sent = SendFeedPageAsync(session.Replicas, collection, version, session.Lineage, change, options.FeedSessionTimeout);
        DataChangeStatus? failed = null;
        try
        {
            await Task.Run(() =>
            {
                foreach (var item in items)
                {
                    session.Feed.Add(item);
                }

                session.Gathered?.AddRange(Fed(items, version));
                if (last)
                {
                    session.Feed.Complete();
                }
            }).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            failed = DataChangeStatus.InvalidItem; // A key fed twice.
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogError(e, "{Collection}: could not store the feed of v{Version}", collection, version);
            failed = DataChangeStatus.StorageFailed;
        }

        session.Replicas = await sent.ConfigureAwait(false);
        if (failed is { } status)
        {
            return Result(status);
        }

        session.NextPage++;
        Volatile.Write(ref session.LastUsed, timeProvider.GetTimestamp());
        if (!last)
        {
            return Result(DataChangeStatus.Done);
        }

        bool saved;
        lock (state.Sync)
        {
            saved = TryChange(state, version, version, session.Lineage, () => session.Gathered ?? [], null, session.Feed.Commit);
        }

        if (!saved)
        {
            return Result(DataChangeStatus.StorageFailed);
        }

        logger.LogDebug("{Collection} v{Version}: streamed feed of {Count} item(s) in {Pages} page(s)", collection, version, session.Feed.Count, session.NextPage);
        var commit = DataChange.FeedPage(new FeedStream(session.Id, session.NextPage, FeedStep.Commit), []);
        var committed = await SendFeedPageAsync(session.Replicas, collection, version, session.Lineage, commit, options.ForwardTimeout).ConfigureAwait(false);
        if (committed.Count == 0)
        {
            logger.LogWarning("{Collection} v{Version}: no replica confirmed the change", collection, version);
        }

        // The peers that left the feed (or joined meanwhile) catch up now rather than at the next change.
        List<PeerConnection> others;
        lock (sync)
        {
            others = [.. connections.Values.Where(c => health.IsActive(c.Remote) && !committed.Contains(c))];
        }

        var notice = DataMessages.SerializeNotice(collection, version);
        await Task.WhenAll(others.Select(peer => SendQuietlyAsync(peer, MessageKind.DataVersionNotice, notice))).ConfigureAwait(false);
        return new DataChangeResult(committed.Count > 0 ? DataChangeStatus.Done : DataChangeStatus.NotReplicated, version, Self);
    }

    /// <summary>Sends a page to <paramref name="peers"/> and returns those that took it within <paramref name="timeout"/>.</summary>
    private async Task<List<PeerConnection>> SendFeedPageAsync(
        IReadOnlyList<PeerConnection> peers, string collection, long version, LineageSegment[] lineage, DataChange change, TimeSpan timeout)
    {
        var answers = await Task.WhenAll(peers.Select(peer => RequestFromPeerAsync(
            peer, MessageKind.DataReplicate, id => DataMessages.SerializeReplicate(id, collection, version, lineage, change), lifetime.Token, timeout)))
            .ConfigureAwait(false);
        return [.. peers.Where((_, i) => answers[i] is [1])];
    }

    /// <summary>Ends a master's feed (committed or not): drops what is left of it and lets the collection's changes go on.</summary>
    private static void EndMasterFeed(MasterFeed session)
    {
        lock (session)
        {
            if (session.Ended)
            {
                return;
            }

            session.Ended = true;
        }

        session.Feed.Dispose();
        Interlocked.CompareExchange(ref session.State.MasterFeed, null, session);
        session.State.Writes.Release();
    }

    /// <summary>
    /// A replica receives a page of a streamed feed from the master. Items are added in the background (the last page
    /// builds the indexes, which may take long) and acknowledged when done; the commit is made at once, in order with the
    /// changes that follow it on the connection.
    /// </summary>
    private void OnFeedPage(PeerConnection connection, uint id, string collection, long version, LineageSegment[] lineage, DataChange change)
    {
        void Ack(bool applied) => _ = SendQuietlyAsync(connection, MessageKind.DataReplicateAck, DataMessages.SerializeReplicateAck(id, applied));

        if (!IsActive || Metadata.MasterOf(collection) != connection.Remote || !stores.TryGetValue(collection, out var state))
        {
            Ack(false);
            return;
        }

        if (change.Stream.Step == FeedStep.Commit)
        {
            var (applied, saveFailed) = CommitReplicaFeed(state, collection, connection, version, change.Stream);
            if (!applied && !saveFailed)
            {
                _ = SyncAsync(state, collection, connection);
            }

            Ack(applied);
            return;
        }

        _ = Task.Run(() => Ack(AddReplicaFeedPage(state, collection, connection, version, lineage, change)));
    }

    private bool AddReplicaFeedPage(CollectionState state, string collection, PeerConnection connection, long version, LineageSegment[] lineage, DataChange change)
    {
        var stream = change.Stream;
        ReplicaFeed? session;
        if (stream.Page == 0)
        {
            CollectionFeed feed;
            lock (state.Sync)
            {
                if (version <= state.Store.Version)
                {
                    return false; // Held already, or newer: a notice follows the commit.
                }

                feed = state.Store.BeginFeed(version);
            }

            session = new ReplicaFeed(stream.Id, connection.Remote, version, lineage, feed, storage is not null && !state.Store.PersistsItself ? [] : null);
            Volatile.Write(ref session.LastUsed, timeProvider.GetTimestamp());
            if (Interlocked.Exchange(ref state.ReplicaFeed, session) is { } previous)
            {
                DropReplicaFeed(state, previous);
            }
        }
        else
        {
            session = Volatile.Read(ref state.ReplicaFeed);
        }

        if (session is null || session.Id != stream.Id || session.Master != connection.Remote || session.Version != version)
        {
            return false;
        }

        lock (session.Gate)
        {
            if (session.Ended || session.Completed || stream.Page != session.NextPage)
            {
                DropReplicaFeed(state, session);
                return false;
            }

            try
            {
                foreach (var item in change.Items)
                {
                    session.Feed.Add(item);
                }

                session.Gathered?.AddRange(Fed(change.Items, version));
                if (stream.Step == FeedStep.Last)
                {
                    session.Feed.Complete();
                    session.Completed = true;
                }
            }
            catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(e, "{Collection}: could not take page {Page} of the feed of v{Version}", collection, stream.Page, version);
                DropReplicaFeed(state, session);
                return false;
            }

            session.NextPage++;
            Volatile.Write(ref session.LastUsed, timeProvider.GetTimestamp());
            return true;
        }
    }

    /// <summary>Switches a complete streamed feed in. Returns whether it was applied, and whether saving it failed.</summary>
    private (bool Applied, bool SaveFailed) CommitReplicaFeed(CollectionState state, string collection, PeerConnection connection, long version, FeedStream stream)
    {
        if (Volatile.Read(ref state.ReplicaFeed) is not { } session || session.Id != stream.Id || session.Master != connection.Remote || session.Version != version)
        {
            return (false, false);
        }

        lock (session.Gate)
        {
            try
            {
                if (session.Ended || !session.Completed || stream.Page != session.NextPage)
                {
                    return (false, false);
                }

                lock (state.Sync)
                {
                    if (version <= state.Store.Version)
                    {
                        return (false, false);
                    }

                    if (!TryChange(state, version, version, session.Lineage, () => session.Gathered ?? [], null, session.Feed.Commit))
                    {
                        return (false, true);
                    }

                    state.Lineage = session.Lineage;
                }

                logger.LogDebug("{Collection} v{Version}: streamed feed of {Count} item(s) from {Remote}", collection, version, session.Feed.Count, connection.Remote);
                return (true, false);
            }
            finally
            {
                DropReplicaFeed(state, session);
            }
        }
    }

    /// <summary>Drops a replica's feed (committed or not).</summary>
    private static void DropReplicaFeed(CollectionState state, ReplicaFeed session)
    {
        lock (session.Gate)
        {
            if (session.Ended)
            {
                return;
            }

            session.Ended = true;
            session.Feed.Dispose();
        }

        Interlocked.CompareExchange(ref state.ReplicaFeed, null, session);
    }

    /// <summary>
    /// Drops the streamed feeds idle for <see cref="MeshOptions.FeedSessionTimeout"/> (at every heartbeat cycle): on a
    /// master, one whose sender stopped (a page being taken is never cut); on a replica, after twice as long (its master
    /// may wait that long for another replica).
    /// </summary>
    private void ExpireFeeds()
    {
        foreach (var state in stores.Values)
        {
            if (Volatile.Read(ref state.MasterFeed) is { } feed
                && timeProvider.GetElapsedTime(Volatile.Read(ref feed.LastUsed)) > options.FeedSessionTimeout && feed.Gate.Wait(0))
            {
                try
                {
                    logger.LogWarning("{Collection}: the streamed feed of v{Version} expired", feed.Collection, feed.Version);
                    EndMasterFeed(feed);
                }
                finally
                {
                    feed.Gate.Release();
                }
            }

            if (Volatile.Read(ref state.ReplicaFeed) is { } replica
                && timeProvider.GetElapsedTime(Volatile.Read(ref replica.LastUsed)) > 2 * options.FeedSessionTimeout)
            {
                DropReplicaFeed(state, replica);
            }
        }
    }

    /// <summary>Drops every streamed feed (when the node stops).</summary>
    private void EndFeeds()
    {
        foreach (var state in stores.Values)
        {
            if (Volatile.Read(ref state.MasterFeed) is { } feed)
            {
                EndMasterFeed(feed);
            }

            if (Volatile.Read(ref state.ReplicaFeed) is { } replica)
            {
                DropReplicaFeed(state, replica);
            }
        }
    }
}
