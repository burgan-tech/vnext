using BBT.Workflow.BackgroundJobs;
using BBT.Workflow.Definitions;
using BBT.Workflow.Logging;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Instances;

/// <summary>
/// Default <see cref="ITerminalCleanupDecider"/>. Scoped: it reads through the request's job repository,
/// so its probe runs on the same unit of work — and sees the same uncommitted rows — as the hop.
/// </summary>
/// <remarks>
/// Checks run cheapest first, and only the last one touches the database:
/// <list type="number">
/// <item>Tracked resource locks (instance metadata) — the cleanup is their release backstop. On a
/// completion they were already released in-request, best-effort; the event is the retry.</item>
/// <item>A flow timeout in force (definition or parent override) — the start request arms its job only
/// AFTER the start transition ran, so a start that runs straight to Finish (or faults) has no row yet.</item>
/// <item>State notifications on the terminal state — the settlement arms them after this decision.</item>
/// <item>One <c>EXISTS</c> on the active-job index, ignoring the job executing now
/// (<see cref="RunningJobScope"/>), which its own handler closes.</item>
/// </list>
/// A probe failure answers <see cref="TerminalCleanupReason.ProbeFailed"/>: the event is raised as before.
/// </remarks>
public sealed class TerminalCleanupDecider(
    IInstanceJobRepository instanceJobRepository,
    ILogger<TerminalCleanupDecider> logger) : ITerminalCleanupDecider
{
    /// <inheritdoc />
    public async Task<TerminalCleanupReason> DecideAsync(
        Instance instance,
        Definitions.Workflow workflow,
        State? terminalState,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(workflow);

        if (instance.GetTrackedResourceLocks().Count > 0)
            return TerminalCleanupReason.ResourceLocks;

        // A malformed override arms nothing (the arm resolves through the same resolver), but it is not
        // worth proving: keep the event.
        if (instance.ResolveEffectiveTimeout(workflow, out var overrideMalformed) is not null || overrideMalformed)
            return TerminalCleanupReason.FlowTimeout;

        if (terminalState?.HasStateNotifications == true)
            return TerminalCleanupReason.StateNotification;

        bool anyOtherActiveJob;
        try
        {
            anyOtherActiveJob = await instanceJobRepository.AnyActiveExceptAsync(
                instance.Id, RunningJobScope.Current, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.TerminalCleanupProbeFailed(ex, instance.Id);
            return TerminalCleanupReason.ProbeFailed;
        }

        if (anyOtherActiveJob)
            return TerminalCleanupReason.ActiveJobs;

        logger.TerminalCleanupEventNotNeeded(instance.Id, terminalState is null ? "faulted" : "completed");
        return TerminalCleanupReason.NotNeeded;
    }
}
