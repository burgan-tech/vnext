using BBT.Workflow.Definitions;

namespace BBT.Workflow.Instances;

/// <summary>
/// Decides whether a terminal instance must raise its cleanup event
/// (<c>InstanceCompletedCleanupEvent</c> / <c>InstanceFaultedCleanupEvent</c>).
/// </summary>
/// <remarks>
/// The cleanup (<c>cancel-cleanup</c> → <see cref="IInstanceCancellationService"/>) releases tracked
/// resource locks and cancels active jobs. When neither can exist, the outbox → broker → Inbox →
/// <c>cancel-cleanup</c> chain does nothing, so the event is not raised. Conservative by contract: every
/// answer that cannot be proven is <see cref="TerminalCleanupReason.ProbeFailed"/> or another "needed"
/// reason. See <c>docs/runtime/event-publish-modes.md#terminal-cleanup-events-are-conditional</c>.
/// </remarks>
public interface ITerminalCleanupDecider
{
    /// <summary>
    /// Decides for an instance about to be completed or faulted. Call it in the unit of work that ran the
    /// hop, BEFORE <c>Instance.Complete</c> / <c>Instance.Fault</c>, so rows that hop inserted are visible.
    /// </summary>
    /// <param name="instance">The instance reaching the terminal status.</param>
    /// <param name="workflow">The definition the hop ran with.</param>
    /// <param name="terminalState">
    /// The state the instance completes in, whose state notifications the settlement arms after this
    /// decision; <c>null</c> on a fault (a fault arms no notification).
    /// </param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    Task<TerminalCleanupReason> DecideAsync(
        Instance instance,
        Definitions.Workflow workflow,
        State? terminalState,
        CancellationToken cancellationToken);
}

/// <summary>Why a terminal cleanup event is (or is not) raised.</summary>
public enum TerminalCleanupReason
{
    /// <summary>Proven: no other active job, no tracked resource lock, no job armed after the hop.</summary>
    NotNeeded = 0,

    /// <summary>The instance tracks resource locks; the cleanup is their release backstop.</summary>
    ResourceLocks = 1,

    /// <summary>A flow timeout is in force; the start request may arm its job after this hop.</summary>
    FlowTimeout = 2,

    /// <summary>The terminal state has state notifications; the settlement arms them after this hop.</summary>
    StateNotification = 3,

    /// <summary>An active job other than the one executing now exists.</summary>
    ActiveJobs = 4,

    /// <summary>The active-job probe failed; raise the event as before.</summary>
    ProbeFailed = 5
}

/// <summary>Helpers for <see cref="TerminalCleanupReason"/>.</summary>
public static class TerminalCleanupReasonExtensions
{
    /// <summary>True for every reason except <see cref="TerminalCleanupReason.NotNeeded"/>.</summary>
    public static bool RequiresCleanup(this TerminalCleanupReason reason) => reason != TerminalCleanupReason.NotNeeded;
}

/// <summary>Helpers for the fault call sites of <see cref="ITerminalCleanupDecider"/>.</summary>
public static class TerminalCleanupDeciderExtensions
{
    /// <summary>
    /// Whether a fault about to be written must raise <c>InstanceFaultedCleanupEvent</c>. Fail-safe: no
    /// decider (a caller built without one) answers <c>true</c>, the event as before.
    /// </summary>
    /// <param name="decider">The decider, or <c>null</c> when the caller has none.</param>
    /// <param name="instance">The instance about to be faulted, loaded in the unit of work that writes the fault.</param>
    /// <param name="workflow">The instance's definition.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    public static async Task<bool> IsFaultCleanupNeededAsync(
        this ITerminalCleanupDecider? decider,
        Instance instance,
        Definitions.Workflow workflow,
        CancellationToken cancellationToken)
    {
        if (decider is null)
            return true;

        var reason = await decider.DecideAsync(instance, workflow, terminalState: null, cancellationToken);
        return reason.RequiresCleanup();
    }
}
