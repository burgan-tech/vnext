using BBT.Aether.Events;

namespace BBT.Workflow.Execution.PostCommit.Relay;

/// <summary>
/// The events a stage's fault path raised — <c>TransitionPipeline</c> faults a failing hop's instance in a unit of work of
/// its own, outside the stage's commit — held for <see cref="Services.TransitionRunner"/> to relay when the stage ends:
/// after the stage's commit, like the stage's own terminal events, or at once when the stage fails or throws (no commit
/// follows). Without it a sub-item's fault travelled the outbox alone and never crossed a domain boundary (vnext#1259,
/// council amendment A-5). Scoped: one per stage scope, written and drained on that stage's flow.
/// </summary>
public interface IStageFaultRelayBuffer
{
    /// <summary>Holds <paramref name="events"/> (already committed to the outbox) for the stage's relay.</summary>
    void Add(IEnumerable<DomainEventEnvelope> events);

    /// <summary>Takes every held event and empties the buffer.</summary>
    IReadOnlyList<DomainEventEnvelope> Drain();
}

/// <inheritdoc />
public sealed class StageFaultRelayBuffer : IStageFaultRelayBuffer
{
    private readonly List<DomainEventEnvelope> _events = [];

    /// <inheritdoc />
    public void Add(IEnumerable<DomainEventEnvelope> events) => _events.AddRange(events);

    /// <inheritdoc />
    public IReadOnlyList<DomainEventEnvelope> Drain()
    {
        var drained = _events.ToArray();
        _events.Clear();
        return drained;
    }
}
