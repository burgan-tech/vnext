namespace BBT.Workflow.Instances;

/// <summary>
/// The running transition hop's own view of its instance's data, for code that reaches the instance by id from
/// inside the hop — a script's <c>GetFileAsync</c> on its own instance — rather than through the hop's aggregate.
/// A hop writes its data only at its flush, so the database still holds the pre-hop version while the hop runs; such
/// a reader must see what the hop's scripts and rules see: the hop's pending (merged, not yet written) data.
/// </summary>
/// <remarks>
/// Ambient (<see cref="AsyncLocal{T}"/>): it flows into the hop's parallel task branches, which run in DI scopes of
/// their own, and never into another request. Only the hop's own instance is answered, and only while the
/// <see cref="Enter"/> scope is open: a flow that captured the scope and outlives it (the scope is disposed before the
/// hop's flush) reads the database, as every other request does.
/// <para>
/// It also carries the SubProcess children the running hop is starting in this process
/// (<see cref="ExpectChild"/>): a child that finishes inside its own start reaches the parent's terminal receiver
/// while the parent's correlation exists only in memory. The receiver stores the terminal on the record
/// (<see cref="TryRecordChildTerminal"/>) and the hop applies it to the correlation it creates after the start
/// returns (<see cref="TakeExpectedChild"/>), so the correlation is written closed by the hop's flush. A child the
/// hop did not start — a correlation loaded from the database — is never answered here.
/// The expected-child calls are made under <see cref="InstanceWriteGate"/> for the parent; the record set is
/// also locked internally.
/// </para>
/// </remarks>
public static class HopDataView
{
    private static readonly AsyncLocal<HopScope?> Current = new();

    /// <summary>
    /// Makes <paramref name="instance"/> the running hop's instance until the returned handle is disposed, which
    /// closes the scope (nothing is answered from it afterwards, expected children included) and restores the
    /// previous one.
    /// </summary>
    public static IDisposable Enter(Instance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var previous = Current.Value;
        var scope = new HopScope(instance);
        Current.Value = scope;
        return new Restore(scope, previous);
    }

    /// <summary>
    /// The pending latest data of the running hop's instance when <paramref name="instanceId"/> is that instance and
    /// the hop changed its data; null otherwise (read the database).
    /// </summary>
    public static InstanceData? PendingLatestOf(Guid instanceId)
        => OpenScopeOf(instanceId)?.Instance.DataBuffer?.PendingRow;

    /// <summary>
    /// The running hop's aggregate when <paramref name="instanceId"/> is the hop's own instance; null outside a hop
    /// (a function or extension task list) or for another instance. A change made on it is written by the hop's flush,
    /// with the hop — never earlier, never by a discarded hop.
    /// </summary>
    public static Instance? RunningHopOf(Guid instanceId)
        => OpenScopeOf(instanceId)?.Instance;

    /// <summary>
    /// Records that the running hop of <paramref name="parentInstanceId"/> is about to start the SubProcess child
    /// <paramref name="subInstanceId"/> in this process. False outside that hop (nothing recorded).
    /// </summary>
    public static bool ExpectChild(Guid parentInstanceId, Guid subInstanceId)
    {
        var scope = OpenScopeOf(parentInstanceId);
        if (scope is null)
        {
            return false;
        }

        lock (scope.ExpectedChildren)
        {
            scope.ExpectedChildren[subInstanceId] = new ExpectedChild();
        }

        return true;
    }

    /// <summary>
    /// Stores the terminal of a child the running hop of <paramref name="parentInstanceId"/> is starting.
    /// <see cref="HopChildTerminalRecording.NotExpected"/> — no open hop of that parent, or a child this hop did not
    /// start — means the caller takes the database path.
    /// </summary>
    public static HopChildTerminalRecording TryRecordChildTerminal(
        Guid parentInstanceId,
        Guid subInstanceId,
        HopChildTerminal terminal)
    {
        ArgumentNullException.ThrowIfNull(terminal);
        var scope = OpenScopeOf(parentInstanceId);
        if (scope is null)
        {
            return HopChildTerminalRecording.NotExpected;
        }

        lock (scope.ExpectedChildren)
        {
            if (!scope.ExpectedChildren.TryGetValue(subInstanceId, out var expected))
            {
                return HopChildTerminalRecording.NotExpected;
            }

            if (expected.Terminal is { } existing)
            {
                return existing.Outcome == terminal.Outcome
                    ? HopChildTerminalRecording.Duplicate
                    : HopChildTerminalRecording.Conflict;
            }

            expected.Terminal = terminal;
            return HopChildTerminalRecording.Recorded;
        }
    }

    /// <summary>
    /// Removes the record of an expected child and returns the terminal stored on it, if any. Called when the start
    /// returned (the correlation is created and the terminal applied to it) and when it failed (the stored terminal is
    /// dropped with the record). Null when nothing is recorded or no hop of that parent is open.
    /// </summary>
    public static HopChildTerminal? TakeExpectedChild(Guid parentInstanceId, Guid subInstanceId)
    {
        var scope = OpenScopeOf(parentInstanceId);
        if (scope is null)
        {
            return null;
        }

        lock (scope.ExpectedChildren)
        {
            return scope.ExpectedChildren.Remove(subInstanceId, out var expected) ? expected.Terminal : null;
        }
    }

    private static HopScope? OpenScopeOf(Guid instanceId)
        => Current.Value is { IsOpen: true } scope && scope.Instance.Id == instanceId ? scope : null;

    private sealed class HopScope(Instance instance)
    {
        public Instance Instance { get; } = instance;

        public volatile bool IsOpen = true;

        public Dictionary<Guid, ExpectedChild> ExpectedChildren { get; } = new();
    }

    private sealed class ExpectedChild
    {
        public HopChildTerminal? Terminal { get; set; }
    }

    private sealed class Restore(HopScope scope, HopScope? previous) : IDisposable
    {
        public void Dispose()
        {
            scope.IsOpen = false;
            Current.Value = previous;
        }
    }
}

/// <summary>
/// The terminal of a SubProcess child that finished while the running hop that started it was still open: what the
/// terminal receiver would have written on the correlation (outcome, the child's terminal state, the time).
/// </summary>
/// <param name="Outcome">Completed, Faulted or Canceled.</param>
/// <param name="State">The child's terminal state key.</param>
/// <param name="At">When the child reached it.</param>
public sealed record HopChildTerminal(SubItemTerminalOutcome Outcome, string State, DateTime At);

/// <summary>
/// What <see cref="HopDataView.TryRecordChildTerminal"/> did with a child terminal.
/// </summary>
public enum HopChildTerminalRecording
{
    /// <summary>Not a child the running hop is starting: take the database path.</summary>
    NotExpected = 0,

    /// <summary>Stored on the record; the hop's correlation is created closed.</summary>
    Recorded = 1,

    /// <summary>The same outcome was already stored: nothing to do.</summary>
    Duplicate = 2,

    /// <summary>Another outcome was already stored; the first one stands.</summary>
    Conflict = 3
}
