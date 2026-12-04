using BBT.Workflow.Definitions;

namespace BBT.Workflow.Instances;

/// <summary>
/// Every instance-row column the single instance GET body is built from, read by one primary-key projection on
/// <c>Instances</c> (no data row, no correlations). The latest data row enters as <see cref="DataSequence"/>: a new
/// head row moves it, and the body's <c>attributes</c> and <c>entityEtag</c> move with it. The GET's ETag is computed
/// from this record on both paths — the 304 fast path from the projection, the full path from
/// <see cref="FromInstance"/> — so the two must carry the same values for the same row.
/// </summary>
/// <param name="Id">Instance id.</param>
/// <param name="Key">Instance key.</param>
/// <param name="Flow">Flow key.</param>
/// <param name="FlowVersion">Flow version the instance runs on (decides the exposure plan).</param>
/// <param name="Tags">Instance tags.</param>
/// <param name="CurrentState">Current state.</param>
/// <param name="EffectiveState">Effective state.</param>
/// <param name="Status">Status.</param>
/// <param name="EffectiveStatus">Effective status (served clamped through <see cref="Instance.GetEffectiveStatus"/>).</param>
/// <param name="Type">Instance type.</param>
/// <param name="EffectiveStateType">Effective state type.</param>
/// <param name="EffectiveStateSubType">Effective state sub type.</param>
/// <param name="CurrentStateType">Current state type.</param>
/// <param name="CurrentStateSubType">Current state sub type.</param>
/// <param name="Stage">Stage label.</param>
/// <param name="CompletedAt">Completion time.</param>
/// <param name="Duration">Duration.</param>
/// <param name="CreatedAt">Creation time.</param>
/// <param name="ModifiedAt">Last modification time.</param>
/// <param name="CreatedBy">Creator.</param>
/// <param name="CreatedByBehalfOf">Creator's behalf-of subject.</param>
/// <param name="ModifiedBy">Last modifier.</param>
/// <param name="ModifiedByBehalfOf">Last modifier's behalf-of subject.</param>
/// <param name="HasActiveIncident">Whether an unresolved incident exists (the body's incident links).</param>
/// <param name="DataSequence">The latest data row's sequence; null for an instance without data.</param>
public sealed record InstanceGetFingerprint(
    Guid Id,
    string? Key,
    string Flow,
    string FlowVersion,
    IReadOnlyList<string> Tags,
    string? CurrentState,
    string? EffectiveState,
    InstanceStatus Status,
    InstanceStatus EffectiveStatus,
    InstanceType Type,
    StateType? EffectiveStateType,
    StateSubType? EffectiveStateSubType,
    StateType? CurrentStateType,
    StateSubType? CurrentStateSubType,
    string? Stage,
    DateTime? CompletedAt,
    TimeSpan? Duration,
    DateTime CreatedAt,
    DateTime? ModifiedAt,
    string? CreatedBy,
    string? CreatedByBehalfOf,
    string? ModifiedBy,
    string? ModifiedByBehalfOf,
    bool HasActiveIncident,
    long? DataSequence)
{
    /// <summary>The same values, taken from a loaded aggregate (the GET's full path).</summary>
    public static InstanceGetFingerprint FromInstance(Instance instance) => new(
        instance.Id,
        instance.Key,
        instance.Flow,
        instance.FlowVersion,
        instance.Tags,
        instance.CurrentState,
        instance.EffectiveState,
        instance.Status,
        instance.EffectiveStatus,
        instance.Type,
        instance.EffectiveStateType,
        instance.EffectiveStateSubType,
        instance.CurrentStateType,
        instance.CurrentStateSubType,
        instance.Stage,
        instance.CompletedAt,
        instance.Duration,
        instance.CreatedAt,
        instance.ModifiedAt,
        instance.CreatedBy,
        instance.CreatedByBehalfOf,
        instance.ModifiedBy,
        instance.ModifiedByBehalfOf,
        instance.HasActiveIncident,
        instance.DataSequence);
}
