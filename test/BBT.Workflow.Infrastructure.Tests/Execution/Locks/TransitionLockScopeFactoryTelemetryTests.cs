using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.DistributedLock;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Infrastructure.Execution.Locks;
using BBT.Workflow.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Infrastructure.Tests.Execution.Locks;

/// <summary>
/// Pins the attempt count on the chain lock's <c>Lock.Acquire</c> span: with the lock key it is what tells a
/// contended per-sub-item acquire (and a retry exhaustion) from a first-try one in the trace.
/// </summary>
public sealed class TransitionLockScopeFactoryTelemetryTests : IDisposable
{
    private readonly ActivityListener _listener;
    private readonly List<Activity> _stopped = [];
    private readonly string _key = $"vnext:test:flow:{Guid.NewGuid()}:sub:{Guid.NewGuid():N}";

    public TransitionLockScopeFactoryTelemetryTests()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == TelemetryConstants.ActivitySources.Pipeline,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => { lock (_stopped) _stopped.Add(a); }
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public void Dispose() => _listener.Dispose();

    [Theory]
    [InlineData(1, true)]
    [InlineData(3, true)]
    [InlineData(3, false)]
    public async Task AcquireAsync_TagsTheAttemptsItMade(int attempts, bool acquiredOnLast)
    {
        var locks = Substitute.For<IDistributedLockService>();
        var handle = Substitute.For<IDistributedLockHandle>();
        var answers = Enumerable.Repeat<IDistributedLockHandle?>(null, attempts - 1)
            .Append(acquiredOnLast ? handle : null)
            .ToArray();
        locks.TryAcquireLockAsync(_key, Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(answers[0], answers.Skip(1).ToArray());
        var factory = new TransitionLockScopeFactory(
            locks, Options.Create(new WorkflowExecutionOptions()), Substitute.For<ILogger<TransitionLockScopeFactory>>());

        await using var scope = await factory.AcquireAsync(
            _key, new LockAcquireWait(attempts, TimeSpan.FromMilliseconds(1)), CancellationToken.None);

        scope.IsAcquired.ShouldBe(acquiredOnLast);
        Activity span;
        lock (_stopped) span = _stopped.Single(a => a.OperationName == $"Lock.Acquire/{_key}");
        span.GetTagItem(TelemetryConstants.TagNames.LockAttempts).ShouldBe(attempts);
        span.GetTagItem(TelemetryConstants.TagNames.LockAcquired).ShouldBe(acquiredOnLast);
    }
}
