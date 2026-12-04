namespace BBT.Workflow.Instances;

/// <summary>
/// Lightweight projection of the instance columns that determine whether a cached
/// state-function response is still valid. Loaded via a single-row projection query
/// (no includes) so long-poll validation does not materialize the full aggregate.
/// </summary>
/// <param name="Id">Identifier of the instance row actually resolved for the requested identifier.
/// Compared against the cached entry so a newer row reusing the same key invalidates the cache.</param>
/// <param name="Key">Instance business key.</param>
/// <param name="EffectiveState">Externally exposed state column (includes subflow propagation).</param>
/// <param name="Status">Instance status.</param>
/// <param name="EffectiveStatus">Externally exposed status column — the deepest active SubFlow's
/// status when one exists, otherwise the instance's own. The parent row alone cannot see a
/// subflow-internal Busy/Active flip, so without this member an accept that reserves the chain
/// (which writes only the LEAF's status) leaves the parent's fingerprint bit-identical and a cached
/// state response stays valid while the client-visible status has already moved.</param>
/// <param name="FlowVersion">Bound flow version; a version migration can change transitions/views
/// without a state or status change.</param>
/// <param name="HasActiveSubFlow">True when an open SubFlow-type correlation exists. The state
/// response is then built from a live subflow call, so it must not be served from cache.</param>
/// <param name="CorrelationCount">Total child correlations, active and completed. The state response
/// carries the full correlation set, so a newly started sub item must invalidate the cached body even
/// when state and status are unchanged.</param>
/// <param name="CompletedCorrelationCount">Completed child correlations. Moves when a sub item
/// terminates and moves back when a completion is reverted — neither changes the total count.</param>
/// <param name="LastCorrelationCompletedAt">Newest completion timestamp across child correlations,
/// or null when none has completed. Distinguishes a revert-and-recomplete that leaves both counts at
/// their original values.</param>
/// <param name="LastSubFlowStateChangedAt">Newest sub-item state-change timestamp across child
/// correlations, or null when none has reported a state. A sub item advancing its own state changes
/// neither count.</param>
/// <param name="HasActiveIncident">Denormalized instance column: true while an unresolved incident is
/// recorded. The state body carries an <c>incident</c> block, and an error-boundary transition can
/// open (Abort + transition) or close (<c>FinalizeTransitionStep</c>) an incident without moving state
/// or status — so the flag must take part in cache validation.</param>
/// <param name="IsAwaitingLongPollAck">True while a long-poll acknowledge token is armed
/// (<c>Instance.LongPollAckToken</c> not null). The state body's <c>interaction</c> block is present
/// exactly while it is set. Status alone does not cover it: a resume writes the status flip and the
/// token clear in two separate commits, and a poll that rebuilds the body between them would otherwise
/// cache the still-armed <c>interaction</c> under the final ETag and serve it until the entry expires.</param>
/// <param name="DataSequence">The instance row's head data sequence (<c>Instances.DataSequence</c>). The state body carries
/// the head row's <c>entityEtag</c> (and data-driven parts such as view selection), and a data-only write — an
/// updateData, a SubFlow output mapping — moves none of the other members; without this term a cached body kept the
/// previous <c>entityEtag</c> behind a 304.</param>
/// <remarks>
/// The four correlation members must be computed over the <em>full</em> correlation set — active and
/// completed. See <see cref="FromInstance"/>: the aggregate's own collection is loaded with an
/// active-only filtered include, so it must never be the source, or the full-build ETag would never
/// match the one the projection query computes and the cache would invalidate on every poll.
/// Each member is expressed so that LINQ-to-Objects and SQL agree exactly: <c>Count</c> maps to
/// <c>COUNT</c>, and <c>Max</c> over a nullable projection ignores nulls and yields null for an
/// all-null (or empty) set in both.
/// </remarks>
public sealed record InstanceStateFingerprint(
    Guid Id,
    string? Key,
    string? EffectiveState,
    InstanceStatus Status,
    InstanceStatus EffectiveStatus,
    string? FlowVersion,
    bool HasActiveSubFlow,
    int CorrelationCount,
    int CompletedCorrelationCount,
    DateTime? LastCorrelationCompletedAt,
    DateTime? LastSubFlowStateChangedAt,
    bool HasActiveIncident = false,
    bool IsAwaitingLongPollAck = false,
    long? DataSequence = null)
{
    /// <summary>
    /// Builds the fingerprint from an already-loaded aggregate — the full-build path uses this
    /// so its ETag is computed from exactly the same values the projection query would return.
    /// </summary>
    /// <param name="instance">The loaded instance aggregate.</param>
    /// <param name="allCorrelations">The instance's child correlations, active <em>and</em> completed,
    /// read separately. Required as an explicit argument precisely because
    /// <c>instance.ChildCorrelations</c> is loaded active-only on the state path.</param>
    public static InstanceStateFingerprint FromInstance(
        Instance instance,
        IReadOnlyCollection<InstanceCorrelation> allCorrelations) =>
        new(instance.Id,
            instance.Key,
            instance.EffectiveState,
            instance.Status,
            instance.EffectiveStatus,
            instance.FlowVersion,
            instance.HasActiveSubFlow,
            allCorrelations.Count,
            allCorrelations.Count(c => c.IsCompleted),
            allCorrelations.Select(c => c.CompletedAt).Max(),
            allCorrelations.Select(c => c.SubFlowStateChangedAt).Max(),
            instance.HasActiveIncident,
            instance.IsAwaitingLongPollAck,
            instance.DataSequence);
}
