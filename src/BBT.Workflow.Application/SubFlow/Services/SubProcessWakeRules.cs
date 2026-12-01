using System.Diagnostics;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Instances;

namespace BBT.Workflow.SubFlow;

/// <summary>Shared rules of the SubProcess wake (vnext#1259) for the terminal services.</summary>
public static class SubProcessWakeRules
{
    /// <summary>
    /// True for a SubProcess end whose wake is still owed: the correlation is closed with <paramref name="outcome"/> but
    /// not settled. A redelivery of such an end runs the wake again instead of acknowledging it.
    /// </summary>
    public static bool IsOwedEnd(InstanceCorrelation correlation, SubItemTerminalOutcome outcome) =>
        correlation.SubFlowType.Equals(SubFlowType.SubProcess) &&
        correlation.IsCompleted &&
        correlation.SettledAt is null &&
        correlation.TerminalOutcome == outcome;

    /// <summary>
    /// Whether closing a SubProcess end of <paramref name="subFlowKey"/> owes <paramref name="parent"/> a wake: the parent
    /// is live and a state of its flow waits on such children. When the definition cannot be read the wake is owed anyway
    /// — the wake decides once it can read it, and settles an end no state waits on.
    /// </summary>
    public static async Task<bool> OwesWakeAsync(
        IComponentCacheStore componentCacheStore,
        Instance parent,
        string subFlowKey,
        string domain,
        string flow,
        string? version,
        CancellationToken cancellationToken)
    {
        if (parent.IsCompleted)
            return false;

        var definition = await componentCacheStore.GetFlowAsync(domain, flow, version, cancellationToken);
        return !definition.IsSuccess || definition.Value!.WakesOnSubProcessEnd(subFlowKey);
    }

    /// <summary>
    /// Whether an end that found no correlation on <paramref name="parent"/> is retried instead of acknowledged: the parent
    /// is live and its flow declares <c>wakeOnSubProcessEnd</c> on some state. The SubProcess task records the child
    /// before it starts it, so this is an end of a child started by a pod of an older release (which writes the correlation
    /// after the start) or of one whose start answer was lost and whose record was withdrawn — acknowledging it would leave
    /// a late correlation open and the gate shut. Every other flow acknowledges it, as before. When the
    /// definition cannot be read the end is retried; the Inbox retry budget bounds the retries in every case.
    /// </summary>
    public static async Task<bool> AwaitsCorrelationAsync(
        IComponentCacheStore componentCacheStore,
        Instance parent,
        string domain,
        string flow,
        string? version,
        CancellationToken cancellationToken)
    {
        if (parent.IsCompleted)
            return false;

        var definition = await componentCacheStore.GetFlowAsync(domain, flow, version, cancellationToken);
        return !definition.IsSuccess || definition.Value!.HasSubProcessWakeStates;
    }

    /// <summary>
    /// Answers a terminal probe that leaves nothing to close — before the terminal lock, or after a lock wait the holder
    /// ended: an owed wake runs the wake (<paramref name="wakeParent"/>), an already-settled or conflicting end is
    /// acknowledged. Returns false for
    /// <see cref="SubItemTerminalProbe.Proceed"/>: the caller closes the end.
    /// </summary>
    /// <param name="probe">The probe's answer.</param>
    /// <param name="phase">Suffix of the <c>vnext.subflow.result</c> tag: <c>prelock</c> or <c>during_wait</c>.</param>
    /// <param name="activity">The delivery's activity.</param>
    /// <param name="wakeParent">Runs the parent's wake for this end.</param>
    public static async Task<bool> AnsweredWithoutClosingAsync(
        SubItemTerminalProbe probe,
        string phase,
        Activity? activity,
        Func<Task> wakeParent)
    {
        switch (probe)
        {
            case SubItemTerminalProbe.Proceed:
                return false;

            case SubItemTerminalProbe.WakeOwed:
                // The end is closed and its parent's wake still owed (vnext#1259): nothing to close, only the wake runs.
                // After a lock wait this is the other delivery of the same end (relay or Inbox backup) that closed it,
                // or a redelivery after a wake that failed.
                activity?.SetTag("vnext.subflow.result", $"subprocess_wake_owed_{phase}");
                await wakeParent();
                break;

            case SubItemTerminalProbe.AlreadySettled:
                activity?.SetTag("vnext.subflow.result", $"correlation_already_settled_{phase}");
                break;

            default:
                activity?.SetTag("vnext.subflow.result", $"terminal_outcome_conflict_{phase}");
                break;
        }

        SubFlowActivityHelper.SetSuccess(activity);
        return true;
    }

    /// <summary>
    /// The cheap, in-memory half of the owner's rest re-check: the chain owned the parent and its flow declares
    /// <c>wakeOnSubProcessEnd</c>. Wherever the parent came to rest — a waiting state, another state, or ended — an end a
    /// wake deferred while this chain owned it is still unsettled, and only the wake covers it (evaluates, or settles an
    /// end the rest state does not wait on, or every end of an ended parent).
    /// </summary>
    public static bool NeedsRestRecheck(TransitionExecutionContext rested) =>
        rested.OwnsStatus && rested.Workflow.HasSubProcessWakeStates;
}

/// <summary>
/// A SubProcess end found no correlation on a live parent that waits on such ends — a child started by a pod of an older
/// release, which writes the correlation after the start, or one whose start answer was lost and whose record was
/// withdrawn. Thrown so the delivery is retried, instead of acknowledging an end that would leave a late correlation open
/// forever (vnext#1259).
/// </summary>
public sealed class SubProcessEndNotYetCorrelatedException(Guid parentInstanceId, Guid subInstanceId)
    : Exception($"SubProcess end for child {subInstanceId} arrived before its correlation on parent {parentInstanceId}; retry.")
{
    /// <summary>The parent instance.</summary>
    public Guid ParentInstanceId { get; } = parentInstanceId;

    /// <summary>The child instance.</summary>
    public Guid SubInstanceId { get; } = subInstanceId;
}
