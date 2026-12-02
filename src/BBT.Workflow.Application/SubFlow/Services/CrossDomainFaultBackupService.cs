using BBT.Aether.Uow;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.Gateway;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BBT.Workflow.SubFlow;

/// <summary>
/// Durable backup of the cross-domain sub-fault relay. The post-commit relay tells a parent in
/// another domain about a child's fault once; when that call is lost (it failed, it timed out, the
/// process stopped before it), the fault's outbox row still reaches this domain's Inbox, which hands
/// it here instead of dropping it. The Inbox's own redelivery is the retry: every outcome but
/// <see cref="CrossDomainFaultBackupOutcome.Retry"/> ends the delivery.
/// <para>
/// A fault is revocable — a retry takes the sub item out of it — and this delivery can arrive
/// minutes later, so the sub item is read first and only a fault it still rests in is relayed
/// (the same rule the fault cleanup follows, vnext#1252). A sub item that cannot be found, or that
/// names another parent, is not relayed either: the caller supplies the body, and this action must
/// not fault an arbitrary instance in another domain on its word.
/// </para>
/// <para>
/// One hop only: the gateway posts to the parent domain's terminal <c>sub/fault</c>, which never
/// forwards. The call is bounded well below the Inbox's own invocation timeout, because the Inbox
/// handles one event at a time and a parent domain that hangs would otherwise hold every other
/// delivery of this domain behind it. The parent finishes a settlement it has started on its own
/// (its endpoint is detached from the caller), and the next delivery then reads "already settled".
/// </para>
/// <para>
/// The relay gets a head start. The outbox path is fast: in the cross-domain lab this delivery
/// reached the parent 20–58 ms after the relay and, in half the runs, while the relay's request was
/// still open. Left alone, a pause on the relay's path would let the backup settle the parent first,
/// with <c>Sync = false</c>, and the relay would return before the parent has rested — which, in a
/// synchronous start, lets the parent's start compensation fault it under a running boundary
/// transition. So a fault younger than <see cref="RelayHeadStart"/> is held until it is that old.
/// The wait is measured from the fault, not from this call: a burst of faults ages together, and a
/// redelivery waits nothing.
/// </para>
/// </summary>
public sealed class CrossDomainFaultBackupService(
    IInstanceRepository instanceRepository,
    IInstanceCommandGateway instanceCommandGateway,
    IUnitOfWorkManager uowManager,
    IOptions<WorkflowExecutionOptions> options,
    ILogger<CrossDomainFaultBackupService> logger) : ICrossDomainFaultBackupService
{
    /// <summary>Upper bound of the cross-domain call. Kept under the Inbox forward timeout (60 s by default).</summary>
    internal static readonly TimeSpan RemoteBound = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How old a fault must be before this backup acts on it. About 16 times the longest relay
    /// request measured in the lab (121 ms); with <see cref="RemoteBound"/> still well under the
    /// Inbox lease (30 s) and forward timeout (60 s).
    /// </summary>
    internal static readonly TimeSpan RelayHeadStart = TimeSpan.FromSeconds(2);

    /// <summary>Test seam for the head-start wait and the clock.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// <inheritdoc cref="Delay" />
    internal Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

    /// <summary>
    /// How much longer the relay keeps its head start. Never more than <see cref="RelayHeadStart"/>:
    /// a fault stamped in the future (a clock ahead of this host's) waits the head start, not the skew.
    /// </summary>
    internal static TimeSpan HeadStartRemaining(DateTime faultedAt, DateTime utcNow)
    {
        var age = utcNow - (faultedAt.Kind == DateTimeKind.Local ? faultedAt.ToUniversalTime() : faultedAt);
        if (age >= RelayHeadStart)
            return TimeSpan.Zero;

        return age <= TimeSpan.Zero ? RelayHeadStart : RelayHeadStart - age;
    }

    /// <inheritdoc />
    public async Task<CrossDomainFaultBackupOutcome> RelayAsync(
        SubFlowFaultedInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!options.Value.CrossDomainFaultBackupEnabled)
        {
            logger.CrossDomainFaultBackupDisabled(input.SubInstanceId, input.InstanceId, input.Domain);
            return CrossDomainFaultBackupOutcome.Disabled;
        }

        try
        {
            // Before the sub item is read, so the check below sees it as it is after the wait; and
            // outside the bound of the cross-domain call.
            var headStart = HeadStartRemaining(input.FaultedAt, UtcNow());
            if (headStart > TimeSpan.Zero)
                await Delay(headStart, cancellationToken);

            var verdict = await CheckSubItemAsync(input, cancellationToken);
            if (verdict is { } settled)
                return settled;

            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bound.CancelAfter(RemoteBound);

            // The sync caller, if there was one, was answered by the relay or gave up long ago.
            var result = await instanceCommandGateway.FaultAsync(input with { Sync = false }, bound.Token);
            if (result.IsSuccess)
            {
                logger.CrossDomainFaultBackupAcknowledged(input.SubInstanceId, input.InstanceId, input.Domain);
                return CrossDomainFaultBackupOutcome.Relayed;
            }

            logger.CrossDomainFaultBackupAttemptFailed(
                input.SubInstanceId, input.InstanceId, input.Domain, result.Error.Code ?? result.Error.Message);
            return CrossDomainFaultBackupOutcome.Retry;
        }
        catch (Exception ex)
        {
            // A timeout of the bound, a transport policy rejection, a failed read: all of them mean
            // "not delivered yet". Nothing is thrown to the endpoint, so its answer is always the
            // one status the Inbox redelivers on.
            logger.CrossDomainFaultBackupAttemptFailed(
                input.SubInstanceId, input.InstanceId, input.Domain, ex.GetType().Name);
            return CrossDomainFaultBackupOutcome.Retry;
        }
    }

    /// <summary>
    /// Reads the sub item in a unit of work of its own, closed before the cross-domain call so that
    /// no connection is held across it. Returns <c>null</c> when the fault is current and must be
    /// relayed, else the outcome that ends this delivery.
    /// </summary>
    private async Task<CrossDomainFaultBackupOutcome?> CheckSubItemAsync(
        SubFlowFaultedInput input,
        CancellationToken cancellationToken)
    {
        await using var uow = uowManager.Begin(new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew });
        var subItem = await instanceRepository.FindLeanByIdAsync(input.SubInstanceId, cancellationToken);

        if (subItem is null)
        {
            logger.CrossDomainFaultBackupAttemptFailed(
                input.SubInstanceId, input.InstanceId, input.Domain, "sub_item_not_found");
            return CrossDomainFaultBackupOutcome.Retry;
        }

        if (subItem.ToSubFlowContractInfo().Id != input.InstanceId)
        {
            logger.CrossDomainFaultBackupAttemptFailed(
                input.SubInstanceId, input.InstanceId, input.Domain, "sub_item_names_another_parent");
            return CrossDomainFaultBackupOutcome.Retry;
        }

        if (!InstanceCancellationService.IsTheFaultThatRaisedTheCleanup(subItem, input.FaultedAt))
        {
            logger.CrossDomainFaultBackupStale(
                input.SubInstanceId, input.InstanceId, input.Domain, input.FaultedAt, subItem.Status.Code);
            return CrossDomainFaultBackupOutcome.Stale;
        }

        return null;
    }
}
