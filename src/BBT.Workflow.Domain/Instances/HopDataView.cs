namespace BBT.Workflow.Instances;

/// <summary>
/// The running transition hop's own view of its instance's data, for code that reaches the instance by id from
/// inside the hop — a script's <c>GetFileAsync</c> on its own instance — rather than through the hop's aggregate.
/// A hop writes its data only at its flush, so the database still holds the pre-hop version while the hop runs; such
/// a reader must see what the hop's scripts and rules see: the hop's pending (merged, not yet written) data.
/// </summary>
/// <remarks>
/// Ambient (<see cref="AsyncLocal{T}"/>): it flows into the hop's parallel task branches, which run in DI scopes of
/// their own, and never into another request. Only the hop's own instance is answered, and only while it has pending
/// data — otherwise the database is the authority, as for every other request.
/// </remarks>
public static class HopDataView
{
    private static readonly AsyncLocal<Instance?> Current = new();

    /// <summary>
    /// Makes <paramref name="instance"/> the running hop's instance until the returned handle is disposed, which
    /// restores the previous one.
    /// </summary>
    public static IDisposable Enter(Instance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var previous = Current.Value;
        Current.Value = instance;
        return new Restore(previous);
    }

    /// <summary>
    /// The pending latest data of the running hop's instance when <paramref name="instanceId"/> is that instance and
    /// the hop changed its data; null otherwise (read the database).
    /// </summary>
    public static InstanceData? PendingLatestOf(Guid instanceId)
        => Current.Value is { } instance && instance.Id == instanceId ? instance.DataBuffer?.PendingRow : null;

    /// <summary>
    /// The running hop's aggregate when <paramref name="instanceId"/> is the hop's own instance; null outside a hop
    /// (a function or extension task list) or for another instance. A change made on it is written by the hop's flush,
    /// with the hop — never earlier, never by a discarded hop.
    /// </summary>
    public static Instance? RunningHopOf(Guid instanceId)
        => Current.Value is { } instance && instance.Id == instanceId ? instance : null;

    private sealed class Restore(Instance? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
