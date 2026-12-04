namespace BBT.Workflow.Instances;

/// <summary>
/// The guarded Busy → Active release a resting hop decided on, handed to the hop's flush so the CAS can travel in a
/// round trip the flush makes anyway (the data write's lock prologue). The flush sets <see cref="Released"/>; the
/// settlement then reads it instead of sending the CAS itself.
/// </summary>
public sealed class BusyRelease
{
    private BusyRelease(InstanceStatus? effectiveStatus) => EffectiveStatus = effectiveStatus;

    /// <summary>
    /// The client-visible status written in the same statement: Active when the row owns it (no active SubFlow below
    /// it), otherwise null and left alone — exactly as <see cref="IInstanceRepository.TryReleaseBusyAsync(Instance,CancellationToken)"/>.
    /// </summary>
    public InstanceStatus? EffectiveStatus { get; }

    /// <summary>Whether the CAS matched; null until the flush has sent it.</summary>
    public bool? Released { get; private set; }

    /// <summary>The release of <paramref name="instance"/>, as its aggregate stands now.</summary>
    public static BusyRelease For(Instance instance) =>
        new(instance.HasActiveSubFlow ? null : InstanceStatus.Active);

    /// <summary>Records the CAS outcome. Called once, by the writer that sent it.</summary>
    public void Complete(bool released)
    {
        if (Released is not null)
            throw new InvalidOperationException("The Busy release was already sent.");

        Released = released;
    }
}
