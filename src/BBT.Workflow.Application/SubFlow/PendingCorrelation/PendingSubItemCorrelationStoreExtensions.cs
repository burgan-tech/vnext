using BBT.Workflow.ExceptionHandling;
using BBT.Workflow.Logging;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.SubFlow.PendingCorrelation;

/// <summary>The receivers' one rule for a delivery that found no correlation row.</summary>
public static class PendingSubItemCorrelationStoreExtensions
{
    /// <summary>
    /// Called where a sub item's delivery found no correlation row on its parent. A pending relation recorded by the
    /// parent means the parent has not committed the row yet: throws <see cref="SubItemCorrelationPendingException"/>
    /// (transient, the delivery is redelivered). Otherwise returns, and the caller drops the delivery as before.
    /// </summary>
    /// <param name="store">The pending-relation store.</param>
    /// <param name="logger">The receiver's logger.</param>
    /// <param name="parentInstanceId">The parent instance.</param>
    /// <param name="subInstanceId">The sub item instance.</param>
    /// <param name="signal">The delivery kind, for the log and the error (<c>completed</c>, <c>faulted</c>, ...).</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    public static async Task ThrowIfPendingAsync(
        this IPendingSubItemCorrelationStore store,
        ILogger logger,
        Guid parentInstanceId,
        Guid subInstanceId,
        string signal,
        CancellationToken cancellationToken)
    {
        if (!await store.IsPendingAsync(parentInstanceId, subInstanceId, cancellationToken))
            return;

        logger.SubItemCorrelationPending(subInstanceId, parentInstanceId, signal);
        throw new SubItemCorrelationPendingException(parentInstanceId, subInstanceId, signal);
    }
}
