using System.Buffers.Binary;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Mycelis.Mesh;

/// <summary>
/// Collection data: every node keeps a <see cref="CollectionStore"/> per collection of its metadata. Only the
/// collection's master changes the data.
/// <list type="bullet">
/// <item><b>Changes.</b> The master applies a change at the next version, sends it to its active peers in one frame
/// each, and answers Done once at least one replica confirmed it (NotReplicated otherwise).</item>
/// <item><b>Lineage.</b> Each node knows, per collection, the masters its data came from: a list of (master, first
/// version written). Data A is a prefix of data B when A's lineage is a prefix of B's and A's version does not go
/// past the segment it ends in. A replica applies a change only when its data is a prefix of the master's and the
/// change makes the next version; otherwise it syncs.</item>
/// <item><b>Sync (catch-up).</b> The requester sends its version and lineage. When its data is a prefix of the
/// answering node's, the answer holds only the entries changed after its version (delete markers included);
/// otherwise every entry.</item>
/// <item><b>Take-over.</b> A node named master is not <c>Ready</c> until it caught up with the most advanced active
/// peer (all active peers must answer); until then it serves no change and no read. It retries at every heartbeat
/// cycle.</item>
/// </list>
/// </summary>
public sealed partial class MeshNode
{
    // Creates the store of a collection from its name and settings (MeshMetadata.SettingsOf).
    private readonly Func<string, string?, CollectionStore> storeFactory;
    private readonly MeshStorage? storage;
    private readonly MeshProduct? product;
    private readonly ConcurrentDictionary<string, CollectionState> stores = new(StringComparer.Ordinal);
    private readonly Lock storesSync = new();

    // Entries received in sync answers (changes or full copies), for tests.
    private long entriesSynced;

    // Heartbeat cycles run: which slice of its collections a node that masters more than a heartbeat carries sends.
    private int heartbeatRound;

    // The metadata the stores were last reconciled with (under storesSync).
    private MeshMetadata reconciled = MeshMetadata.Initial;

    private sealed class CollectionState(string name, CollectionStore store, LineageSegment[] lineage)
    {
        /// <summary>The master's state in its last heartbeat that named this collection (replicas only), or null.</summary>
        public volatile SeenMark? LastMark;

        /// <summary>The collection's current name (a rename moves the state), under <see cref="Sync"/>.</summary>
        public string Name { get; set; } = name;

        /// <summary>The collection was removed: nothing is saved for it any more (under <see cref="Sync"/>).</summary>
        public bool Removed { get; set; }

        public CollectionStore Store { get; } = store;

        /// <summary>Guards <see cref="Store"/>, <see cref="Lineage"/> and the saved copy.</summary>
        public Lock Sync { get; } = new();

        /// <summary>Master side: one change, read or take-over at a time, so changes reach every peer in version order.</summary>
        public SemaphoreSlim Writes { get; } = new(1, 1);

        /// <summary>Master side: puts and deletes waiting for group commit, in arrival order (locked on itself).</summary>
        public List<PendingChange> Queue { get; } = [];

        /// <summary>The masters this node's data came from, oldest first.</summary>
        public LineageSegment[] Lineage { get; set; } = lineage;

        /// <summary>For a store that persists itself: the lineage last saved in the node's storage (null: none yet).</summary>
        public LineageSegment[]? SavedLineage { get; set; }

        /// <summary>
        /// A transient collection (<see cref="TransientCollections"/>): the version this node reserved in its storage
        /// (its copy may reach it before the next save; -1: save at the next change, e.g. after a rename), under
        /// <see cref="Sync"/>.
        /// </summary>
        public long ReservedVersion { get; set; }

        /// <summary>
        /// A transient collection: the reservation found at start, so a version its data may have reached before the
        /// node stopped (0: none). A master that finds no copy left starts above it.
        /// </summary>
        public long VersionFloor { get; init; }

        /// <summary>As master: caught up with the most advanced active peer, so it may serve changes and reads.</summary>
        public volatile bool Ready;

        /// <summary>1 while a sync request is under way.</summary>
        public int Syncing;

        /// <summary>1 if another sync was asked for during the current one: it runs again when that one ends.</summary>
        public int SyncAgain;

        /// <summary>The streamed feed this node runs as master (it holds <see cref="Writes"/>), or null.</summary>
        public MasterFeed? MasterFeed;

        /// <summary>The streamed feed this node receives from the master, or null.</summary>
        public ReplicaFeed? ReplicaFeed;

        /// <summary>The store's version at times (timestamp, version), oldest first, for the marker purge (under <see cref="Sync"/>).</summary>
        public Queue<(long Timestamp, long Version)> VersionSamples { get; } = new();

        /// <summary>When the last sample was taken.</summary>
        public long LastSample { get; set; }
    }

    /// <summary>The data version of <paramref name="collection"/> on this node, or null if it has no such collection.</summary>
    public long? GetDataVersion(string collection) =>
        stores.TryGetValue(collection, out var state) ? Read(state, s => s.Version) : null;

    /// <summary>This node's copy of <paramref name="collection"/> in one line (version, items, lineage, ready), for tests.</summary>
    internal string DescribeData(string collection) =>
        !stores.TryGetValue(collection, out var state) ? $"{Self} {collection}: no store"
        : Read(state, s => $"{Self} {collection}: v{s.Version} base {s.BaseVersion}, {s.Count} items, lineage [{string.Join(", ", state.Lineage.Select(l => $"{l.Master}@{l.Start}"))}], " +
            $"{(state.Ready ? "ready" : "not ready")}, syncing {state.Syncing}, master {Metadata.MasterOf(collection)}, metadata v{Metadata.Version}");

    /// <summary>
    /// The store of <paramref name="collection"/> on this node, or null, for a product that brings its own store
    /// (<c>storeFactory</c>) and reads it directly. The node calls the store under its own lock: a product may only use
    /// what the store makes safe to call concurrently (such as lock-free reads of published snapshots).
    /// </summary>
    public CollectionStore? GetStore(string collection) => stores.TryGetValue(collection, out var state) ? state.Store : null;

    /// <summary>This node's copy of the item stored under <paramref name="key"/>, or null (it may be behind the master).</summary>
    public DataItem? GetItem(string collection, string key) => GetEntry(collection, key)?.Item;

    /// <summary>This node's copy of the item stored under <paramref name="key"/>, with its version, or null.</summary>
    /// <exception cref="InvalidOperationException">A secret value this node can not decrypt (<see cref="MeshSecrets"/>).</exception>
    public DataEntry? GetEntry(string collection, string key) =>
        stores.TryGetValue(collection, out var state) ? Opened(collection, Read(state, s => s.Get(key))) : null;

    /// <summary>What this node stores under <paramref name="key"/>, delete marker included (tests).</summary>
    internal DataEntry? GetStoredEntry(string collection, string key) =>
        stores.TryGetValue(collection, out var state) ? Read(state, s => s.GetEntry(key)) : null;

    /// <summary>
    /// This node's copy of every item of <paramref name="collection"/>, with their versions, or null if it has no such
    /// collection. Up to date on the collection's master; a replica's copy may be behind.
    /// </summary>
    /// <exception cref="InvalidOperationException">A secret value this node can not decrypt (<see cref="MeshSecrets"/>).</exception>
    public IReadOnlyList<DataEntry>? GetItems(string collection) =>
        stores.TryGetValue(collection, out var state) ? Opened(collection, Read(state, s => s.Items)) : null;

    /// <summary>
    /// This node's copy of <paramref name="collection"/>: its version and items, read together (one consistent state),
    /// or null if it has no such collection.
    /// </summary>
    /// <exception cref="InvalidOperationException">A secret value this node can not decrypt (<see cref="MeshSecrets"/>).</exception>
    public CollectionSnapshot? GetSnapshot(string collection) =>
        stores.TryGetValue(collection, out var state)
            ? Read(state, s => new CollectionSnapshot(s.Version, s.Items)) is var snapshot ? snapshot with { Items = Opened(collection, snapshot.Items) } : null
            : null;

    /// <summary>Version and item count of every collection on this node, in metadata order.</summary>
    public IReadOnlyList<CollectionDataStatus> DataStatus =>
        [.. Metadata.Collections
            .Select(name => stores.TryGetValue(name, out var state)
                ? ReadStatus(name, state)
                : null)
            .OfType<CollectionDataStatus>()];

    private static CollectionDataStatus ReadStatus(string name, CollectionState state)
    {
        lock (state.Sync)
        {
            return new CollectionDataStatus(name, state.Store.Version, state.Store.Count) { Lineage = state.Lineage, VersionFloor = state.VersionFloor };
        }
    }

    private static T Read<T>(CollectionState state, Func<CollectionStore, T> read)
    {
        lock (state.Sync)
        {
            return read(state.Store);
        }
    }

    /// <summary>
    /// Whether data at (<paramref name="version"/>, <paramref name="lineage"/>) is a prefix of the data at
    /// (<paramref name="ofVersion"/>, <paramref name="ofLineage"/>): same masters for the same versions, not further.
    /// </summary>
    internal static bool IsPrefix(IReadOnlyList<LineageSegment> lineage, long version, IReadOnlyList<LineageSegment> ofLineage, long ofVersion)
    {
        if (lineage.Count == 0)
        {
            return version == 0;
        }

        if (lineage.Count > ofLineage.Count)
        {
            return false;
        }

        for (var i = 0; i < lineage.Count; i++)
        {
            if (lineage[i] != ofLineage[i])
            {
                return false;
            }
        }

        var last = lineage.Count - 1;
        var end = last + 1 < ofLineage.Count ? ofLineage[last + 1].Start - 1 : ofVersion;
        return version <= end;
    }

    // ---- Changes ----

    /// <summary>Adds or replaces <paramref name="item"/>; see <see cref="ApplyAsync"/>.</summary>
    public Task<DataChangeResult> PutAsync(string collection, DataItem item, CancellationToken cancellationToken = default) =>
        ApplyAsync(collection, [DataOperation.Put(item)], cancellationToken);

    /// <summary>Adds or replaces every item, as one change; see <see cref="ApplyAsync"/>.</summary>
    public Task<DataChangeResult> PutManyAsync(string collection, IReadOnlyList<DataItem> items, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        return ApplyAsync(collection, [.. items.Select(item => DataOperation.Put(item))], cancellationToken);
    }

    /// <summary>Deletes the item stored under <paramref name="key"/> (a delete marker records it); see <see cref="ApplyAsync"/>.</summary>
    public Task<DataChangeResult> DeleteAsync(string collection, string key, CancellationToken cancellationToken = default) =>
        ApplyAsync(collection, [DataOperation.Delete(key)], cancellationToken);

    /// <summary>
    /// Applies <paramref name="operations"/> to <paramref name="collection"/> as one change (one version, one frame on
    /// each hop, all or nothing): here if this node is the collection's master, otherwise by routing it to the master
    /// and waiting up to <see cref="MeshOptions.ForwardTimeout"/> for the answer. Done means the master applied it and at
    /// least one replica confirmed it.
    /// </summary>
    public Task<DataChangeResult> ApplyAsync(string collection, IReadOnlyList<DataOperation> operations, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operations);
        return ChangeAsync(collection, DataChange.Apply(operations), cancellationToken);
    }

    /// <summary>
    /// Replaces the whole content of <paramref name="collection"/> with <paramref name="items"/>, as a new version in
    /// which every item has that version: built aside on each node and switched in one step, without touching the
    /// current content until then. No key may appear twice; an empty list empties the collection. A feed with exactly
    /// the current content makes no version and answers Unchanged. Routed and confirmed like <see cref="ApplyAsync"/>.
    /// </summary>
    public Task<DataChangeResult> FeedAsync(string collection, IReadOnlyList<DataItem> items, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        return ChangeAsync(collection, DataChange.Feed(items), cancellationToken);
    }

    private async Task<DataChangeResult> ChangeAsync(string collection, DataChange change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(collection);
        var master = Metadata.MasterOf(collection);
        if (master is null)
        {
            return new DataChangeResult(DataChangeStatus.UnknownCollection, 0, null);
        }

        if (master == Self)
        {
            return await ApplyAsMasterAsync(collection, change, cancellationToken).ConfigureAwait(false);
        }

        var ack = ConnectionTo(master) is { } connection
            ? await RequestFromPeerAsync(
                connection, MessageKind.DataPutForward, id => DataMessages.SerializeForward(id, collection, change), cancellationToken)
                .ConfigureAwait(false)
            : null;

        return ack is not null && DataMessages.TryParseAckBody(ack, out var status, out var version, out var message, out var conflict)
            ? new DataChangeResult(status, version, master, message, conflict)
            : new DataChangeResult(DataChangeStatus.Unreachable, GetDataVersion(collection) ?? 0, master);
    }

    /// <summary>
    /// The master's side of a change. A feed runs alone: applied at the next version, replicated, confirmed. Puts and
    /// deletes go through <b>group commit</b>: each request joins the collection's queue, and whoever holds
    /// <c>Writes</c> commits everything queued as one change (one version, one frame per peer, one confirmation), so
    /// the requests that arrive while a change waits for its replica go together in the next round trip. Each request
    /// is still checked alone (store, product) and stays all or nothing; requests committed together share a version.
    /// </summary>
    private async Task<DataChangeResult> ApplyAsMasterAsync(string collection, DataChange change, CancellationToken cancellationToken)
    {
        if (!stores.TryGetValue(collection, out var state))
        {
            return new DataChangeResult(DataChangeStatus.UnknownCollection, 0, Metadata.MasterOf(collection));
        }

        if (change.Kind == DataChangeKind.FeedPage)
        {
            return await FeedPageAsMasterAsync(state, collection, change, cancellationToken).ConfigureAwait(false);
        }

        await EnsureReadyAsync(state, collection, cancellationToken).ConfigureAwait(false);
        if (change.Kind == DataChangeKind.Feed)
        {
            await state.Writes.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await FeedAsMasterAsync(state, collection, change, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                state.Writes.Release();
            }
        }

        var pending = new PendingChange(change);
        lock (state.Queue)
        {
            state.Queue.Add(pending);
        }

        // Taken from the queue and completed only under Writes: holding Writes with an incomplete request means it
        // is still queued, so the holder commits it (with whatever else is queued).
        while (!pending.Result.Task.IsCompleted)
        {
            try
            {
                await state.Writes.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                lock (state.Queue)
                {
                    if (state.Queue.Remove(pending))
                    {
                        throw;
                    }
                }

                // Taken by the group being committed: its answer follows.
                break;
            }

            try
            {
                if (!pending.Result.Task.IsCompleted)
                {
                    await CommitGroupAsync(state, collection).ConfigureAwait(false);
                }
            }
            finally
            {
                state.Writes.Release();
            }
        }

        return await pending.Result.Task.ConfigureAwait(false);
    }

    /// <summary>A put/delete request waiting in its collection's queue for group commit.</summary>
    private sealed class PendingChange(DataChange change)
    {
        public DataChange Change { get; } = change;

        /// <summary>An upper bound of its operations' bytes in a replicate frame.</summary>
        public long Size { get; } = change.Operations.Sum(o =>
            32L + (3L * (o.Key?.Length ?? 0)) + (o.Item is { } item ? (8L * item.Indexes.Length) + item.Value.Length : 0));

        public TaskCompletionSource<DataChangeResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Under <c>Writes</c>: takes the queued requests (the first always, then while the frame stays well under
    /// <see cref="MeshOptions.MaxMessageSize"/>), checks each, commits the accepted ones as one change and answers them all.
    /// </summary>
    private async Task CommitGroupAsync(CollectionState state, string collection)
    {
        List<PendingChange> group = [];
        lock (state.Queue)
        {
            var budget = Math.Max(0L, options.MaxMessageSize - (64L * 1024));
            long size = 0;
            foreach (var request in state.Queue)
            {
                if (group.Count > 0 && size + request.Size > budget)
                {
                    break;
                }

                group.Add(request);
                size += request.Size;
            }

            state.Queue.RemoveRange(0, group.Count);
        }

        try
        {
            await CommitAsync(state, collection, group).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            foreach (var request in group)
            {
                request.Result.TrySetException(e);
            }
        }
    }

    private async Task CommitAsync(CollectionState state, string collection, List<PendingChange> group)
    {
        if (!IsActive || Metadata.MasterOf(collection) != Self || !state.Ready)
        {
            var result = new DataChangeResult(DataChangeStatus.NotMaster, Read(state, s => s.Version), Metadata.MasterOf(collection));
            group.ForEach(r => r.Result.TrySetResult(result));
            return;
        }

        long current;
        LineageSegment[] lineage;
        List<PendingChange> accepted = [];
        lock (state.Sync)
        {
            current = state.Store.Version;
            lineage = state.Lineage;

            // Keys written by the requests accepted before in this group: their version is about to change, so a
            // condition on one of them fails (conservative if that request is then rejected by the product).
            HashSet<string>? written = null;
            foreach (var request in group)
            {
                if (request.Change.Operations.Count == 0 || !request.Change.Operations.All(state.Store.CanApply))
                {
                    request.Result.TrySetResult(new DataChangeResult(DataChangeStatus.InvalidItem, current, Self));
                }
                else if (FailedCondition(state.Store, request.Change.Operations, written) is { } conflict)
                {
                    request.Result.TrySetResult(new DataChangeResult(DataChangeStatus.Conflict, current, Self, Conflict: conflict));
                }
                else
                {
                    accepted.Add(request);
                    if (group.Count > 1)
                    {
                        written ??= new HashSet<string>(StringComparer.Ordinal);
                        foreach (var operation in request.Change.Operations)
                        {
                            if (operation.Key is { } key)
                            {
                                written.Add(key);
                            }
                        }
                    }
                }
            }
        }

        // The product's rules, outside the store's lock (it may read other collections), against the content before
        // the group. Writes keeps the collection's changes one group at a time.
        for (var i = accepted.Count - 1; i >= 0; i--)
        {
            if (Validate(collection, accepted[i].Change) is { } reason)
            {
                accepted[i].Result.TrySetResult(new DataChangeResult(DataChangeStatus.Rejected, current, Self, reason));
                accepted.RemoveAt(i);
            }
        }

        if (MeshAccess.IsReserved(collection))
        {
            CheckAccessChanges(state, accepted, current);
        }

        if (accepted.Count == 0)
        {
            return;
        }

        // Check the frame before changing anything: a peer drops a connection that sends a frame over its limit. The
        // size estimate keeps groups well under it; if a group still does not fit, its first request goes alone and
        // the others back to the head of the queue.
        var version = current + 1;

        // A secret collection's values are sealed here, after the checks (which see them in clear), before anything keeps them.
        if (Sealed(collection, Merged(accepted), out var sealError) is not { } change)
        {
            var refused = new DataChangeResult(DataChangeStatus.Rejected, current, Self, sealError);
            accepted.ForEach(r => r.Result.TrySetResult(refused));
            return;
        }

        // Built once, in a pooled buffer: its size is the check, and every replica gets it with its own id.
        var replicate = DataMessages.RentReplicateBody(collection, version, lineage, change);
        try
        {
            if (accepted.Count > 1 && !FitsFrame(replicate))
            {
                lock (state.Queue)
                {
                    state.Queue.InsertRange(0, accepted.Skip(1));
                }

                accepted.RemoveRange(1, accepted.Count - 1);
                change = Sealed(collection, Merged(accepted), out _)!;
                replicate.Dispose();
                replicate = DataMessages.RentReplicateBody(collection, version, lineage, change);
            }

            if (!FitsFrame(replicate))
            {
                accepted[0].Result.TrySetResult(new DataChangeResult(DataChangeStatus.TooLarge, current, Self));
                return;
            }

            await CommitGroupAsync(state, collection, accepted, current, version, lineage, change, replicate).ConfigureAwait(false);
        }
        finally
        {
            replicate.Dispose();
        }
    }

    private async Task CommitGroupAsync(
        CollectionState state, string collection, List<PendingChange> accepted, long current, long version, LineageSegment[] lineage, DataChange change,
        PooledBufferStream replicate)
    {

        bool saved;
        lock (state.Sync)
        {
            var changed = AsEntries(change.Operations, version);
            saved = TryChange(
                state, version, state.Store.BaseVersion, lineage, () => Merged(state.Store, changed), changed, () => state.Store.Apply(change.Operations, version));
        }

        if (!saved)
        {
            var failed = new DataChangeResult(DataChangeStatus.StorageFailed, current, Self);
            accepted.ForEach(r => r.Result.TrySetResult(failed));
            return;
        }

        logger.LogDebug("{Collection} v{Version}: {Requests} request(s), {Count} operation(s)", collection, version, accepted.Count, change.Operations.Count);

        // The group serves many callers: one caller's cancellation does not cut its replication short.
        var confirmed = await ReplicateAsync(replicate.WrittenMemory, CancellationToken.None).ConfigureAwait(false);
        if (!confirmed)
        {
            logger.LogWarning("{Collection} v{Version}: no replica confirmed the change", collection, version);
        }

        var outcome = new DataChangeResult(confirmed ? DataChangeStatus.Done : DataChangeStatus.NotReplicated, version, Self);
        accepted.ForEach(r => r.Result.TrySetResult(outcome));
    }

    /// <summary>
    /// The access list's rules (<see cref="MeshAccess.CheckList"/>), request after request on the list as the earlier
    /// accepted ones of the group leave it: two requests that each remove an admin can not leave none together.
    /// </summary>
    private void CheckAccessChanges(CollectionState state, List<PendingChange> accepted, long current)
    {
        Dictionary<string, byte[]> list;
        lock (state.Sync)
        {
            list = state.Store.Items.ToDictionary(e => e.Key, e => e.Item!.Value, StringComparer.Ordinal);
        }

        for (var i = 0; i < accepted.Count; i++)
        {
            var next = new Dictionary<string, byte[]>(list, StringComparer.Ordinal);
            foreach (var operation in accepted[i].Change.Operations)
            {
                if (operation.Item is { Key: { } key } item)
                {
                    next[key] = item.Value;
                }
                else if (operation.Key is { } deleted)
                {
                    next.Remove(deleted);
                }
            }

            if (MeshAccess.CheckList(next.Select(p => (p.Key, p.Value))) is { } reason)
            {
                accepted[i].Result.TrySetResult(new DataChangeResult(DataChangeStatus.Rejected, current, Self, reason));
                accepted.RemoveAt(i--);
            }
            else
            {
                list = next;
            }
        }
    }

    /// <summary>The group's requests as one change, without their conditions (checked here; replicas apply as told).</summary>
    private static DataChange Merged(List<PendingChange> requests) =>
        requests.Count == 1 && requests[0].Change.Operations.All(o => o.ExpectedVersion is null)
            ? requests[0].Change
            : DataChange.Apply([.. requests.SelectMany(r => r.Change.Operations).Select(o => o.Unconditional())]);

    /// <summary>
    /// The first operation whose expected version is not the stored item's (a key in <paramref name="written"/> never
    /// matches: an earlier request of the group changes it), or null if every condition holds. Under <c>Sync</c>.
    /// </summary>
    private static DataConflict? FailedCondition(CollectionStore store, IReadOnlyList<DataOperation> operations, HashSet<string>? written)
    {
        foreach (var operation in operations)
        {
            if (operation.ExpectedVersion is not { } expected || operation.Key is not { } key)
            {
                continue;
            }

            var actual = store.VersionOf(key) ?? DataOperation.Absent;
            if (written?.Contains(key) == true || actual != expected)
            {
                return new DataConflict(key, actual);
            }
        }

        return null;
    }

    /// <summary>Whether the replicated change fits a frame: kind byte, request id, body.</summary>
    private bool FitsFrame(PooledBufferStream replicate) => 1L + sizeof(uint) + replicate.Length <= options.MaxMessageSize;

    /// <summary>A feed, alone under <c>Writes</c>: built aside, switched in at the next version, replicated, confirmed.</summary>
    private async Task<DataChangeResult> FeedAsMasterAsync(CollectionState state, string collection, DataChange change, CancellationToken cancellationToken)
    {
        if (!IsActive || Metadata.MasterOf(collection) != Self || !state.Ready)
        {
            return new DataChangeResult(DataChangeStatus.NotMaster, Read(state, s => s.Version), Metadata.MasterOf(collection));
        }

        // Sealed before the Unchanged check: sealing is deterministic, so the same content gives the same stored bytes.
        if (Sealed(collection, change, out var sealError) is not { } stored)
        {
            return new DataChangeResult(DataChangeStatus.Rejected, Read(state, s => s.Version), Self, sealError);
        }

        long current;
        LineageSegment[] lineage;
        bool unchanged;
        lock (state.Sync)
        {
            current = state.Store.Version;
            lineage = state.Lineage;
            if (!state.Store.CanFeed(stored.Items))
            {
                return new DataChangeResult(DataChangeStatus.InvalidItem, current, Self);
            }

            unchanged = state.Store.HasSameContent(stored.Items);
        }

        if (Validate(collection, change) is { } reason)
        {
            return new DataChangeResult(DataChangeStatus.Rejected, current, Self, reason);
        }

        if (unchanged)
        {
            return new DataChangeResult(DataChangeStatus.Unchanged, current, Self);
        }

        var version = current + 1;
        using var replicate = DataMessages.RentReplicateBody(collection, version, lineage, stored);
        if (!FitsFrame(replicate))
        {
            return new DataChangeResult(DataChangeStatus.TooLarge, current, Self);
        }

        if (!Feed(state, stored.Items, version))
        {
            return new DataChangeResult(DataChangeStatus.StorageFailed, current, Self);
        }

        logger.LogDebug("{Collection} v{Version}: feed of {Count} item(s)", collection, version, change.Operations.Count);
        var confirmed = await ReplicateAsync(replicate.WrittenMemory, cancellationToken).ConfigureAwait(false);
        if (!confirmed)
        {
            logger.LogWarning("{Collection} v{Version}: no replica confirmed the change", collection, version);
        }

        return new DataChangeResult(confirmed ? DataChangeStatus.Done : DataChangeStatus.NotReplicated, version, Self);
    }

    /// <summary>
    /// Builds the new content aside, without the store's lock (reads of the current content go on), then saves it and
    /// switches to it under the lock. Nothing changes if building or saving fails (returns false for the latter).
    /// </summary>
    private bool Feed(CollectionState state, IReadOnlyList<DataItem> items, long version)
    {
        CollectionFeed feed;
        lock (state.Sync)
        {
            feed = state.Store.BeginFeed(version);
        }

        using (feed)
        {
            foreach (var item in items)
            {
                feed.Add(item);
            }

            lock (state.Sync)
            {
                if (!TryChange(state, version, version, state.Lineage, () => Fed(items, version), null, feed.Commit))
                {
                    return false;
                }
            }
        }

        return true;
    }

    // ---- Storage ----

    /// <summary>
    /// Saves the state the collection will have after a change, before the change is made in memory (under the
    /// state's lock): what a node confirms or replicates is on its disk. Returns false if it could not be saved; the
    /// change must then not be made.
    /// </summary>
    /// <param name="entries">Every entry after the change, computed only if the storage keeps whole copies.</param>
    /// <param name="changed">The entries the change sets, if it amends the saved copy; null to replace it whole.</param>
    private bool TrySave(
        CollectionState state, long version, long baseVersion, LineageSegment[] lineage, Func<IReadOnlyList<DataEntry>> entries, IReadOnlyList<DataEntry>? changed = null)
    {
        if (storage is null || state.Removed)
        {
            return true;
        }

        try
        {
            if (TransientCollections.IsTransient(state.Name))
            {
                // Nothing on disk but a reservation of versions, renewed when the copy passes it.
                if (version > state.ReservedVersion || state.ReservedVersion < 0)
                {
                    var reserved = Math.Max(version, state.VersionFloor) + TransientCollections.VersionReservation;
                    storage.SaveCollection(new StoredCollection(state.Name, reserved, reserved, [], []));
                    state.ReservedVersion = reserved;
                }
            }
            else if (state.Store.PersistsItself)
            {
                // The store saves its entries itself: keep only the lineage, when it changed.
                if (state.SavedLineage is null || !state.SavedLineage.SequenceEqual(lineage))
                {
                    storage.SaveCollection(new StoredCollection(state.Name, version, baseVersion, lineage, []));
                    state.SavedLineage = lineage;
                }
            }
            else if (changed is not null)
            {
                storage.SaveChanges(new StoredCollection(state.Name, version, baseVersion, lineage, changed), entries);
            }
            else
            {
                storage.SaveCollection(new StoredCollection(state.Name, version, baseVersion, lineage, entries()));
            }

            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogError(e, "{Collection}: could not save v{Version}", state.Name, version);
            return false;
        }
    }

    /// <summary>
    /// Whether a sync or streamed feed must gather the entries it loads, for the node's storage to save them whole: not
    /// for a store that saves itself, nor for a transient collection (nothing on disk).
    /// </summary>
    private bool GathersEntries(CollectionState state) =>
        storage is not null && !state.Store.PersistsItself && !TransientCollections.IsTransient(state.Name);

    /// <summary>
    /// <see cref="TrySave"/>, then makes <paramref name="change"/> (under the state's lock). A store that persists itself
    /// saves in the change: an I/O failure there leaves it unchanged, and returns false like a failed save.
    /// </summary>
    private bool TryChange(
        CollectionState state,
        long version,
        long baseVersion,
        LineageSegment[] lineage,
        Func<IReadOnlyList<DataEntry>> entries,
        IReadOnlyList<DataEntry>? changed,
        Action change)
    {
        if (!TrySave(state, version, baseVersion, lineage, entries, changed))
        {
            return false;
        }

        try
        {
            change();
            return true;
        }
        catch (Exception e) when (state.Store.PersistsItself && e is IOException or UnauthorizedAccessException)
        {
            logger.LogError(e, "{Collection}: the store could not save v{Version}", state.Name, version);
            return false;
        }
    }

    private void RemoveStore(CollectionStore store, string collection)
    {
        try
        {
            store.Removed();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogError(e, "{Collection}: the store could not delete its files", collection);
        }

        store.Dispose();
    }

    private bool TrySaveMetadata(MeshMetadata saved)
    {
        if (storage is null)
        {
            return true;
        }

        try
        {
            storage.SaveMetadata(saved);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogError(e, "Could not save metadata v{Version}", saved.Version);
            return false;
        }
    }

    private void TryDeleteSaved(string collection)
    {
        try
        {
            storage?.DeleteCollection(collection);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogError(e, "{Collection}: could not delete its saved copy", collection);
        }
    }

    /// <summary>Every entry of <paramref name="store"/> with <paramref name="changed"/> stored over them.</summary>
    /// <param name="keepNewer">As <see cref="CollectionStore.CatchUp"/>: an entry older than the stored one is skipped.</param>
    private static IReadOnlyList<DataEntry> Merged(CollectionStore store, IEnumerable<DataEntry> changed, bool keepNewer = false)
    {
        var all = store.Entries.ToDictionary(e => e.Key, StringComparer.Ordinal);
        foreach (var entry in changed)
        {
            if (!keepNewer || !all.TryGetValue(entry.Key, out var current) || current.Version <= entry.Version)
            {
                all[entry.Key] = entry;
            }
        }

        return [.. all.Values];
    }

    private static IReadOnlyList<DataEntry> AsEntries(IReadOnlyList<DataOperation> operations, long version) =>
        [.. operations.Select(o => new DataEntry(o.Key!, version, o.Item))];

    private static IReadOnlyList<DataEntry> Fed(IReadOnlyList<DataItem> items, long version) =>
        [.. items.Select(i => new DataEntry(i.Key!, version, i))];

    /// <summary>
    /// At <see cref="Start"/>: reloads the saved metadata and collections. No store is Ready: a master takes over again,
    /// a replica catches up from its master, as after a reactivation. Saved collections the metadata no longer has are
    /// deleted.
    /// </summary>
    private void Restore()
    {
        if (storage is null)
        {
            return;
        }

        var saved = storage.LoadMetadata() ?? MeshMetadata.Initial;
        RestoreConsensus(storage.LoadConsensus());
        Dictionary<string, StoredCollection> collections = new(StringComparer.Ordinal);
        foreach (var collection in storage.LoadCollections())
        {
            collections[collection.Name] = collection;
        }

        lock (storesSync)
        {
            foreach (var name in saved.Collections)
            {
                var store = storeFactory(name, saved.SettingsOf(name));
                LineageSegment[] lineage = [];
                var found = collections.Remove(name, out var collection);
                if (TransientCollections.IsTransient(name))
                {
                    // Its data was never saved: the copy comes back from the peers, or starts empty above the reservation.
                    var floor = found ? collection!.Version : 0;
                    stores[name] = new CollectionState(name, store, lineage) { VersionFloor = floor, ReservedVersion = floor };
                    continue;
                }

                if (found)
                {
                    lineage = [.. collection!.Lineage];
                }

                if (store.PersistsItself)
                {
                    // The store reloads its own files; the node's storage keeps only the lineage.
                    store.Restore();
                }
                else if (found)
                {
                    store.Load(collection!.Entries, collection.Version, collection.BaseVersion);
                }

                stores[name] = new CollectionState(name, store, lineage) { SavedLineage = found ? lineage : null };
            }

            reconciled = saved;
        }

        foreach (var orphan in collections.Keys)
        {
            TryDeleteSaved(orphan);
            RemoveStore(storeFactory(orphan, null), orphan); // Only to delete its files: its settings are gone with it.
        }

        Volatile.Write(ref metadata, saved);
        logger.LogInformation("Restored metadata v{Version} and {Count} collection(s)", saved.Version, saved.Collections.Count);
    }

    /// <summary>
    /// Sends the change to every active peer (all sends complete before returning, so the next change follows it on
    /// every connection), then waits up to <see cref="MeshOptions.ForwardTimeout"/> for one replica to confirm it.
    /// </summary>
    /// <param name="body">The replicated change without its request id (<see cref="DataMessages.RentReplicateBody"/>):
    /// each peer gets it with its own id in front. Read only until the sends complete.</param>
    private async Task<bool> ReplicateAsync(ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        PeerConnection[] targets;
        lock (sync)
        {
            targets = [.. connections.Values.Where(c => health.IsActive(c.Remote))];
        }

        var requests = targets.Select(connection =>
        {
            var id = (uint)Interlocked.Increment(ref lastRequestId);
            var answer = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingRequests[id] = answer;
            return (Connection: connection, Id: id, Answer: answer);
        }).ToList();

        try
        {
            await Task.WhenAll(requests.Select(r => SendQuietlyAsync(r.Connection, MessageKind.DataReplicate, IdPrefix(r.Id), body))).ConfigureAwait(false);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
            var deadline = Task.Delay(options.ForwardTimeout, timeProvider, timeout.Token);
            List<Task<byte[]>> waiting = [.. requests.Select(r => r.Answer.Task)];
            while (waiting.Count > 0)
            {
                var done = await Task.WhenAny([.. waiting, deadline]).ConfigureAwait(false);
                if (done == deadline)
                {
                    return false;
                }

                var answer = (Task<byte[]>)done;
                waiting.Remove(answer);
                if (await answer.ConfigureAwait(false) is [1])
                {
                    await timeout.CancelAsync().ConfigureAwait(false);
                    return true;
                }
            }

            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            foreach (var request in requests)
            {
                pendingRequests.TryRemove(request.Id, out _);
            }
        }
    }

    private void OnForwardedChange(PeerConnection connection, ReadOnlySpan<byte> body)
    {
        if (!DataMessages.TryParseForward(body, out var id, out var collection, out var change))
        {
            logger.LogWarning("Ignored invalid data change from {Remote}", connection.Remote);
            return;
        }

        _ = ApplyForwardedChangeAsync(connection, id, collection, change);
    }

    private async Task ApplyForwardedChangeAsync(PeerConnection connection, uint id, string collection, DataChange change)
    {
        try
        {
            var result = await ApplyAsMasterAsync(collection, change, lifetime.Token).ConfigureAwait(false);
            await SendQuietlyAsync(connection, MessageKind.DataPutAck, DataMessages.SerializeAck(id, result.Status, result.Version, result.Message, result.Conflict)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// A replica receives a change from the master: applied (and confirmed) if this node's data is a prefix of the
    /// master's and the change makes the next version; confirmed without applying if already held; otherwise refused,
    /// and the replica catches up. A feed is applied whenever it is newer than the replica's data: it does not depend on
    /// the previous content, so it also brings a replica that was behind up to date.
    /// </summary>
    private void OnDataReplicate(PeerConnection connection, ReadOnlySpan<byte> body)
    {
        if (DropReplicatedChanges)
        {
            return;
        }

        if (!DataMessages.TryParseReplicate(body, out var id, out var collection, out var version, out var lineage, out var change))
        {
            logger.LogWarning("Ignored invalid data change from {Remote}", connection.Remote);
            return;
        }

        if (change.Kind == DataChangeKind.FeedPage)
        {
            OnFeedPage(connection, id, collection, version, [.. lineage], change);
            return;
        }

        // Only from a master this node sees active: one it disabled (no heartbeat from it for a while) may already be
        // replaced, and its change, confirmed by this ack, would be lost when the new master takes over without it.
        var applied = false;
        var saveFailed = false;
        if (IsActive && Metadata.MasterOf(collection) == connection.Remote && health.IsActive(connection.Remote) && stores.TryGetValue(collection, out var state))
        {
            lock (state.Sync)
            {
                var local = state.Store.Version;
                if (change.Kind == DataChangeKind.Feed && version > local && state.Store.CanFeed(change.Items))
                {
                    saveFailed = !TryChange(state, version, version, [.. lineage], () => Fed(change.Items, version), null, () =>
                    {
                        using var feed = state.Store.BeginFeed(version);
                        foreach (var item in change.Items)
                        {
                            feed.Add(item);
                        }

                        feed.Commit();
                    });
                    if (!saveFailed)
                    {
                        state.Lineage = [.. lineage];
                        applied = true;
                    }
                }
                else if (change.Kind == DataChangeKind.Apply && version == local + 1 && IsPrefix(state.Lineage, local, lineage, version)
                    && change.Operations.All(state.Store.CanApply))
                {
                    var changed = AsEntries(change.Operations, version);
                    saveFailed = !TryChange(
                        state, version, state.Store.BaseVersion, [.. lineage], () => Merged(state.Store, changed), changed, () => state.Store.Apply(change.Operations, version));
                    if (!saveFailed)
                    {
                        state.Lineage = [.. lineage];
                        applied = true;
                    }
                }
                else if (version <= local && IsPrefix(lineage, version, state.Lineage, local))
                {
                    applied = true; // Already held.
                }
            }

            if (!applied && !saveFailed)
            {
                _ = SyncAsync(state, collection, connection);
            }
        }

        _ = SendQuietlyAsync(connection, MessageKind.DataReplicateAck, DataMessages.SerializeReplicateAck(id, applied));
    }

    private string? Validate(string collection, DataChange change)
    {
        if (MeshAccess.IsReserved(collection))
        {
            // Checked as a whole by CheckAccessChanges; no product rules here.
            return change.Kind == DataChangeKind.Apply ? null : "The access list takes changes, not feeds.";
        }

        if (product is null)
        {
            return null;
        }

        try
        {
            return product.ValidateChange(this, collection, change);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "{Collection}: the product's validation failed", collection);
            return $"Validation failed: {e.Message}";
        }
    }

    // ---- Product requests ----

    /// <summary>
    /// Runs a product request (<see cref="MeshProduct.HandleRequestAsync"/>) on the master of its collection: here if
    /// this node is the master, otherwise by routing it there and waiting up to <see cref="MeshOptions.ForwardTimeout"/>.
    /// A read from a replica (<see cref="ReadFrom.Replica"/>) runs here on this node's copy when it can
    /// (<see cref="TryServeFromReplicaAsync"/>), else on the master likewise.
    /// </summary>
    public async Task<ProductResult> RequestAsync(ProductRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var master = Metadata.MasterOf(request.Collection);
        if (master is null)
        {
            return new ProductResult(ProductStatus.UnknownCollection, 0, null, []);
        }

        if (master != Self && request.ReadFrom == ReadFrom.Replica
            && await TryServeFromReplicaAsync(request, cancellationToken).ConfigureAwait(false) is { } local)
        {
            return local with { Master = master };
        }

        if (master == Self)
        {
            var (status, version, body) = await HandleAsMasterAsync(request, cancellationToken).ConfigureAwait(false);
            return new ProductResult(status, version, Self, body);
        }

        var ack = ConnectionTo(master) is { } connection
            ? await RequestFromPeerAsync(
                connection, MessageKind.ProductForward, id => DataMessages.SerializeProductForward(id, request), cancellationToken)
                .ConfigureAwait(false)
            : null;

        return ack is not null && DataMessages.TryParseProductAckBody(ack, out var ackStatus, out var ackVersion, out var ackBody)
            ? new ProductResult(ackStatus, ackVersion, master, ackBody)
            : new ProductResult(ProductStatus.Unreachable, GetDataVersion(request.Collection) ?? 0, master, []);
    }

    private long replicaReads;

    /// <summary>Product reads this node answered from its own copy as a replica (<see cref="ReadFrom.Replica"/>), since it started.</summary>
    public long ReplicaReads => Interlocked.Read(ref replicaReads);

    /// <summary>
    /// Serves a read from this node's copy, as a replica, if the product allows the operation there, this node is
    /// active (an inactive node gets no changes), its copy holds data (some master's lineage: not a store still
    /// waiting for its first sync) and is at least <see cref="ProductRequest.MinVersion"/>. Null otherwise: the
    /// request then goes to the master.
    /// </summary>
    private async Task<ProductResult?> TryServeFromReplicaAsync(ProductRequest request, CancellationToken cancellationToken)
    {
        if (product is null || !IsActive || !product.CanServeFromReplica(request.Operation)
            || !stores.TryGetValue(request.Collection, out var state))
        {
            return null;
        }

        var (version, lineage) = ReadVersionAndLineage(state);
        if (lineage.Length == 0 || version < request.MinVersion)
        {
            return null;
        }

        Interlocked.Increment(ref replicaReads);
        var reply = await RunProductAsync(request, cancellationToken).ConfigureAwait(false);
        return new ProductResult(reply.Status, version, null, reply.Body);
    }

    /// <summary>Runs the product's handler; an exception becomes Failed, an answer over one frame TooLarge.</summary>
    private async Task<ProductReply> RunProductAsync(ProductRequest request, CancellationToken cancellationToken)
    {
        ProductReply reply;
        try
        {
            reply = await product!.HandleRequestAsync(this, request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "{Collection}: product operation {Operation} failed", request.Collection, request.Operation);
            reply = ProductReply.Failed(e.Message);
        }

        // The forwarded answer is the biggest frame: kind + id + status + version + body, plus the master's address for a client.
        var size = 1L + sizeof(uint) + 1 + sizeof(long) + WireFormat.MaxAddressSize + reply.Body.Length;
        return size > options.MaxMessageSize ? new ProductReply(ProductStatus.TooLarge, []) : reply;
    }

    /// <summary>
    /// The master's side of a product request: needs <c>Ready</c> (taking over first if needed), like a read. The
    /// handler runs without the collection's locks; its answer must fit one frame.
    /// </summary>
    private async Task<(ProductStatus Status, long Version, byte[] Body)> HandleAsMasterAsync(ProductRequest request, CancellationToken cancellationToken)
    {
        if (!stores.TryGetValue(request.Collection, out var state))
        {
            return (ProductStatus.UnknownCollection, 0, []);
        }

        await EnsureReadyAsync(state, request.Collection, cancellationToken).ConfigureAwait(false);
        var version = Read(state, s => s.Version);
        if (!IsActive || Metadata.MasterOf(request.Collection) != Self || !state.Ready)
        {
            return (ProductStatus.NotMaster, version, []);
        }

        if (product is null)
        {
            return (ProductStatus.UnknownOperation, version, []);
        }

        var reply = await RunProductAsync(request, cancellationToken).ConfigureAwait(false);
        return (reply.Status, version, reply.Body);
    }

    private void OnForwardedProductRequest(PeerConnection connection, ReadOnlySpan<byte> body)
    {
        if (!DataMessages.TryParseProductForward(body, out var id, out var request))
        {
            logger.LogWarning("Ignored invalid product request from {Remote}", connection.Remote);
            return;
        }

        _ = HandleForwardedProductRequestAsync(connection, id, request);
    }

    private async Task HandleForwardedProductRequestAsync(PeerConnection connection, uint id, ProductRequest request)
    {
        try
        {
            var (status, version, body) = await HandleAsMasterAsync(request, lifetime.Token).ConfigureAwait(false);
            await SendQuietlyAsync(connection, MessageKind.ProductAck, DataMessages.SerializeProductAck(id, status, version, body)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    // ---- Reads ----

    /// <summary>The item stored under <paramref name="key"/>, read on the collection's master (routed if needed).</summary>
    public Task<DataQueryResult> GetOneAsync(string collection, string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        return QueryAsync(DataQuery.One, collection, key, cancellationToken);
    }

    /// <summary>Every item of <paramref name="collection"/>, read on its master (routed if needed), in one frame.</summary>
    public Task<DataQueryResult> GetAllAsync(string collection, CancellationToken cancellationToken = default) =>
        QueryAsync(DataQuery.All, collection, null, cancellationToken);

    private async Task<DataQueryResult> QueryAsync(DataQuery query, string collection, string? key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(collection);
        var master = Metadata.MasterOf(collection);
        if (master is null)
        {
            return new DataQueryResult(DataChangeStatus.UnknownCollection, 0, null, []);
        }

        if (master == Self)
        {
            var (status, version, entries) = await QueryAsMasterAsync(query, collection, key, cancellationToken).ConfigureAwait(false);
            return new DataQueryResult(status, version, Self, entries);
        }

        var ack = ConnectionTo(master) is { } connection
            ? await RequestFromPeerAsync(
                connection, MessageKind.DataQueryForward, id => DataMessages.SerializeQueryForward(id, query, collection, key), cancellationToken)
                .ConfigureAwait(false)
            : null;

        return ack is not null && DataMessages.TryParseQueryAckBody(ack, out var ackStatus, out var ackVersion, out var ackEntries)
            ? new DataQueryResult(ackStatus, ackVersion, master, ackEntries)
            : new DataQueryResult(DataChangeStatus.Unreachable, GetDataVersion(collection) ?? 0, master, []);
    }

    /// <summary>
    /// The master's side of a read. Takes <c>Writes</c> and needs <c>Ready</c>, so a read never sees data a take-over
    /// has not caught up yet. The answer must fit one frame, or the result is TooLarge.
    /// </summary>
    private async Task<(DataChangeStatus Status, long Version, IReadOnlyList<DataEntry> Entries)> QueryAsMasterAsync(
        DataQuery query, string collection, string? key, CancellationToken cancellationToken)
    {
        if (!stores.TryGetValue(collection, out var state))
        {
            return (DataChangeStatus.UnknownCollection, 0, []);
        }

        await EnsureReadyAsync(state, collection, cancellationToken).ConfigureAwait(false);
        await state.Writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsActive || Metadata.MasterOf(collection) != Self || !state.Ready)
            {
                return (DataChangeStatus.NotMaster, Read(state, s => s.Version), []);
            }

            var (version, entries) = Read(state, s => (s.Version, query == DataQuery.One ? One(s.Get(key!)) : s.Items));
            try
            {
                entries = Opened(collection, entries);
            }
            catch (InvalidOperationException e)
            {
                logger.LogError("{Message}", e.Message);
                return (DataChangeStatus.Rejected, version, []);
            }

            // The forwarded answer is the biggest frame: id + status + version + entries.
            var size = DataMessages.SerializeQueryAck(0, DataChangeStatus.Done, version, entries).Length + 1L + WireFormat.MaxAddressSize;
            return size > options.MaxMessageSize
                ? (DataChangeStatus.TooLarge, version, [])
                : (DataChangeStatus.Done, version, entries);
        }
        finally
        {
            state.Writes.Release();
        }
    }

    private static IReadOnlyList<DataEntry> One(DataEntry? entry) => entry is null ? [] : [entry];

    private void OnForwardedQuery(PeerConnection connection, ReadOnlySpan<byte> body)
    {
        if (!DataMessages.TryParseQueryForward(body, out var id, out var query, out var collection, out var key))
        {
            logger.LogWarning("Ignored invalid data query from {Remote}", connection.Remote);
            return;
        }

        _ = ApplyForwardedQueryAsync(connection, id, query, collection, key);
    }

    private async Task ApplyForwardedQueryAsync(PeerConnection connection, uint id, DataQuery query, string collection, string? key)
    {
        try
        {
            var (status, version, entries) = await QueryAsMasterAsync(query, collection, key, lifetime.Token).ConfigureAwait(false);
            await SendQuietlyAsync(connection, MessageKind.DataQueryAck, DataMessages.SerializeQueryAck(id, status, version, entries)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    // ---- Catch-up ----

    /// <summary>
    /// Catches up from <paramref name="connection"/>'s peer. If a sync is already under way, it runs once more when that
    /// one ends: its answer may predate what led to this call.
    /// </summary>
    private async Task SyncAsync(CollectionState state, string collection, PeerConnection connection)
    {
        if (Interlocked.Exchange(ref state.Syncing, 1) == 1)
        {
            Volatile.Write(ref state.SyncAgain, 1);
            return;
        }

        try
        {
            do
            {
                Volatile.Write(ref state.SyncAgain, 0);
                await SyncOnceAsync(state, collection, connection).ConfigureAwait(false);
            }
            while (Volatile.Read(ref state.SyncAgain) == 1 && !lifetime.IsCancellationRequested);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            Volatile.Write(ref state.Syncing, 0);
        }
    }

    /// <summary>
    /// Asks the peer for what this node lacks: the changes after its version, or a full copy if its data is not a prefix
    /// of the peer's. Returns whether this node now holds the peer's version.
    /// </summary>
    /// <param name="takeOver">
    /// This node is master and catching up before it serves. Otherwise a master never loads data: its own is the
    /// reference, and a sync started before it took over must not overwrite later changes.
    /// </param>
    private async Task<bool> SyncOnceAsync(CollectionState state, string collection, PeerConnection connection, bool takeOver = false)
    {
        // A paged answer whose session expired between two pages starts again, a few times at most.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (await StreamSyncAsync(state, collection, connection, takeOver).ConfigureAwait(false) is { } synced)
            {
                return synced;
            }

            logger.LogInformation("{Collection}: the paged copy from {Remote} expired; starting again", collection, connection.Remote);
        }

        return false;
    }

    /// <summary>
    /// Pulls the peer's sync answer page by page and applies it as it comes, so it is never held whole in memory: the
    /// changes are stored page by page (the version moves at the last one), a full copy is built aside
    /// (<see cref="CollectionStore.BeginLoad"/>) and switched in once complete, so an interrupted copy changes nothing.
    /// Returns whether this node now holds the peer's version, or null if the peer dropped the answer between two pages.
    /// </summary>
    private async Task<bool?> StreamSyncAsync(CollectionState state, string collection, PeerConnection connection, bool takeOver)
    {
        var (local, lineage) = ReadVersionAndLineage(state);
        SnapshotPage? first = null;
        CollectionFeed? load = null;
        List<DataEntry>? gathered = null;
        uint session = 0;
        var received = 0;
        try
        {
            do
            {
                var offset = received;
                var answer = await RequestFromPeerAsync(
                    connection, MessageKind.DataSyncRequest, id => DataMessages.SerializeSyncRequest(id, collection, local, lineage, session, offset), lifetime.Token)
                    .ConfigureAwait(false);
                if (answer is null)
                {
                    return false;
                }

                if (!DataMessages.TryParseSnapshotPage(answer, out var page) || page.Collection != collection
                    || (first is not null && page.Kind is not SnapshotKind.Expired
                        && (page.Kind != first.Kind || page.Version != first.Version || page.Total != first.Total || page.Entries.Count == 0))
                    || offset + (long)page.Entries.Count > page.Total)
                {
                    logger.LogWarning("Ignored invalid copy of {Collection} from {Remote}", collection, connection.Remote);
                    return false;
                }

                Interlocked.Add(ref entriesSynced, page.Entries.Count);
                if (page.Kind == SnapshotKind.TooLarge)
                {
                    logger.LogError("{Collection}: an entry to catch up from {Remote} exceeds MaxMessageSize", collection, connection.Remote);
                    return false;
                }

                if (page.Kind == SnapshotKind.Expired)
                {
                    return null;
                }

                if (page.Kind == SnapshotKind.NotReady)
                {
                    logger.LogInformation("{Collection}: {Remote} is taking it over; catching up once it is ready", collection, connection.Remote);
                    return false;
                }

                if (first is null)
                {
                    first = page;
                    if (page.Kind == SnapshotKind.Full)
                    {
                        lock (state.Sync)
                        {
                            load = state.Store.BeginLoad(page.Version, page.BaseVersion);
                        }

                        // The node's storage saves whole copies of a store that does not save itself.
                        gathered = GathersEntries(state) ? [] : null;
                    }
                }

                received += page.Entries.Count;
                session = page.Session;
                if (received < first.Total && session == 0)
                {
                    logger.LogWarning("Ignored incomplete copy of {Collection} from {Remote}", collection, connection.Remote);
                    return false;
                }

                var last = received >= first.Total;
                if (load is not null)
                {
                    foreach (var entry in page.Entries)
                    {
                        load.AddEntry(entry);
                    }

                    gathered?.AddRange(page.Entries);
                }
                else if (!CatchUpPage(state, collection, connection, first, page.Entries, last, takeOver))
                {
                    return false;
                }
            }
            while (received < first.Total);

            if (load is null)
            {
                return true;
            }

            load.Complete();
            return CommitLoad(state, collection, connection, first, load, gathered, takeOver);
        }
        catch (ArgumentException e)
        {
            logger.LogWarning(e, "Ignored invalid copy of {Collection} from {Remote}", collection, connection.Remote);
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogError(e, "{Collection}: could not store the copy from {Remote}", collection, connection.Remote);
            return false;
        }
        finally
        {
            load?.Dispose();
        }
    }

    /// <summary>
    /// Stores a page of changes: the version stays until the last page, which moves it to the peer's and adopts its
    /// lineage. Returns false (stop) if the data is no longer a prefix of the peer's or the page could not be saved; for
    /// the last page, whether this node now holds the peer's version.
    /// </summary>
    private bool CatchUpPage(
        CollectionState state, string collection, PeerConnection connection, SnapshotPage answer, IReadOnlyList<DataEntry> entries, bool last, bool takeOver)
    {
        var (version, theirs) = (answer.Version, answer.Lineage);
        lock (state.Sync)
        {
            if (!takeOver && Metadata.MasterOf(collection) == Self)
            {
                return false;
            }

            var current = state.Store.Version;
            if (version >= current && IsPrefix(state.Lineage, current, theirs, version))
            {
                var (to, lineage) = last ? (version, [.. theirs]) : (current, state.Lineage);
                if (!TryChange(
                    state, to, state.Store.BaseVersion, lineage, () => Merged(state.Store, entries, keepNewer: true), entries, () => state.Store.CatchUp(entries, to)))
                {
                    return false;
                }

                if (last)
                {
                    state.Lineage = lineage;
                    logger.LogInformation("{Collection}: caught up to v{Version} with {Count} entries from {Remote}", collection, version, answer.Total, connection.Remote);
                }
            }
            else if (!last)
            {
                return false;
            }

            return !last || state.Store.Version >= version;
        }
    }

    /// <summary>Switches to a complete full copy, if still wanted. Returns whether this node now holds the peer's version.</summary>
    private bool CommitLoad(
        CollectionState state, string collection, PeerConnection connection, SnapshotPage answer, CollectionFeed load, List<DataEntry>? gathered, bool takeOver)
    {
        var (version, theirs) = (answer.Version, answer.Lineage);
        lock (state.Sync)
        {
            if (!takeOver && Metadata.MasterOf(collection) == Self)
            {
                return false;
            }

            if (theirs.Count == 0 && state.Lineage.Length > 0)
            {
                // A copy with no lineage comes from a store that never took over nor synced: it holds nothing
                // authoritative, and loading it would drop data that has a history (a second line of defence).
                logger.LogWarning("{Collection}: ignored a copy without lineage from {Remote} (v{Version})", collection, connection.Remote, version);
                return false;
            }

            if (version > state.Store.Version || !state.Lineage.SequenceEqual(theirs))
            {
                if (!TryChange(state, version, answer.BaseVersion, [.. theirs], () => gathered ?? [], null, load.Commit))
                {
                    return false;
                }

                state.Lineage = [.. theirs];
                logger.LogInformation("{Collection}: loaded v{Version} ({Count} entries) from {Remote}", collection, version, answer.Total, connection.Remote);
            }

            return state.Store.Version >= version;
        }
    }

    private static (long Version, LineageSegment[] Lineage) ReadVersionAndLineage(CollectionState state)
    {
        lock (state.Sync)
        {
            return (state.Store.Version, state.Lineage);
        }
    }

    /// <summary>
    /// A sync answer kept between its pages: what the requester lacked when it first asked, at one version, so every
    /// page comes from the same state whatever changes meanwhile. Its entries are read lazily from the store's copy
    /// (<see cref="CollectionStore.OpenCopy"/>), one page at a time; disposing the session releases the copy.
    /// </summary>
    private sealed class SyncSession(
        NodeAddress requester, string collection, SnapshotKind kind, long version, long baseVersion, LineageSegment[] lineage, CollectionCopy copy) : IDisposable
    {
        public NodeAddress Requester { get; } = requester;

        public string Collection { get; } = collection;

        public SnapshotKind Kind { get; } = kind;

        public long Version { get; } = version;

        public long BaseVersion { get; } = baseVersion;

        public LineageSegment[] Lineage { get; } = lineage;

        public CollectionCopy Copy { get; } = copy;

        /// <summary>Serializes the reads of <see cref="Copy"/> and its disposal.</summary>
        public Lock Gate { get; } = new();

        /// <summary>Entries sent so far (under <see cref="Gate"/>).</summary>
        public int Sent { get; set; }

        /// <summary>The entry read that did not fit in the last page (under <see cref="Gate"/>).</summary>
        public DataEntry? Next { get; set; }

        public bool Disposed { get; private set; }

        /// <summary>When the requester last asked for a page (<see cref="TimeProvider.GetTimestamp"/>).</summary>
        public long LastUsed;

        public void Dispose()
        {
            lock (Gate)
            {
                if (!Disposed)
                {
                    Disposed = true;
                    Copy.Dispose();
                }
            }
        }
    }

    private readonly ConcurrentDictionary<uint, SyncSession> syncSessions = new();
    private int lastSyncSession;

    /// <summary>Paged sync answers kept for their next pages, for tests.</summary>
    internal int SyncSessionCount => syncSessions.Count;

    /// <summary>
    /// Answers a sync request with a page of the changes the requester lacks, or of a full copy. The first request
    /// takes a copy of the store (<see cref="CollectionStore.OpenCopy"/>); when the answer takes more than one page, it
    /// is kept in a session the next requests name, each asking for the entries that follow the last page, until its last
    /// page is sent or it is not used for <see cref="MeshOptions.SyncSessionTimeout"/>.
    /// </summary>
    private void OnDataSyncRequest(PeerConnection connection, ReadOnlySpan<byte> body)
    {
        if (!DataMessages.TryParseSyncRequest(body, out var id, out var collection, out var version, out var lineage, out var sessionId, out var offset))
        {
            return; // The requester times out.
        }

        SyncSession? session;
        if (sessionId == 0)
        {
            if (!stores.TryGetValue(collection, out var state))
            {
                return;
            }

            // A master that has not taken the collection over holds nothing to trust (it may be new and empty): an answer
            // would make its replicas load that, and its take-over would then find nobody ahead (all data lost).
            if (!state.Ready && Metadata.MasterOf(collection) == Self)
            {
                _ = SendQuietlyAsync(connection, MessageKind.DataSnapshot, DataMessages.SerializeSnapshotPage(
                    id, 0, 0, collection, SnapshotKind.NotReady, 0, 0, [], []));
                return;
            }

            lock (state.Sync)
            {
                var current = state.Store.Version;
                // Only the changes when the requester's data is a prefix of ours and not older than our last feed.
                var changes = IsPrefix(lineage, version, state.Lineage, current) && state.Store.HasChangesSince(version);
                session = new SyncSession(
                    connection.Remote, collection, changes ? SnapshotKind.Changes : SnapshotKind.Full, current, state.Store.BaseVersion, state.Lineage,
                    state.Store.OpenCopy(changes ? version : null));
            }
        }
        else if (!syncSessions.TryGetValue(sessionId, out session) || session.Requester != connection.Remote || session.Collection != collection)
        {
            SendExpired(connection, id, collection);
            return;
        }

        var page = NextPage(session, sessionId, offset, out var last);
        if (page is null)
        {
            // A request out of order, or a session expired meanwhile: the requester starts again.
            End(session, sessionId);
            SendExpired(connection, id, collection);
            return;
        }

        if (page.Count == 1 && SnapshotPageSize(session, page) + 1L > options.MaxMessageSize)
        {
            End(session, sessionId);
            _ = SendQuietlyAsync(connection, MessageKind.DataSnapshot, DataMessages.SerializeSnapshotPage(
                id, 0, session.Copy.Count, collection, SnapshotKind.TooLarge, session.Version, session.BaseVersion, session.Lineage, []));
            return;
        }

        if (last)
        {
            End(session, sessionId);
            sessionId = 0;
        }
        else
        {
            while (sessionId == 0)
            {
                // 0 means no session, and after a wrap-around an id may still be taken: skip both.
                var candidate = (uint)Interlocked.Increment(ref lastSyncSession);
                if (candidate != 0 && syncSessions.TryAdd(candidate, session))
                {
                    sessionId = candidate;
                }
            }

            Volatile.Write(ref session.LastUsed, timeProvider.GetTimestamp());
        }

        _ = SendQuietlyAsync(connection, MessageKind.DataSnapshot, DataMessages.SerializeSnapshotPage(
            id, sessionId, session.Copy.Count, collection, session.Kind, session.Version, session.BaseVersion, session.Lineage, page));
    }

    private void SendExpired(PeerConnection connection, uint id, string collection) =>
        _ = SendQuietlyAsync(connection, MessageKind.DataSnapshot, DataMessages.SerializeSnapshotPage(id, 0, 0, collection, SnapshotKind.Expired, 0, 0, [], []));

    private void End(SyncSession session, uint sessionId)
    {
        if (sessionId != 0)
        {
            syncSessions.TryRemove(sessionId, out _);
        }

        session.Dispose();
    }

    /// <summary>
    /// The page of <paramref name="session"/> that starts at entry <paramref name="offset"/>, which must follow the last
    /// page sent: as many entries as fit in <see cref="MeshOptions.SyncPageSize"/>, at least one (unless there are none).
    /// Null if <paramref name="offset"/> is not where the last page ended, or the session was dropped.
    /// </summary>
    private List<DataEntry>? NextPage(SyncSession session, uint sessionId, int offset, out bool last)
    {
        last = false;
        var limit = Math.Min(options.SyncPageSize, options.MaxMessageSize - 1L);
        lock (session.Gate)
        {
            if (session.Disposed || offset != session.Sent || (sessionId != 0 && !syncSessions.ContainsKey(sessionId)))
            {
                return null;
            }

            var total = session.Copy.Count;
            var size = SnapshotPageSize(session, []);
            List<DataEntry> page = [];
            while (session.Sent + page.Count < total)
            {
                DataEntry entry;
                if (session.Next is { } next)
                {
                    entry = next;
                    session.Next = null;
                }
                else if (session.Copy.Entries.MoveNext())
                {
                    entry = session.Copy.Entries.Current;
                }
                else
                {
                    break; // Fewer than counted: the requester sees an incomplete copy and drops it.
                }

                var entrySize = DataMessages.EntrySize(entry);
                if (size + entrySize > limit && page.Count > 0)
                {
                    session.Next = entry;
                    break;
                }

                size += entrySize;
                page.Add(entry);
            }

            session.Sent += page.Count;
            last = session.Sent >= total || page.Count == 0;
            return page;
        }
    }

    private static long SnapshotPageSize(SyncSession session, IReadOnlyList<DataEntry> entries) =>
        DataMessages.SerializeSnapshotPage(0, 0, 0, session.Collection, session.Kind, session.Version, session.BaseVersion, session.Lineage, [])
            .Length + entries.Sum(DataMessages.EntrySize);

    /// <summary>Drops the paged sync answers not used for <see cref="MeshOptions.SyncSessionTimeout"/> (at every heartbeat cycle).</summary>
    private void ExpireSyncSessions()
    {
        foreach (var (id, session) in syncSessions)
        {
            if (timeProvider.GetElapsedTime(Volatile.Read(ref session.LastUsed)) > options.SyncSessionTimeout)
            {
                End(session, id);
            }
        }
    }

    /// <summary>Releases the paged sync answers (when the node stops).</summary>
    private void EndSyncSessions()
    {
        foreach (var (id, session) in syncSessions)
        {
            End(session, id);
        }
    }

    /// <summary>
    /// Drops the delete markers older than <see cref="MeshOptions.MarkerRetention"/> (at every heartbeat cycle). Each
    /// node samples the version of each of its collections about every sixteenth of the retention, and purges its own
    /// markers up to the version it had a retention ago: a node away for less still catches up with the changes, one
    /// away longer gets a full copy. The purge is saved before it is made, like a change, and is not one (no new version).
    /// </summary>
    private void PurgeOldMarkers()
    {
        var retention = options.MarkerRetention;
        if (retention == Timeout.InfiniteTimeSpan || retention < TimeSpan.Zero)
        {
            return;
        }

        var now = timeProvider.GetTimestamp();
        foreach (var state in stores.Values)
        {
            lock (state.Sync)
            {
                var store = state.Store;
                var samples = state.VersionSamples;
                if (state.Removed)
                {
                    continue;
                }

                if (samples.Count > 0 && store.Version < samples.Last().Version)
                {
                    // The content was replaced by an older one (a full copy from a new master): its history starts again.
                    samples.Clear();
                }

                if (samples.Count == 0 || timeProvider.GetElapsedTime(state.LastSample, now) >= retention / 16)
                {
                    samples.Enqueue((now, store.Version));
                    state.LastSample = now;
                }

                var floor = -1L;
                while (samples.Count > 0 && timeProvider.GetElapsedTime(samples.Peek().Timestamp, now) >= retention)
                {
                    floor = samples.Dequeue().Version;
                }

                if (floor <= store.BaseVersion || !store.HasMarkersUpTo(floor))
                {
                    continue;
                }

                var dropped = 0;
                if (TryChange(
                    state,
                    store.Version,
                    floor,
                    state.Lineage,
                    () => [.. store.Entries.Where(e => !e.IsDeleted || e.Version > floor)],
                    [],
                    () => dropped = store.PurgeMarkers(floor)))
                {
                    logger.LogDebug("{Collection}: dropped {Count} delete markers up to v{Floor}", state.Name, dropped, floor);
                }
            }
        }
    }

    /// <summary>
    /// A peer became active in our view. We may have missed its changes, and it may have missed ours (we sent none
    /// while it was disabled here, even if it never saw us disabled): catch up on the collections it is master of, and
    /// tell it our version of the collections we serve as master.
    /// </summary>
    private void OnPeerActivated(PeerConnection connection)
    {
        var current = Metadata;
        foreach (var collection in current.CollectionsOf(connection.Remote))
        {
            if (stores.TryGetValue(collection, out var state))
            {
                _ = SyncAsync(state, collection, connection);
            }
        }

        foreach (var collection in current.CollectionsOf(Self))
        {
            if (stores.TryGetValue(collection, out var state) && state.Ready)
            {
                _ = SendQuietlyAsync(connection, MessageKind.DataVersionNotice, DataMessages.SerializeNotice(collection, Read(state, s => s.Version)));
            }
        }
    }

    /// <summary>Tests only: ignore the changes masters replicate to this node (no ack), as if they were lost.</summary>
    internal bool DropReplicatedChanges { get; set; }

    /// <summary>A master's version and lineage segment of a collection, as its heartbeat gave them.</summary>
    private sealed record SeenMark(NodeAddress Master, long Version, long SegmentStart);

    /// <summary>
    /// The collections this node is master of and Ready for, for its heartbeats (indexes in <paramref name="metadata"/>):
    /// all of them, or a rotating slice of <see cref="HeartbeatMessage.MaxCollections"/> when there are more. Null if none.
    /// </summary>
    private List<CollectionMark>? CollectionMarks(MeshMetadata metadata)
    {
        List<CollectionMark>? marks = null;
        for (var i = 0; i < metadata.Collections.Count; i++)
        {
            var name = metadata.Collections[i];
            if (metadata.MasterOf(name) == Self && stores.TryGetValue(name, out var state) && state.Ready)
            {
                var (version, lineage) = ReadVersionAndLineage(state);
                if (lineage.Length > 0 && lineage[^1].Master == Self)
                {
                    (marks ??= []).Add(new CollectionMark((uint)i, version, lineage[^1].Start));
                }
            }
        }

        if (marks is { Count: > HeartbeatMessage.MaxCollections })
        {
            var start = (int)((uint)Volatile.Read(ref heartbeatRound) * HeartbeatMessage.MaxCollections % (uint)marks.Count);
            marks = [.. marks.Skip(start).Concat(marks).Take(HeartbeatMessage.MaxCollections)];
        }

        return marks;
    }

    /// <summary>
    /// The safety net under change replication and version notices: a replica that is still behind what its master's
    /// previous heartbeat announced (a full interval ago, so not a change in flight), or whose data does not end in that
    /// master's segment, catches up. Marks count only when both nodes have the same metadata version.
    /// </summary>
    private void CheckCollectionMarks(PeerConnection connection, HeartbeatMessage heartbeat)
    {
        var metadata = Metadata;
        if (heartbeat.Collections is not { Count: > 0 } marks || heartbeat.MetadataVersion != metadata.Version)
        {
            return;
        }

        foreach (var mark in marks)
        {
            if (mark.Index >= metadata.Collections.Count)
            {
                continue;
            }

            var collection = metadata.Collections[(int)mark.Index];
            if (metadata.MasterOf(collection) != connection.Remote || !stores.TryGetValue(collection, out var state))
            {
                continue;
            }

            var previous = state.LastMark;
            state.LastMark = new SeenMark(connection.Remote, mark.Version, mark.SegmentStart);
            if (previous is null || previous.Master != connection.Remote || Volatile.Read(ref state.Syncing) == 1)
            {
                continue;
            }

            // Behind the version announced an interval ago, or not on the master's segment while it has not changed
            // since then (a new segment, from a take-over, comes with a notice that may still be in flight).
            var (local, lineage) = ReadVersionAndLineage(state);
            if (local < previous.Version || lineage.Length == 0 || lineage[^1].Master != connection.Remote
                || (lineage[^1].Start != mark.SegmentStart && previous.SegmentStart == mark.SegmentStart))
            {
                logger.LogInformation(
                    "{Collection}: v{Local} behind its master {Master}'s heartbeat (v{Version}, segment from v{Start}); catching up",
                    collection, local, connection.Remote, previous.Version, previous.SegmentStart);
                _ = SyncAsync(state, collection, connection);
            }
        }
    }

    /// <summary>A master tells us its version of a collection: catch up if we are behind it.</summary>
    private void OnDataVersionNotice(PeerConnection connection, ReadOnlySpan<byte> body)
    {
        if (!DataMessages.TryParseNotice(body, out var collection, out var version)
            || Metadata.MasterOf(collection) != connection.Remote
            || !stores.TryGetValue(collection, out var state))
        {
            return;
        }

        var (local, lineage) = ReadVersionAndLineage(state);
        if (version > local || lineage.Length == 0 || lineage[^1].Master != connection.Remote)
        {
            _ = SyncAsync(state, collection, connection);
        }
    }

    // ---- Stores and masters ----

    /// <summary>
    /// Brings the stores in line with the metadata after it changed: creates stores for new collections, moves the
    /// store of a renamed one, drops removed ones; a replica of a collection that changed master catches up from it,
    /// and this node, when it became master, is not Ready until it took over.
    /// </summary>
    private void ReconcileStores()
    {
        List<(string Collection, NodeAddress Master)> toSync = [];
        List<string> toTakeOver = [];
        lock (storesSync)
        {
            var previous = reconciled;
            var current = Metadata;
            if (current.Version <= previous.Version)
            {
                return;
            }

            reconciled = current;
            var oneStep = current.Version == previous.Version + 1;
            var removed = previous.Collections.Where(c => !current.Contains(c)).ToList();
            var added = current.Collections.Where(c => !previous.Contains(c)).ToList();

            // One step from the previous version, one name out and one in at the same position: a rename.
            if (oneStep && removed.Count == 1 && added.Count == 1
                && previous.Collections.ToList().IndexOf(removed[0]) == current.Collections.ToList().IndexOf(added[0])
                && stores.TryRemove(removed[0], out var renamed))
            {
                lock (renamed.Sync)
                {
                    renamed.Name = added[0];
                    renamed.Store.Renamed(added[0]);
                    renamed.SavedLineage = null;
                    renamed.ReservedVersion = -1;
                    if (storage is not null
                        && TrySave(renamed, renamed.Store.Version, renamed.Store.BaseVersion, renamed.Lineage, () => renamed.Store.Entries))
                    {
                        TryDeleteSaved(removed[0]);
                    }
                }

                stores[added[0]] = renamed;
                removed.Clear();
                added.Clear();
            }

            foreach (var name in removed)
            {
                if (stores.TryRemove(name, out var dropped))
                {
                    lock (dropped.Sync)
                    {
                        dropped.Removed = true;
                        TryDeleteSaved(name);
                        RemoveStore(dropped.Store, name);
                    }
                }
            }

            foreach (var name in current.Collections)
            {
                var master = current.MasterOf(name)!;
                if (!stores.TryGetValue(name, out var state))
                {
                    // Added by this very metadata step: the collection is new and empty at version 0 everywhere, so its
                    // master is ready at once. Not for a node that knew no metadata before (a node started without its
                    // files adopts its peers' metadata in one step too, while the collection may hold data). Otherwise it
                    // may already hold data: the master takes it over. A replica always asks its master (the step may
                    // reach it late, after the first changes): nothing to send for a new collection.
                    var isNew = oneStep && previous.Version > 0 && added.Contains(name);
                    state = new CollectionState(name, storeFactory(name, current.SettingsOf(name)), isNew ? [new LineageSegment(master, 1)] : []) { Ready = isNew && master == Self };
                    stores[name] = state;
                    if (master != Self)
                    {
                        toSync.Add((name, master));
                    }
                    else if (!isNew)
                    {
                        toTakeOver.Add(name);
                    }
                }
                else if (master == Self && (previous.MasterOf(name) != Self || !oneStep))
                {
                    // Became master, or may have been master all along with versions skipped (another node may have
                    // been master meanwhile): take over before serving.
                    state.Ready = false;
                    toTakeOver.Add(name);
                }
                else if (master != Self)
                {
                    state.Ready = false;
                    if (previous.MasterOf(name) != master)
                    {
                        toSync.Add((name, master));
                    }
                }
            }
        }

        foreach (var (collection, master) in toSync)
        {
            if (stores.TryGetValue(collection, out var state) && ConnectionTo(master) is { } connection)
            {
                _ = SyncAsync(state, collection, connection);
            }
        }

        foreach (var collection in toTakeOver)
        {
            _ = TakeOverAsync(collection);
        }
    }

    /// <summary>A change or read reached this node as master before it is Ready: take over now rather than at the next cycle.</summary>
    private Task EnsureReadyAsync(CollectionState state, string collection, CancellationToken cancellationToken) =>
        state.Ready || !IsActive || Metadata.MasterOf(collection) != Self
            ? Task.CompletedTask
            : TakeOverAsync(collection, wait: true, cancellationToken);

    /// <summary>Retries the take-over of every collection this node is master of but not Ready for (heartbeat cycle).</summary>
    private void RetryTakeOvers()
    {
        foreach (var collection in Metadata.CollectionsOf(Self))
        {
            if (stores.TryGetValue(collection, out var state) && !state.Ready)
            {
                _ = TakeOverAsync(collection);
            }
        }
    }

    /// <summary>After <see cref="Activate"/>: the data may have changed elsewhere meanwhile, take every collection over again.</summary>
    private void TakeOverAgain()
    {
        foreach (var collection in Metadata.CollectionsOf(Self))
        {
            if (stores.TryGetValue(collection, out var state))
            {
                state.Ready = false;
            }
        }
    }

    /// <summary>
    /// This node is master of the collection but not Ready: ask every active peer for its version, catch up from the
    /// most advanced one, then start a new lineage segment and become Ready. If an active peer does not answer, or the
    /// catch-up fails, it stays not Ready; the next heartbeat cycle retries.
    /// </summary>
    private async Task TakeOverAsync(string collection, bool wait = false, CancellationToken cancellationToken = default)
    {
        // Right after start, peers not heard from yet may hold newer data: wait for them (or the grace to end).
        if (!stores.TryGetValue(collection, out var state) || state.Ready || StartingUp)
        {
            return;
        }

        if (wait)
        {
            await state.Writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (!await state.Writes.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
        {
            return; // A take-over (or a change) is under way.
        }

        try
        {
            if (state.Ready || !IsActive || Metadata.MasterOf(collection) != Self)
            {
                return;
            }

            PeerConnection[] peers;
            lock (sync)
            {
                peers = [.. connections.Values.Where(c => health.IsActive(c.Remote))];
            }

            var answers = await Task.WhenAll(peers.Select(async peer =>
            {
                var answer = await RequestFromPeerAsync(peer, MessageKind.PeerContentRequest, id => WithId(id, []), lifetime.Token).ConfigureAwait(false);
                return (Peer: peer, Content: answer is not null && DataMessages.TryParseContentBody(answer, out var content) ? content : null);
            })).ConfigureAwait(false);

            if (answers.Any(a => a.Content is null))
            {
                logger.LogWarning("{Collection}: not every active peer answered; take-over postponed", collection);
                return;
            }

            var best = answers
                .Select(a => (a.Peer, Version: a.Content!.Data.FirstOrDefault(d => d.Name == collection)?.Version ?? -1))
                .OrderByDescending(a => a.Version)
                .FirstOrDefault();

            var peerFloor = answers.Max(a => a.Content!.Data.FirstOrDefault(d => d.Name == collection)?.VersionFloor ?? 0);
            var local = Read(state, s => s.Version);
            if (best.Peer is not null && best.Version > local
                && !await SyncOnceAsync(state, collection, best.Peer, takeOver: true).ConfigureAwait(false))
            {
                logger.LogWarning("{Collection}: could not catch up from {Peer}; take-over postponed", collection, best.Peer.Remote);
                return;
            }

            long version;
            lock (state.Sync)
            {
                version = state.Store.Version;

                // A transient collection with no copy left anywhere (the mesh restarted): start above every version it
                // may have had, so none is given twice.
                var floor = TransientCollections.IsTransient(state.Name) && state.Lineage.Length == 0 ? Math.Max(state.VersionFloor, peerFloor) : 0;
                var jump = floor > version;
                if (jump)
                {
                    version = floor;
                }

                if (state.Lineage.Length == 0 || state.Lineage[^1].Master != Self)
                {
                    LineageSegment[] lineage = [.. state.Lineage, new LineageSegment(Self, version + 1)];
                    if (!TrySave(state, version, jump ? version : state.Store.BaseVersion, lineage, () => state.Store.Entries, []))
                    {
                        return;
                    }

                    if (jump)
                    {
                        state.Store.Load([], version, version);
                    }

                    state.Lineage = lineage;
                }
            }

            state.Ready = true;
            logger.LogInformation("Now master of {Collection} at v{Version}", collection, version);

            // Replicas that are behind, or whose data came from another master, catch up now rather than at the next change.
            // To the peers active now, not those asked above: a peer that became active meanwhile found this node not
            // Ready (OnPeerActivated sent it no notice) and may have been answered NotReady; it waits for this notice.
            // Ready is set before this read and a peer is active before OnPeerActivated reads Ready, so every peer gets
            // one of the two notices.
            lock (sync)
            {
                peers = [.. connections.Values.Where(c => health.IsActive(c.Remote))];
            }

            var notice = DataMessages.SerializeNotice(collection, version);
            await Task.WhenAll(peers.Select(peer => SendQuietlyAsync(peer, MessageKind.DataVersionNotice, notice))).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            state.Writes.Release();
        }
    }

    private PeerConnection? ConnectionTo(NodeAddress node)
    {
        lock (sync)
        {
            return connections.GetValueOrDefault(node);
        }
    }

    /// <summary>Entries this node received in sync answers since it started.</summary>
    internal long EntriesSynced => Interlocked.Read(ref entriesSynced);

    /// <summary>Frames of <paramref name="kind"/> this node sent to its peers since it started.</summary>
    internal long FramesSent(MessageKind kind) => counters.Values.Sum(c => c.FramesSent(kind));

    private static uint ReadId(ReadOnlySpan<byte> body) => BinaryPrimitives.ReadUInt32LittleEndian(body);

    /// <summary>
    /// Reads the content of every node: this node's from memory, each peer's over its connection (disabled and
    /// inactive peers answer too). A peer that is not connected, or does not answer within <paramref name="timeout"/>,
    /// maps to null.
    /// </summary>
    public async Task<IReadOnlyDictionary<NodeAddress, NodeContent?>> ReadAllContentAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var reads = Topology.Peers.Select(async peer =>
        {
            var connection = ConnectionTo(peer);
            var answer = connection is null
                ? null
                : await RequestFromPeerAsync(connection, MessageKind.PeerContentRequest, id => WithId(id, []), cancellationToken, timeout)
                    .ConfigureAwait(false);
            return (Peer: peer, Content: answer is not null && DataMessages.TryParseContentBody(answer, out var read) ? read : null);
        });

        var results = await Task.WhenAll(reads).ConfigureAwait(false);
        var all = results.ToDictionary(r => r.Peer, r => r.Content);
        all[Self] = new NodeContent(Metadata, DataStatus);
        return all;
    }
}
