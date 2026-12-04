using BBT.Aether;

namespace BBT.Workflow.ExceptionHandling;

/// <summary>
/// Thrown when a sub item's terminal outcome or state change reaches its parent before the parent committed the
/// correlation row, while the parent's pending-relation record proves the parent started that sub item. An EXPECTED,
/// short-lived condition, not an internal error: it maps to HTTP 503 (transient) so the inbox orchestration relay
/// redelivers the message. Once the record has expired the delivery is dropped instead, which bounds the redelivery.
/// </summary>
public sealed class SubItemCorrelationPendingException(Guid parentInstanceId, Guid subInstanceId, string signal)
    : UserFriendlyException(
        code: WorkflowErrorCodes.SubItemCorrelationPending,
        message:
        $"The correlation of sub item {subInstanceId} is not committed by parent {parentInstanceId} yet; " +
        $"the {signal} delivery will be retried.");
