namespace BBT.Workflow.Scripting.Related;

/// <summary>
/// Script-facing projection of one of the current instance's own correlations — the relationship row only, with no
/// read of the related instance (vnext#1259). Returned by <see cref="IRelatedInstanceAccessor.SubCorrelationsAsync"/>,
/// which does not count against <see cref="RelatedAccessOptions.MaxResolutionsPerContext"/>: a fan-in gate can count
/// any number of children.
/// </summary>
public sealed class RelatedCorrelationView
{
    /// <summary>The child instance identifier.</summary>
    public Guid InstanceId { get; init; }

    /// <summary>Sub workflow key (<c>InstanceCorrelation.SubFlowName</c>).</summary>
    public string SubFlowKey { get; init; } = string.Empty;

    /// <summary>"S" (SubFlow) or "P" (SubProcess).</summary>
    public string SubFlowType { get; init; } = string.Empty;

    /// <summary>Whether the correlation is closed — the child ended (completed, faulted or cancelled).</summary>
    public bool CorrelationCompleted { get; init; }

    /// <summary>Terminal outcome name (Completed / Faulted / Canceled); null while the correlation is open.</summary>
    public string? TerminalOutcome { get; init; }

    /// <summary>When the correlation closed; null while it is open.</summary>
    public DateTime? CompletedAt { get; init; }
}
