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
/// in-hop retry of a task) replaces the first, and keeps the first one's <see cref="StagedTask.ExistsInDatabase"/> —
/// a row a retried hop reused stays an UPDATE, whichever attempt completes it.
/// </para>
/// </remarks>
public sealed class InstanceTaskJournal
{
    private readonly Lock _lock = new();
    private readonly List<StagedTask> _staged = [];

    /// <summary>True when a row is staged and not written yet.</summary>
    public bool HasPending
    {
        get { lock (_lock) return _staged.Count > 0; }
    }

    /// <summary>The staged rows, in staging order (a copy).</summary>
    public IReadOnlyList<StagedTask> Pending
    {
        get { lock (_lock) return [.. _staged]; }
    }

    /// <summary>
    /// Stages <paramref name="task"/>'s final row. <paramref name="existsInDatabase"/> is true for a row an earlier
    /// attempt of the hop wrote and a retry reused: the flush updates it instead of inserting it.
    /// </summary>
    public void Stage(InstanceTask task, bool existsInDatabase)
    {
        ArgumentNullException.ThrowIfNull(task);

        lock (_lock)
        {
            var index = _staged.FindIndex(staged => IsSameOccurrence(staged.Task, task));
            if (index < 0)
            {
                _staged.Add(new StagedTask(task, existsInDatabase));
                return;
            }

            var previous = _staged[index];
            _staged[index] = new StagedTask(task, previous.ExistsInDatabase || existsInDatabase);
        }
    }

    /// <summary>
    /// Removes the rows a flush has committed. A row staged again after the flush read the journal (a newer object for
    /// the same occurrence) stays pending.
    /// </summary>
    public void MarkWritten(IReadOnlyCollection<StagedTask> written)
    {
        ArgumentNullException.ThrowIfNull(written);
        if (written.Count == 0)
            return;

        lock (_lock)
        {
            _staged.RemoveAll(staged => written.Any(w => ReferenceEquals(w.Task, staged.Task)));
        }
    }

    private static bool IsSameOccurrence(InstanceTask left, InstanceTask right)
        => left.ExecutionKey is not null
            ? string.Equals(left.ExecutionKey, right.ExecutionKey, StringComparison.Ordinal)
            : left.Id == right.Id;
}

/// <summary>A task journal row staged by a hop.</summary>
/// <param name="Task">The row, with its final status, payloads and timings.</param>
/// <param name="ExistsInDatabase">True when the row is already in the database (reused by a retried hop).</param>
public readonly record struct StagedTask(InstanceTask Task, bool ExistsInDatabase);
