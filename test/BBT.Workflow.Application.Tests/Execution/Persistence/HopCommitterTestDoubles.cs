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
    /// does inside its flush transaction — so settlement behaviour stays observable.
    /// </summary>
    public static IHopCommitter RunningRestWrites()
    {
        var committer = Substitute.For<IHopCommitter>();
        committer
            .CommitAtRestAsync(Arg.Any<Instance>(), Arg.Any<Definitions.Workflow>(), Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>()));
        return committer;
    }
}
