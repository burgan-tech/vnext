namespace BBT.Workflow.SubFlow;

/// <summary>
/// The durable backup of the cross-domain sub-fault relay (vnext#1256, vnext#1357). The child
/// domain's Inbox hands it an <c>instance.sub.faulted</c> event whose parent this runtime does NOT
/// host; it relays that fault once to the parent's domain, and its answer tells the Inbox whether to
/// stop or to deliver the event again.
/// </summary>
public interface ICrossDomainFaultBackupService
{
    /// <summary>
    /// Relays the fault of the sub item <paramref name="input"/> names to its parent's domain, when
    /// that fault is still the sub item's current one.
    /// </summary>
    /// <param name="input">The fault, addressed to the parent (the body the parent's <c>sub/fault</c> takes).</param>
    /// <param name="cancellationToken">The request token; the cross-domain call is additionally bounded.</param>
    /// <returns>What happened; only <see cref="CrossDomainFaultBackupOutcome.Retry"/> asks for another delivery.</returns>
    Task<CrossDomainFaultBackupOutcome> RelayAsync(SubFlowFaultedInput input, CancellationToken cancellationToken = default);
}

/// <summary>Outcome of one backup delivery of a cross-domain sub fault.</summary>
public enum CrossDomainFaultBackupOutcome
{
    /// <summary>The parent's domain answered success: it settled the fault now, or had already.</summary>
    Relayed,

    /// <summary>The sub item has left that fault (a retry, a newer fault); nothing was relayed.</summary>
    Stale,

    /// <summary>The backup is switched off; nothing was relayed.</summary>
    Disabled,

    /// <summary>The fault could not be verified or delivered; the event must be delivered again.</summary>
    Retry
}
