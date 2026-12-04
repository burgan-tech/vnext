namespace BBT.Workflow.BackgroundJobs;

/// <summary>
/// Ambient name of the instance job whose handler is executing in the current async flow.
/// </summary>
/// <remarks>
/// Every job handler that can run a transition to a terminal state (transition, timer, flow timeout,
/// long-poll ack, state notify) sets it for the duration of its run and closes its own
/// <c>InstanceJobs</c> row in its <c>finally</c>. While it runs, that row is still active, so the
/// terminal-cleanup decision (<see cref="Instances.ITerminalCleanupDecider"/>) ignores it — otherwise
/// every completion reached from a job would look like it still had a job to cancel. Only the name is
/// carried: a job name embeds its instance id, so it can never hide another instance's row.
/// </remarks>
public static class RunningJobScope
{
    private static readonly AsyncLocal<string?> CurrentValue = new();

    /// <summary>The executing job's name, or <c>null</c> outside a job handler.</summary>
    public static string? Current => CurrentValue.Value;

    /// <summary>
    /// Sets the executing job's name for the current async scope. Dispose the returned token to restore
    /// the previous value.
    /// </summary>
    /// <param name="jobName">The job name as stored in <c>InstanceJobs.JobName</c>.</param>
    public static IDisposable Set(string? jobName)
    {
        var previous = CurrentValue.Value;
        CurrentValue.Value = jobName;
        return new ScopeToken(previous);
    }

    private sealed class ScopeToken(string? previous) : IDisposable
    {
        public void Dispose() => CurrentValue.Value = previous;
    }
}
