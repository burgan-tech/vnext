using BBT.Aether.Results;
using BBT.Workflow.Instances;

namespace BBT.Workflow.SubFlow;

/// <summary>
/// The parent's record of a SubProcess (<c>P</c>) child — its <see cref="InstanceCorrelation"/> — kept in step with the
/// child's start by the SubProcess task (vnext#1259), the way the SubFlow step keeps an <c>S</c> child's:
/// <list type="number">
///   <item><b>Recorded before the start.</b> A child can end inside its own start (a sync start that runs straight to a
///   final state) or before the start call answers (an async one). Its end must find the record on its first delivery:
///   across domains the relay is the only one (the child domain's Inbox drops an end whose parent is elsewhere).</item>
///   <item><b>Pinned after a start that succeeded</b> to the version the child resolved, in one column, so an end that
///   already closed the record is never overwritten.</item>
///   <item><b>Withdrawn after a start that failed</b>, while it is still open: a failed start leaves no record, as
///   before. An end that already closed it (a start whose answer was lost although the child ran) keeps it.</item>
/// </list>
/// Every write takes the parent's <see cref="InstanceWriteGate"/>: fan-out items launching children off the same parent
/// share one database context.
/// </summary>
public interface ISubProcessCorrelationRecorder
{
    /// <summary>
    /// Records <paramref name="correlation"/> on its parent and saves it at once (a hop's writes are not transactional,
    /// so the row is visible to the child's end before the child is started).
    /// </summary>
    /// <returns>The record (the tracked parent and the correlation), or the failure; no child may be started then.</returns>
    Task<Result<SubProcessCorrelationRecord>> RecordAsync(
        InstanceCorrelation correlation,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Pins the record to the child's resolved version, after a start that succeeded. Best-effort: a failed pin is logged
    /// and the authored reference stays (the child is started either way). A blank version (an older remote runtime) or
    /// the authored one already writes nothing.
    /// </summary>
    Task PinVersionAsync(
        SubProcessCorrelationRecord record,
        string? resolvedVersion,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Withdraws the record after a start that failed. Never throws: the task's own failure is what the caller reports.
    /// Runs to the end whatever the caller's token says — a start that was cancelled or timed out is exactly the case.
    /// </summary>
    Task<SubProcessCorrelationWithdrawal> WithdrawAsync(SubProcessCorrelationRecord record);
}

/// <summary>The parent's record of a SubProcess child, as <see cref="ISubProcessCorrelationRecorder.RecordAsync"/> wrote it.</summary>
/// <param name="Parent">The parent aggregate, tracked by the hop's database context.</param>
/// <param name="Correlation">The correlation the parent holds for the child.</param>
public sealed record SubProcessCorrelationRecord(Instance Parent, InstanceCorrelation Correlation);

/// <summary>What <see cref="ISubProcessCorrelationRecorder.WithdrawAsync"/> did.</summary>
public enum SubProcessCorrelationWithdrawal
{
    /// <summary>The open record was deleted and dropped from the parent.</summary>
    Withdrawn,

    /// <summary>An end had already closed the record (the child ran although its start reported a failure): kept.</summary>
    KeptClosed,

    /// <summary>The delete failed; the parent keeps an open record of a child that may not exist.</summary>
    Failed
}
