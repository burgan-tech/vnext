namespace BBT.Workflow.SubFlow.PendingCorrelation;

/// <summary>
/// The short-lived record of a sub item a parent started before its correlation row was committed. The parent writes
/// it before the start; a receiver that finds no correlation row reads it to tell "not committed yet" (redeliver) from
/// "not the parent's" (drop). Both sides run on the parent's runtime, so it lives in the parent's system cache, also
/// when the sub item belongs to another domain. Expiry is its only cleanup.
/// </summary>
public interface IPendingSubItemCorrelationStore
{
    /// <summary>Records <paramref name="pending"/> for the configured time to live.</summary>
    /// <param name="pending">The relation about to be started.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    Task RecordAsync(PendingSubItemCorrelation pending, CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether a pending relation between <paramref name="parentInstanceId"/> and <paramref name="subInstanceId"/> is
    /// recorded and not expired.
    /// </summary>
    /// <param name="parentInstanceId">The parent instance.</param>
    /// <param name="subInstanceId">The sub item instance.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    Task<bool> IsPendingAsync(Guid parentInstanceId, Guid subInstanceId, CancellationToken cancellationToken = default);
}
