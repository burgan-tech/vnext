using BBT.Aether.Events;
using BBT.Aether.Uow;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.ExceptionHandling;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.PostCommit.Relay;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using BBT.Workflow.SubFlow.PendingCorrelation;

namespace BBT.Workflow.SubFlow;

/// <inheritdoc cref="ISubflowStateService" />
public sealed class SubflowStateService(
    IUnitOfWorkManager uowManager,
    IInstanceRepository instanceRepository,
    ITransitionLockScopeFactory transitionLockScopeFactory,
    IPostCommitRelayDispatcher relayDispatcher,
    IOptions<WorkflowExecutionOptions> executionOptions,
    IPendingSubItemCorrelationStore pendingCorrelations,
    ILogger<SubflowStateService> logger)
    : ISubflowStateService
{
    // Its own, short backoff — not the terminal paths' SubItemTerminalLockRetry. See
    // WorkflowExecutionOptions.SubItemStateLockRetry for the measurement behind it.
    // Span tag recording how a delivery ended (applied, dropped and why, not found).
    private const string ResultTag = "vnext.subflow.result";

    private LockAcquireWait StateLockWait => executionOptions.Value.SubItemStateLockRetry.ToLockAcquireWait();

    /// <inheritdoc />
    public async Task UpdateParentStateAsync(
        SubFlowStateChangedInput input,
        CancellationToken cancellationToken = default)
    {
        using var activity = SubFlowActivityHelper.StartActivity($"SubFlow.StateChange/{input.Domain}/{input.Flow}");
        SubFlowActivityHelper.EnrichWithStateChange(
            activity,
            input.SubInstanceId,
            input.ParentInstanceId,
            input.Domain,
            input.Flow,
            input.NewState);
        activity?.SetTag(TelemetryConstants.TagNames.SubflowNotificationSeq, input.NotificationSeq);
        activity?.SetTag(TelemetryConstants.TagNames.SubflowDelivery,
            DeliveryPath(input));
        activity?.SetTag(TelemetryConstants.TagNames.SubflowChangedAt, input.ChangedAt.ToUniversalTime().ToString("O"));

        using (logger.BeginScope(new Dictionary<string, object>
        {
            [TelemetryConstants.TagNames.Domain] = input.Domain,
            [TelemetryConstants.TagNames.Flow] = input.Flow,
            [TelemetryConstants.TagNames.FlowVersion] = input.Version ?? "N/A",
            [TelemetryConstants.TagNames.InstanceId] = input.ParentInstanceId,
            [TelemetryConstants.TagNames.ParentInstanceId] = input.ParentInstanceId,
            [TelemetryConstants.TagNames.SubflowInstanceId] = input.SubInstanceId
        }))
        {
            try
            {
                logger.SubFlowStateChangeReceived(
                    input.SubInstanceId,
                    input.ParentInstanceId,
                    input.NewState);

                var upwardEvents = await ApplyAsync(input, activity, cancellationToken);
                if (upwardEvents is null)
                    return;

                // Outside the lock and after the commit: when this parent is ITSELF a subflow, the
                // write above raised its own InstanceSubStateChangedEvent for the grandparent. Those
                // events ride the outbox like every other event; handing them to the dispatcher here
                // is the second call site that makes the fast path walk the whole ancestor chain
                // instead of stopping one level up. Relaying after the lock is released keeps each
                // level's lock held only for its own write.
                await relayDispatcher.RelayAsync(upwardEvents, cancellationToken);

                SubFlowActivityHelper.SetSuccess(activity);
            }
            catch (Exception ex)
            {
                SubFlowActivityHelper.SetError(activity, ex.Message, ex);
                throw;
            }
        }
    }

    /// <summary>
    /// Applies the state change under the per-sub-item lock. Returns the events the write raised for
    /// the level above (empty when this parent is not itself a subflow), or <c>null</c> when the
    /// change was not applied at all.
    /// </summary>
    private async Task<IReadOnlyList<DomainEventEnvelope>?> ApplyAsync(
        SubFlowStateChangedInput input,
        System.Diagnostics.Activity? activity,
        CancellationToken cancellationToken)
    {
        // Same per-sub-item key the three terminal paths take (SubflowCompletionService,
        // SubflowFaultService, SubflowCancellationService). This was the ONLY parent-mutation path
        // that mutated the correlation + parent pair with no lock at all, which is what made its
        // read-check-write guard a real TOCTOU: two deliveries could both read the same
        // SubFlowStateChangedAt, both pass the check, and the older one land last. Sub-item
        // granularity, so sibling subflows never serialize against each other; and the write order
        // (one SaveChanges batch, Instances before InstancesCorrelations) stays identical to the
        // terminal paths', so there is no lock-order inversion between them.
        var lockKey = $"vnext:{input.Domain}:{input.Flow}:{input.ParentInstanceId}:sub:{input.SubInstanceId:N}";

        // The child's terminal Completed status belongs to the terminal event raised in the same
        // commit, whose settlement records the final state and re-derives this parent's projection.
        // Applying it here is a no-op after that settlement and a wrong projection before it — on
        // either delivery path. Decided from the input alone: no read, no lock.
        if (SubStateTerminalStatus.IsSupersededByTerminalEvent(input.NewStatus))
        {
            logger.SubFlowStateChangeTerminalSuperseded(input.SubInstanceId, input.ParentInstanceId, input.NewStatus!);
            activity?.SetTag(ResultTag, SubStateTerminalStatus.SupersededReason);
            return null;
        }

        // The backup delivery of a notification the relay already committed is the usual contender
        // for this lock, and applying it changes nothing. Recognise that from the committed rows
        // first, without the lock. Relay deliveries skip this read: they are almost always first.
        if (input.IsBackupDelivery && await IsAlreadyAppliedAsync(input, activity, cancellationToken))
            return null;

        // Bounded wait rather than fail-fast, for the same reason the terminal paths wait: the
        // critical section is one short transaction, and a duplicate that arrives while the original
        // is still inside it cannot see the pending write — failing immediately would push it into a
        // full broker re-delivery cycle instead.
        await using var lockScope = await transitionLockScopeFactory.AcquireAsync(
            lockKey, StateLockWait, cancellationToken);

        if (!lockScope.IsAcquired)
        {
            // The holder may have been the other delivery of this very notification. If it has now
            // committed, there is nothing left to do — answer instead of forcing a redelivery cycle.
            if (input.IsBackupDelivery && await IsAlreadyAppliedAsync(input, activity, cancellationToken))
                return null;

            logger.SubFlowStateChangeLockNotAcquired(lockKey, input.SubInstanceId);
            activity?.SetTag(ResultTag, "lock_not_acquired");
            throw new SubflowTerminalLockNotAcquiredException(
                input.Domain,
                input.Flow,
                input.ParentInstanceId.ToString(),
                "StateChange");
        }

        // Transactional, unlike the terminal paths': without a transaction Aether's
        // CommitWithoutTransactionAsync stages the outbox rows AFTER UpdateAsync(autoSave) has
        // already committed the Instance row — documented there as not atomic. The upward
        // InstanceSubStateChangedEvent this hop raises for the grandparent rides those rows, and the
        // relay above hands the same event to the fast path, so the two must become durable together
        // or not at all.
        await using var uow = uowManager.Begin(new UnitOfWorkOptions
        {
            Scope = UnitOfWorkScopeOption.RequiresNew,
            IsTransactional = true
        });

        // Narrow load: only this child's OPEN correlation, no DataList. The default detail load
        // pulls the whole instance-data history unsplit, which this path never reads.
        var parentInstance = await instanceRepository.FindForSubflowStateChangeAsync(
            input.ParentInstanceId, input.SubInstanceId, cancellationToken);

        if (parentInstance == null)
        {
            logger.SubFlowStateChangeParentNotFound(input.ParentInstanceId, input.SubInstanceId);
            activity?.SetTag(ResultTag, "parent_not_found");
            return null;
        }

        var correlation = parentInstance.FindCorrelationBySubInstanceId(input.SubInstanceId);
        if (correlation == null)
        {
            await pendingCorrelations.ThrowIfPendingAsync(
                logger, input.ParentInstanceId, input.SubInstanceId, "state-changed", cancellationToken);
            logger.SubFlowStateChangeCorrelationNotFound(input.SubInstanceId, input.ParentInstanceId);
            activity?.SetTag(ResultTag, "correlation_not_found");
            return null;
        }

        // Out-of-order detection. The authority is the sub-item's own notification counter, written
        // in the same transaction that published the event, so two notifications produced on
        // different pods are still ordered. Equal is ACCEPTED and re-applied: a duplicate delivery
        // carries the same number, re-applying it is idempotent, and rejecting it would close the
        // only recovery path a redelivery has.
        //
        // Sequences are compared only when BOTH sides have one; anything else falls back to the
        // timestamp. A seq-less delivery is either a publisher that predates the counter — the two
        // runtimes coexist during a rolling deploy — or a hand-driven call, and measuring it
        // against a watermark some other node already raised would silently drop every one of
        // them (caught by vnext-example's AFreshSubStateDelivery_IsApplied, which posts sub/state
        // by hand). The timestamp guard is weaker, since a wall clock cannot order two pods, but
        // for that traffic it is exactly the guard that was there before. Both sides are truncated
        // to microseconds because PostgreSQL stores that precision while .NET DateTime carries
        // 100ns ticks.
        var stale = input.NotificationSeq > 0 && correlation.SubFlowNotificationSeq > 0
            ? input.NotificationSeq < correlation.SubFlowNotificationSeq
            : correlation.SubFlowStateChangedAt.HasValue &&
              TruncateToMicroseconds(input.ChangedAt) <
              TruncateToMicroseconds(correlation.SubFlowStateChangedAt.Value);

        if (stale)
        {
            logger.SubFlowStateChangeOutOfOrder(
                input.SubInstanceId,
                input.ChangedAt,
                correlation.SubFlowStateChangedAt ?? input.ChangedAt,
                correlation.SubFlowCurrentState,
                input.NewState);
            activity?.SetTag(ResultTag, "out_of_order");
            return null;
        }

        // Update correlation's SubFlowCurrentState with timestamp and the ordering watermark
        correlation.UpdateSubFlowState(input.NewState, input.ChangedAt, input.NotificationSeq);

        // Propagate EffectiveState AND the sub-item's effective status to the parent. When the
        // parent is itself a SubFlow this raises the upward InstanceSubStateChangedEvent for ITS
        // parent — for a status-only change too, which is what walks the release of a chain reserve
        // all the way back to the level the client is polling.
        parentInstance.PropagateEffectiveStateToParent(
            input.NewState,
            input.NewStateType,
            input.NewStateSubType,
            InstanceStatus.TryFromCode(input.NewStatus));

        // Snapshot BEFORE the save: the SaveChanges sink drains and clears the aggregate's events.
        var upwardEvents = parentInstance.GetDomainEvents().ToList();

        await instanceRepository.UpdateAsync(parentInstance, true, cancellationToken);
        await uow.CommitAsync(cancellationToken);

        logger.SubFlowStateChangeApplied(
            input.SubInstanceId,
            input.ParentInstanceId,
            input.NewState);

        return upwardEvents;
    }

    /// <summary>
    /// Whether the committed rows already reflect this notification, read without the lock. True for
    /// (a) a stale delivery — the same ordering predicate as the locked path; safe unlocked because
    /// the watermark only moves forward, under the lock — (b) an exact duplicate whose values the
    /// parent and its correlation already carry, which the locked path would re-apply as a no-op, and
    /// (c) a correlation a terminal settlement has already closed, which the locked path would answer
    /// with "not found" and no write — only a SubFlow child publishes on this channel, so the closed
    /// row is always that child's own. Anything else (parent missing, no correlation at all,
    /// projection different) returns false and takes the locked path, which owns every write and
    /// every genuine not-found answer.
    /// </summary>
    private async Task<bool> IsAlreadyAppliedAsync(
        SubFlowStateChangedInput input,
        System.Diagnostics.Activity? activity,
        CancellationToken cancellationToken)
    {
        var probe = await instanceRepository.ProbeSubflowStateAsync(
            input.ParentInstanceId, input.SubInstanceId, cancellationToken);
        if (probe is null)
            return false;

        var reason = AlreadyAppliedReason(input, probe);
        if (reason is null)
            return false;

        logger.SubFlowStateChangeBackupAlreadyApplied(input.SubInstanceId, input.ParentInstanceId, reason);
        activity?.SetTag(ResultTag, $"backup_{reason}");
        return true;
    }

    /// <summary>
    /// Why the committed rows already reflect <paramref name="input"/> — <c>correlation_closed</c>,
    /// <c>out_of_order</c> or <c>duplicate</c> — or <c>null</c> when the locked path must decide.
    /// </summary>
    private static string? AlreadyAppliedReason(SubFlowStateChangedInput input, SubflowStateProbe probe)
    {
        // A late backup for a child whose terminal settlement already ran: the same "nothing to
        // write" the locked path would reach, minus the lock it would contend for with that
        // settlement. A settlement reverted afterwards re-publishes its terminal event, so
        // nothing this drop skips is lost (the locked path drops it identically). No correlation at
        // all stays the locked path's genuine not-found answer.
        if (!probe.HasOpenCorrelation)
            return probe.HasClosedCorrelation ? "correlation_closed" : null;

        var bothSequenced = input.NotificationSeq > 0 && probe.SubFlowNotificationSeq > 0;
        var eventStamp = TruncateToMicroseconds(input.ChangedAt);
        var storedStamp = probe.SubFlowStateChangedAt is { } at ? TruncateToMicroseconds(at) : (DateTime?)null;

        var stale = bothSequenced
            ? input.NotificationSeq < probe.SubFlowNotificationSeq
            : storedStamp.HasValue && eventStamp < storedStamp.Value;
        if (stale)
            return "out_of_order";

        var sameNotification = bothSequenced
            ? input.NotificationSeq == probe.SubFlowNotificationSeq
            : storedStamp == eventStamp;

        return sameNotification && IsProjected(input, probe) ? "duplicate" : null;
    }

    /// <summary>
    /// Mirrors what the locked path would write: the correlation's recorded state, and
    /// PropagateEffectiveStateToParent's own "nothing moved" test on the parent.
    /// </summary>
    private static bool IsProjected(SubFlowStateChangedInput input, SubflowStateProbe probe) =>
        probe.SubFlowCurrentState == input.NewState &&
        (string.IsNullOrWhiteSpace(probe.EffectiveState) ? string.Empty : probe.EffectiveState) == input.NewState &&
        probe.EffectiveStateType == input.NewStateType &&
        probe.EffectiveStateSubType == input.NewStateSubType &&
        (InstanceStatus.TryFromCode(input.NewStatus) is not { } status || probe.EffectiveStatus.Equals(status));

    // The `vnext.subflow.delivery` tag value: which path brought this notification.
    private static string DeliveryPath(SubFlowStateChangedInput input)
    {
        if (input.IsStartResponseDelivery)
            return "start-response";
        return input.IsBackupDelivery ? "inbox" : "relay";
    }

    // Truncates a DateTime to microsecond precision (removes sub-microsecond ticks).
    // PostgreSQL stores timestamps with microsecond precision; .NET DateTime uses 100ns ticks.
    // Without truncation, a stored-then-read value may differ by up to 900ns from the original,
    // causing valid equal-timestamp events to appear out-of-order.
    private static DateTime TruncateToMicroseconds(DateTime dt)
        => new(dt.Ticks - dt.Ticks % 10, dt.Kind);
}
