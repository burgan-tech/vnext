namespace BBT.Workflow.SubFlow.PendingCorrelation;

/// <summary>
/// SubProcess settings. Bound from configuration section <c>Workflow:SubProcess</c>.
/// </summary>
public sealed class SubProcessOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Workflow:SubProcess";

    /// <summary>
    /// How long, in seconds, the pending-relation record of a SubProcess start lives (default 120). A terminal delivery
    /// that finds no correlation row while the record exists is redelivered instead of dropped; once the record has
    /// expired, such a delivery is dropped as before. It bounds the redelivery: keep it above the time a parent's hop
    /// needs from the start of a SubProcess child to its commit.
    /// </summary>
    public int PendingCorrelationTtlSeconds { get; set; } = 120;
}
