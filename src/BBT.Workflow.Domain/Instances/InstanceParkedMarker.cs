namespace BBT.Workflow.Instances;

/// <summary>
/// The parked marker of a Busy instance (vnext#1259): set when an owner's hop comes to rest Busy with no owner left —
/// a state whose transitions are all automatic, or a Busy-subtype state — and cleared by every write that acquires or
/// changes the status. A Busy row WITH the marker has no owner; a Busy row without it is owned by a running hop. It is
/// what lets a SubProcess wake take a parked gate over (<see cref="IInstanceRepository.TryClaimParkedAsync"/>) without
/// ever running beside an owner. A shadow column of <c>Instances</c>, written only set-based, like
/// <see cref="InstanceContinuationClaim"/>.
/// </summary>
public static class InstanceParkedMarker
{
    /// <summary>Shadow column holding the instant the instance parked (UTC); null when it did not, or when owned.</summary>
    public const string ColumnName = "ParkedAt";
}
