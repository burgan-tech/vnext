namespace BBT.Workflow.SubFlow;

/// <summary>
/// Ambient state of one SubProcess wake (vnext#1259), flowing with the async call that runs it.
/// <list type="bullet">
///   <item>The pipeline's continuation boundary records what became of the wake's winner — handed off to an owner, or
///   deferred because a hop owns the parent — so the wake knows whether the ends it evaluated are covered.</item>
///   <item>A rest re-check inside the wake's own chain (the winner's chain comes to rest within the wake's call) stands
///   aside: the enclosing wake loops over the parent's unsettled ends itself, so a nested wake for the same parent
///   would only recurse.</item>
/// </list>
/// In-process only: the wake and the chain it starts run in one async flow.
/// </summary>
public sealed class SubProcessWakeScope : IDisposable
{
    private static readonly AsyncLocal<SubProcessWakeScope?> Ambient = new();

    private readonly SubProcessWakeScope? _outer;

    private SubProcessWakeScope(Guid parentInstanceId, SubProcessWakeScope? outer)
    {
        ParentInstanceId = parentInstanceId;
        _outer = outer;
    }

    /// <summary>The wake running in this async flow, or null.</summary>
    public static SubProcessWakeScope? Current => Ambient.Value;

    /// <summary>The parent this wake runs for.</summary>
    public Guid ParentInstanceId { get; }

    /// <summary>True once the evaluation's winner was handed off to an owner (reserve or parked claim).</summary>
    public bool HandedOff { get; private set; }

    /// <summary>True once the evaluation's winner was dropped because a hop owns the parent.</summary>
    public bool Deferred { get; private set; }

    /// <summary>True when a wake for <paramref name="parentInstanceId"/> already runs in this async flow.</summary>
    public static bool IsWaking(Guid parentInstanceId)
    {
        for (var scope = Ambient.Value; scope is not null; scope = scope._outer)
        {
            if (scope.ParentInstanceId == parentInstanceId)
                return true;
        }

        return false;
    }

    /// <summary>Opens a wake scope for <paramref name="parentInstanceId"/>; dispose to restore the outer one.</summary>
    public static SubProcessWakeScope Begin(Guid parentInstanceId)
    {
        var scope = new SubProcessWakeScope(parentInstanceId, Ambient.Value);
        Ambient.Value = scope;
        return scope;
    }

    /// <summary>Resets the outcome before the next evaluation pass.</summary>
    public void ResetOutcome()
    {
        HandedOff = false;
        Deferred = false;
    }

    /// <summary>Records that the winner was handed off.</summary>
    public void RecordHandedOff() => HandedOff = true;

    /// <summary>Records that the winner was dropped (a hop owns the parent).</summary>
    public void RecordDeferred() => Deferred = true;

    /// <inheritdoc />
    public void Dispose() => Ambient.Value = _outer;
}
