namespace BBT.Workflow.Instances;

/// <summary>
/// What a SubProcess wake (vnext#1259) reads of the parent before it decides: its status, the state it rests in, the
/// flow version it runs, whether it rests parked (<see cref="InstanceParkedMarker"/>) and whether a SubFlow (<c>S</c>)
/// child owns it.
/// </summary>
/// <param name="InstanceId">The parent instance.</param>
/// <param name="Status">Its status.</param>
/// <param name="CurrentState">The state it rests in.</param>
/// <param name="FlowVersion">The flow version it runs.</param>
/// <param name="IsParked">True when the row carries the parked marker.</param>
/// <param name="HasOpenSubFlow">True when an open SubFlow (<c>S</c>) correlation owns the parent.</param>
public sealed record SubProcessWakeSnapshot(
    Guid InstanceId,
    InstanceStatus Status,
    string? CurrentState,
    string FlowVersion,
    bool IsParked,
    bool HasOpenSubFlow)
{
    /// <summary>True for a Completed, Faulted or Passive parent: nothing is left to wake.</summary>
    public bool IsEnded => Status == InstanceStatus.Completed || Status == InstanceStatus.Faulted || Status == InstanceStatus.Passive;
}
