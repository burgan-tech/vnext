using System;
using System.Threading;
using System.Threading.Tasks;
using BBT.Workflow.Instances;
using NSubstitute;

namespace BBT.Workflow.Execution.Persistence;

/// <summary>Test doubles for <see cref="IHopCommitter"/>.</summary>
internal static class HopCommitterTestDoubles
{
    /// <summary>
    /// A committer that writes nothing but runs the rest-point writes it is handed — as the real one
    /// does inside its flush transaction — so settlement behaviour stays observable. A discard hands back what the
    /// failed hop left (as the real one does) and a fault write runs the fault it is handed and returns its instance,
    /// so the fault path stays observable too.
    /// </summary>
    public static IHopCommitter RunningRestWrites()
    {
        var committer = Substitute.For<IHopCommitter>();
        committer
            .CommitAtRestAsync(Arg.Any<Instance>(), Arg.Any<Definitions.Workflow>(), Arg.Any<BusyRelease?>(), Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>()));
        committer
            .DiscardAsync(Arg.Any<Instance>(), Arg.Any<InstanceTransition?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var instance = call.Arg<Instance>();
                var discarded = new DiscardedHop(
                    call.Arg<InstanceTransition?>(),
                    instance.TaskJournal?.Pending ?? [],
                    instance.TaskJournal?.ReplacesRowsOf,
                    [.. instance.GetPendingIncidents()]);
                instance.DiscardHop();
                return discarded;
            });
        committer
            .CommitFaultAsync(Arg.Any<Instance>(), Arg.Any<DiscardedHop>(), Arg.Any<Definitions.Workflow>(),
                Arg.Any<Func<CancellationToken, Task<Instance>>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task<Instance>>>()(call.Arg<CancellationToken>()));
        return committer;
    }
}
