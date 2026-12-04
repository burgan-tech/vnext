using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.SubFlow;

/// <summary>
/// The in-hop branch of the SubProcess terminal receivers (completed / faulted / canceled). A child the parent's
/// running hop is starting in this process can finish inside its own start; its terminal then reaches the receiver
/// before the hop has created the correlation. The terminal is stored on the hop's record of the child
/// (<see cref="HopDataView.TryRecordChildTerminal"/>) and the hop creates the correlation closed.
/// </summary>
/// <remarks>
/// Only a child the running hop itself is starting has a record. A correlation that exists in the database — a child
/// started by an earlier hop, even while the parent runs another hop that loaded it — is not answered here and always
/// takes the receiver's durable database path. So does every delivery from outside the hop (the Inbox backup).
/// </remarks>
internal static class RunningHopChildTerminal
{
    /// <summary>
    /// Stores the terminal on the running hop when it is starting <paramref name="subInstanceId"/>; true when the
    /// delivery is handled (stored, or a duplicate / conflicting one of a stored terminal), false to take the
    /// database path.
    /// </summary>
    public static async Task<bool> TryStoreAsync(
        ILogger logger,
        Guid parentInstanceId,
        Guid subInstanceId,
        HopChildTerminal terminal,
        CancellationToken cancellationToken)
    {
        // Not inside the parent's running hop: nothing to ask, and no gate taken on the database path.
        if (HopDataView.RunningHopOf(parentInstanceId) is null)
        {
            return false;
        }

        using var gate = await InstanceWriteGate.AcquireAsync(parentInstanceId, cancellationToken);
        var recording = HopDataView.TryRecordChildTerminal(parentInstanceId, subInstanceId, terminal);
        if (recording == HopChildTerminalRecording.NotExpected)
        {
            return false;
        }

        logger.SubItemTerminalStoredInRunningHop(
            terminal.Outcome.ToString(), subInstanceId, parentInstanceId, recording.ToString());
        return true;
    }
}
