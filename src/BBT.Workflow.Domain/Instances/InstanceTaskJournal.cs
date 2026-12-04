namespace BBT.Workflow.Instances;

/// <summary>
/// The task journal rows (<c>InstanceTasks</c>) a transition hop has produced but not written yet. A completed or
/// faulted task stages its row here instead of writing it; the hop's flush (<c>IHopCommitter</c>) writes every staged
/// row in the same transaction as the instance, the transition record and the hop's data
/// (docs/architecture/workflow-execution-pipeline.md § Hop flush).
/// </summary>
/// <remarks>
/// <para>
/// Lives on the aggregate outside the EF model and is shared BY REFERENCE with every snapshot of it (the script
/// context, parallel task branches, FanOut items), so a branch stages its row without touching the DbContext. Staging is
/// thread-safe.
/// </para>
/// <para>
/// One row per task occurrence: a second staging under the same <see cref="InstanceTask.ExecutionKey"/> (the engine's
/// in-hop retry of a task) replaces the first.
/// </para>
/// <para>
/// A transition record's journal is the rows of its LATEST attempt. A retry re-runs every task of the faulted hop on the
/// record that hop left (<see cref="ReplaceRowsOf"/>): the write of the retry — its flush, or its own fault — deletes the
/// rows the earlier attempt left before it inserts its own. Nothing is skipped and nothing is looked up per task.
/// </para>
/// </remarks>
public sealed class InstanceTaskJournal
{
    private readonly Lock _lock = new();
    private readonly List<InstanceTask> _staged = [];
    private Guid? _replacesRowsOf;

    /// <summary>True when a row is staged, or earlier rows are to be replaced, and not written yet.</summary>
    public bool HasPending
    {
        get { lock (_lock) return _staged.Count > 0 || _replacesRowsOf is not null; }
    }

    /// <summary>The staged rows, in staging order (a copy).</summary>
    public IReadOnlyList<InstanceTask> Pending
    {
        get { lock (_lock) return [.. _staged]; }
    }

    /// <summary>
    /// The transition record whose rows from an earlier attempt the next write deletes before inserting
    /// <see cref="Pending"/>; null when the running hop's record is new.
    /// </summary>
    public Guid? ReplacesRowsOf
    {
        get { lock (_lock) return _replacesRowsOf; }
    }

    /// <summary>Stages <paramref name="task"/>'s final row.</summary>
    public void Stage(InstanceTask task)
    {
        ArgumentNullException.ThrowIfNull(task);

        lock (_lock)
        {
            var index = _staged.FindIndex(staged => IsSameOccurrence(staged, task));
            if (index < 0)
                _staged.Add(task);
            else
                _staged[index] = task;
        }
    }

    /// <summary>
    /// Marks the running hop as a new attempt on <paramref name="transitionId"/>, a record an earlier attempt already
    /// wrote rows for (a retry of the faulted hop): the next write replaces those rows.
    /// </summary>
    public void ReplaceRowsOf(Guid transitionId)
    {
        lock (_lock)
        {
            _replacesRowsOf = transitionId;
        }
    }

    /// <summary>
    /// Removes what a write has committed: the rows it inserted and the replacement it carried. A row staged again after
    /// the write read the journal (a newer object for the same occurrence) stays pending.
    /// </summary>
    public void MarkWritten(IReadOnlyCollection<InstanceTask> written, Guid? replacedRowsOf)
    {
        ArgumentNullException.ThrowIfNull(written);

        lock (_lock)
        {
            if (replacedRowsOf is not null && _replacesRowsOf == replacedRowsOf)
                _replacesRowsOf = null;

            if (written.Count > 0)
                _staged.RemoveAll(staged => written.Any(w => ReferenceEquals(w, staged)));
        }
    }

    /// <summary>
    /// Empties the journal: the hop failed and is discarded. The caller takes <see cref="Pending"/> and
    /// <see cref="ReplacesRowsOf"/> first when the fault writes them.
    /// </summary>
    public void Discard()
    {
        lock (_lock)
        {
            _staged.Clear();
            _replacesRowsOf = null;
        }
    }

    private static bool IsSameOccurrence(InstanceTask left, InstanceTask right)
        => left.ExecutionKey is not null
            ? string.Equals(left.ExecutionKey, right.ExecutionKey, StringComparison.Ordinal)
            : left.Id == right.Id;
}
