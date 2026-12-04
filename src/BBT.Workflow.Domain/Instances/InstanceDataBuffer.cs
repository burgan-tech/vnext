using BBT.Workflow.Definitions;

namespace BBT.Workflow.Instances;

/// <summary>
/// In-memory data line of a transition hop. Appends — the hop's request body, every task output, the agent's
/// summary — merge into a pending, not yet persisted row instead of being written; the hop's flush
/// (<c>IHopCommitter</c>) writes the accumulated delta as ONE <see cref="InstanceData"/> version (one version bump), merged under the
/// instance row lock onto the head it reads inside the flush transaction. A <c>history: none</c> stage (vnext#1006)
/// keeps the buffer across its inline hops and writes once, at Finish, SubFlow handoff, rest or fault.
/// </summary>
/// <remarks>
/// <para>
/// Lives on the aggregate outside the EF <c>DataList</c> navigation, so neither a tracked
/// <c>UpdateAsync</c> nor a detached <c>Attach</c> ever sees the pending row. Snapshots of the
/// aggregate (script context, parallel branches, refreshes) share the SAME buffer, so every branch
/// appends against one in-memory head and never touches the DbContext; <see cref="EnterAsync"/> serializes
/// those read-merge-validate-accept appends.
/// </para>
/// <para>
/// A reloaded aggregate has no buffer: the short funnel (<c>updateData</c>, SubFlow output mapping, publish,
/// instance creation) appends to the database directly.
/// </para>
/// </remarks>
public sealed class InstanceDataBuffer
{
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _appendGate = new(1, 1);
    private readonly List<VersionStrategy> _strategies = [];
    private InstanceData? _baseRow;
    private InstanceData? _pendingRow;
    private JsonData? _accumulatedDelta;

    // The pending state as the last COMPLETED hop left it: what a failed hop rolls back to. Clean after every flush; a
    // history: none stage, which keeps its buffer across its inline hops, checkpoints at the end of each of them.
    private InstanceData? _checkpointRow;
    private JsonData? _checkpointDelta;
    private VersionStrategy[] _checkpointStrategies = [];

    internal InstanceDataBuffer(InstanceData? baseRow)
    {
        _baseRow = baseRow;
    }

    /// <summary>
    /// Serializes one append's read-merge-validate-accept against the other branches of the hop. Hold it only
    /// around that append — never across a task call. Dispose the returned handle to release it.
    /// </summary>
    public async Task<IDisposable> EnterAsync(CancellationToken cancellationToken = default)
    {
        await _appendGate.WaitAsync(cancellationToken);
        return new Releaser(_appendGate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                gate.Release();
        }
    }

    /// <summary>The persisted latest row the buffer started from (null for a new instance).</summary>
    public InstanceData? BaseRow
    {
        get { lock (_lock) return _baseRow; }
    }

    /// <summary>The merged, not yet persisted latest row; null until the first effective append.</summary>
    public InstanceData? PendingRow
    {
        get { lock (_lock) return _pendingRow; }
    }

    /// <summary>The current in-memory head: the pending row, else the base row.</summary>
    public InstanceData? Head
    {
        get { lock (_lock) return _pendingRow ?? _baseRow; }
    }

    /// <summary>Every delta accepted since the last flush, merged in order.</summary>
    public JsonData? AccumulatedDelta
    {
        get { lock (_lock) return _accumulatedDelta; }
    }

    /// <summary>True when an append changed the data since the last flush.</summary>
    public bool HasPendingChanges
    {
        get { lock (_lock) return _accumulatedDelta is not null; }
    }

    /// <summary>True when <paramref name="id"/> is the pending row's id.</summary>
    public bool IsPendingRow(Guid id)
    {
        lock (_lock) return _pendingRow?.Id == id;
    }

    /// <summary>
    /// Accepts an effective (non-duplicate) append: <paramref name="content"/> becomes the pending
    /// row and <paramref name="accumulatedDelta"/> replaces the accumulated delta.
    /// </summary>
    public InstanceData Accept(
        Guid instanceId,
        JsonData content,
        string dataHash,
        string version,
        JsonData accumulatedDelta,
        VersionStrategy? strategy)
    {
        lock (_lock)
        {
            var row = new InstanceData(Guid.NewGuid(), instanceId, version, content, dataHash, isLatest: true)
            {
                // Informational only: the persisted row's ordinal is assigned at flush.
                VersionNo = (_pendingRow ?? _baseRow)?.VersionNo + 1 ?? 1
            };
            _pendingRow = row;
            _accumulatedDelta = accumulatedDelta;
            _strategies.Add(strategy ?? VersionStrategy.None);
            return row;
        }
    }

    /// <summary>
    /// The version the written row carries: ONE bump per write (decision D2 of the single-commit hop, no version
    /// gaps), by the strongest strategy any accepted append carried (Major over Minor over Patch over None),
    /// applied to <paramref name="persistedHeadVersion"/>. A missing head starts at
    /// <see cref="WorkflowConstants.DefaultVersion"/> without a bump — the same rule as a direct append onto an
    /// empty data line.
    /// </summary>
    public string ResolveVersion(string? persistedHeadVersion)
    {
        lock (_lock)
        {
            return Resolve(persistedHeadVersion, _strategies);
        }
    }

    /// <summary>
    /// The version the pending row shows while the hop runs: <see cref="ResolveVersion"/> on the base row, counting
    /// <paramref name="next"/> as accepted. Scripts of the hop see the version the flush will write.
    /// </summary>
    public string PreviewVersion(VersionStrategy? next)
    {
        lock (_lock)
        {
            return Resolve(_baseRow?.Version, [.. _strategies, next ?? VersionStrategy.None]);
        }
    }

    private static string Resolve(string? headVersion, IReadOnlyCollection<VersionStrategy> strategies)
    {
        if (headVersion is null)
            return WorkflowConstants.DefaultVersion;

        var strongest = strategies.MaxBy(Rank) ?? VersionStrategy.None;
        return InstanceData.IncrementVersion(headVersion, strongest);
    }

    private static int Rank(VersionStrategy strategy) => strategy.Code switch
    {
        "Major" => 3,
        "Minor" => 2,
        "Patch" => 1,
        _ => 0
    };

    /// <summary>
    /// True once a flush found the persisted head moved since the hop loaded its base (a concurrent
    /// <c>updateData</c> or sub-item write) and merged the hop's delta on top of it: the content the hop's rules were
    /// evaluated on is then older than what was written. Read at a parking rest to recheck the gate.
    /// </summary>
    public bool FlushedOntoMovedHead { get; private set; }

    /// <summary>
    /// Records whether this flush merged onto a head that moved during the hop (see <see cref="FlushedOntoMovedHead"/>).
    /// Every hop flush sets it, so it always describes the latest flush, never an earlier hop of the chain.
    /// </summary>
    public void RecordFlushHead(bool moved) => FlushedOntoMovedHead = moved;

    /// <summary>
    /// Rebases the buffer after a flush: <paramref name="persisted"/> (null when the flush wrote no row
    /// because nothing changed) becomes the base, and the pending state is cleared.
    /// </summary>
    public void MarkFlushed(InstanceData? persisted)
    {
        lock (_lock)
        {
            if (persisted is not null)
                _baseRow = persisted;
            _pendingRow = null;
            _accumulatedDelta = null;
            _strategies.Clear();
            _checkpointRow = null;
            _checkpointDelta = null;
            _checkpointStrategies = [];
        }
    }

    /// <summary>
    /// Records the pending state as the end of a completed hop that is not written yet (an inline hop of a
    /// <c>history: none</c> stage): a later hop that fails rolls back to here, not past it.
    /// </summary>
    public void Checkpoint()
    {
        lock (_lock)
        {
            _checkpointRow = _pendingRow;
            _checkpointDelta = _accumulatedDelta;
            _checkpointStrategies = [.. _strategies];
        }
    }

    /// <summary>
    /// Throws away what the running hop appended: the buffer returns to the last <see cref="Checkpoint"/>, or to its
    /// base when the stage has none (the hop failed and is discarded).
    /// </summary>
    public void Rollback()
    {
        lock (_lock)
        {
            _pendingRow = _checkpointRow;
            _accumulatedDelta = _checkpointDelta;
            _strategies.Clear();
            _strategies.AddRange(_checkpointStrategies);
        }

        // The discarded hop wrote nothing, so no flush merged onto a moved head for it: a verdict left by an earlier
        // hop must not reach a gate recheck (as every flush resets it, so does a discard).
        FlushedOntoMovedHead = false;
    }
}
