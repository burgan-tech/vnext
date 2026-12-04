namespace BBT.Workflow.SubFlow.PendingCorrelation;

/// <summary>
/// What a parent records, before it starts a sub item, about a relation its hop has not committed yet: exactly what a
/// terminal or state-change receiver needs to recognise the sub item as the parent's own while the correlation row is
/// still missing. Short-lived (see <see cref="SubProcessOptions.PendingCorrelationTtlSeconds"/>); nothing removes it.
/// </summary>
public sealed class PendingSubItemCorrelation
{
    /// <summary>The parent instance that starts the sub item.</summary>
    public Guid ParentInstanceId { get; init; }

    /// <summary>The sub item instance id the parent chose for the start.</summary>
    public Guid SubInstanceId { get; init; }

    /// <summary>The id the correlation row will carry.</summary>
    public Guid CorrelationId { get; init; }

    /// <summary>The sub item type code (<c>P</c> for a SubProcess).</summary>
    public string SubFlowType { get; init; } = string.Empty;

    /// <summary>The parent's state at the start.</summary>
    public string ParentState { get; init; } = string.Empty;

    /// <summary>The sub item's domain.</summary>
    public string Domain { get; init; } = string.Empty;

    /// <summary>The sub item's flow.</summary>
    public string Flow { get; init; } = string.Empty;

    /// <summary>The sub item's flow version as requested (the resolved one is known only after the start).</summary>
    public string? Version { get; init; }
}
