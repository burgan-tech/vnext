using BBT.Workflow.Definitions;

namespace BBT.Workflow.Instances;

/// <summary>
/// In-memory data line of a transition hop. Appends — the hop's request body, every task output, the agent's
/// summary — merge into a pending, not yet persisted row instead of being written; the hop's flush
/// (<c>IHopCommitter</c>) writes the accumulated delta as ONE <see cref="InstanceData"/> version, merged under the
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
    /// The version the flushed row carries, folded from the persisted head with every accepted
    /// strategy. A missing head starts at <see cref="WorkflowConstants.DefaultVersion"/> and skips the
    /// first strategy — the same rule as a direct append onto an empty data line.
    /// </summary>
    public string ResolveVersion(string? persistedHeadVersion)
    {
        lock (_lock)
        {
            IEnumerable<VersionStrategy> strategies = _strategies;
            string version;
            if (persistedHeadVersion is null)
            {
                version = WorkflowConstants.DefaultVersion;
                strategies = strategies.Skip(1);
            }
            else
            {
                version = persistedHeadVersion;
            }

            foreach (var strategy in strategies)
                version = InstanceData.IncrementVersion(version, strategy);

            return version;
        }
    }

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
        }
    }
}
