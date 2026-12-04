namespace BBT.Workflow.Execution;

/// <summary>
/// A request, made by a run that just ended at a rest point, to look at an automatic-transition gate once more
/// after the run's unit of work has committed. Read by <c>TransitionRunner</c>, which hands it to
/// <c>IParkedGateRecheck</c> in a fresh scope.
/// </summary>
/// <remarks>
/// A gate parks the instance Busy (its state has automatic transitions and none was satisfied). Two writers race
/// on such a gate: the chain that parks it (it evaluates the rule on the data it holds) and an <c>updateData</c>
/// that brings the data the rule waits for (it evaluates the automatic transitions of the state it LOADED). Both
/// commit under the <c>Instances</c> row lock, so whichever commits second sees the other's write; that one asks
/// for the recheck. Without it neither side re-evaluates and the instance stays Busy with no owner.
/// </remarks>
/// <param name="StateKey">The state whose gate is rechecked; the recheck does nothing if the instance left it.</param>
/// <param name="SeenDataSequence">
/// The <c>DataSequence</c> of the data the parking hop's gate was evaluated on. The recheck goes on only when the
/// persisted head (the instance row's <c>DataSequence</c>) differs. Null when the data is known to have moved (<paramref name="DataMoved"/>) or when no comparison applies.
/// </param>
/// <param name="DataMoved">True when the data is known to have moved since the gate was evaluated.</param>
/// <param name="RequestingTransitionKey">
/// For the <c>updateData</c> side: its own transition key, excluded when looking for a live owner of the Busy
/// (the same rule as the updateData continuation). Null for the parking chain's own recheck.
/// </param>
public sealed record ParkedGateRecheck(
    string StateKey,
    long? SeenDataSequence,
    bool DataMoved,
    string? RequestingTransitionKey);
