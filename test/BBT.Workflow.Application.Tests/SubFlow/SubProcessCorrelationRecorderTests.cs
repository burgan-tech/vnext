using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances;
using BBT.Workflow.SubFlow;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.SubFlow;

/// <summary>
/// vnext#1259 — <see cref="SubProcessCorrelationRecorder"/>: the parent's record of a SubProcess child, written before
/// the child is started, pinned after a start that succeeded, withdrawn after one that failed (kept when an end already
/// closed it). Every write serializes on the parent's shared <see cref="InstanceWriteGate"/>: fan-out items launching
/// children off one parent share one database context.
/// </summary>
public sealed class SubProcessCorrelationRecorderTests
{
    private readonly IInstanceRepository _instances = Substitute.For<IInstanceRepository>();
    private readonly IInstanceCorrelationRepository _correlations = Substitute.For<IInstanceCorrelationRepository>();
    private readonly ILogger<SubProcessCorrelationRecorder> _logger = Substitute.For<ILogger<SubProcessCorrelationRecorder>>();
    private readonly Instance _parent;

    public SubProcessCorrelationRecorderTests()
    {
        _parent = NewParent(Guid.NewGuid());
        _instances.FindWithAllCorrelationsAsync(_parent.Id, Arg.Any<CancellationToken>()).Returns(_parent);
        _instances.UpdateAsync(Arg.Any<Instance>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Instance>());
        _logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        // The real repository also detaches the tracked copy; the aggregate side is what these tests can see.
        _correlations.ForgetUnstartedSubProcessAsync(Arg.Any<Instance>(), Arg.Any<Guid>())
            .Returns(call =>
            {
                call.Arg<Instance>().RemoveUnstartedSubProcess(call.Arg<Guid>());
                return Task.CompletedTask;
            });
    }

    private SubProcessCorrelationRecorder Recorder => new(_instances, _correlations, _logger);

    // ── record ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Record_AddsTheChildToTheTrackedParent_AndSavesAtOnce()
    {
        var correlation = NewCorrelation(_parent);

        var result = await Recorder.RecordAsync(correlation);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.Parent.ShouldBeSameAs(_parent);
        result.Value.Correlation.ShouldBeSameAs(correlation);
        _parent.ChildCorrelations.ShouldHaveSingleItem().ShouldBeSameAs(correlation);
        await _instances.Received(1).UpdateAsync(_parent, true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Record_ASaveThatFails_TakesTheRecordBack_AndFails()
    {
        // No child is started after a failed record, and the hop's next save must not write it either.
        _instances.UpdateAsync(Arg.Any<Instance>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("database down"));
        var correlation = NewCorrelation(_parent);

        var result = await Recorder.RecordAsync(correlation);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.TriggerSubProcessExecutionFailed);
        result.Error.Message.ShouldContain("database down");
        _parent.ChildCorrelations.ShouldBeEmpty();
        await _correlations.Received(1).TryDeleteOpenSubProcessAsync(correlation.Id, CancellationToken.None);
        await _correlations.Received(1).ForgetUnstartedSubProcessAsync(_parent, correlation.Id);
    }

    [Fact]
    public async Task Record_ATakeBackWhoseDeleteAlsoFails_StillForgetsThePendingRecord()
    {
        // A broken connection fails the save and then the delete: the pending insert must still leave the shared context
        // and the parent, or the hop's next save writes a child that was never started.
        _instances.UpdateAsync(Arg.Any<Instance>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("database down"));
        _correlations.TryDeleteOpenSubProcessAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("still down"));
        var correlation = NewCorrelation(_parent);

        var result = await Recorder.RecordAsync(correlation);

        result.IsSuccess.ShouldBeFalse();
        _parent.ChildCorrelations.ShouldBeEmpty();
        await _correlations.Received(1).ForgetUnstartedSubProcessAsync(_parent, correlation.Id);
        AssertLogged(10293, LogLevel.Error);
    }

    [Fact]
    public async Task Record_AnUnknownParent_Fails_AndWritesNothing()
    {
        var stranger = NewParent(Guid.NewGuid());
        var correlation = NewCorrelation(stranger);

        var result = await Recorder.RecordAsync(correlation);

        result.IsSuccess.ShouldBeFalse();
        await _instances.DidNotReceiveWithAnyArgs().UpdateAsync(default!, default, default);
        await _correlations.DidNotReceiveWithAnyArgs().TryDeleteOpenSubProcessAsync(default, default);
    }

    // ── pin ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Pin_AResolvedVersion_PinsTheTrackedCopy_AndTheRowInOneColumn()
    {
        var record = await RecordAsync();
        _correlations.TryPinSubFlowVersionAsync(record.Correlation.Id, "1.0.3", Arg.Any<CancellationToken>()).Returns(true);

        await Recorder.PinVersionAsync(record, "1.0.3");

        record.Correlation.SubFlowVersion.ShouldBe("1.0.3");
        await _correlations.Received(1).TryPinSubFlowVersionAsync(record.Correlation.Id, "1.0.3", Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1.0")]
    public async Task Pin_NoVersion_OrTheAuthoredOne_WritesNothing(string? resolved)
    {
        var record = await RecordAsync();

        await Recorder.PinVersionAsync(record, resolved);

        record.Correlation.SubFlowVersion.ShouldBe("1.0");
        await _correlations.DidNotReceiveWithAnyArgs().TryPinSubFlowVersionAsync(default, default!, default);
    }

    [Fact]
    public async Task Pin_ThatFails_IsLogged_NeverThrown()
    {
        // The child already started: a failed pin must never fail the start.
        var record = await RecordAsync();
        _correlations.TryPinSubFlowVersionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("database down"));

        await Should.NotThrowAsync(() => Recorder.PinVersionAsync(record, "1.0.3"));

        AssertLogged(LogEventIdOf(nameof(BBT.Workflow.Logging.WorkflowLogs.SubFlowVersionPinFailed)), LogLevel.Warning, LogLevel.Error);
    }

    [Fact]
    public async Task Pin_ThatUpdatesNoRow_IsLogged()
    {
        var record = await RecordAsync();
        _correlations.TryPinSubFlowVersionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(false);

        await Recorder.PinVersionAsync(record, "1.0.3");

        AssertLogged(LogEventIdOf(nameof(BBT.Workflow.Logging.WorkflowLogs.SubFlowVersionPinFailed)), LogLevel.Warning, LogLevel.Error);
    }

    // ── withdraw ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Withdraw_AnOpenRecord_DeletesIt_AndDropsItFromTheParent()
    {
        var record = await RecordAsync();
        _correlations.TryDeleteOpenSubProcessAsync(record.Correlation.Id, CancellationToken.None).Returns(true);

        var outcome = await Recorder.WithdrawAsync(record);

        outcome.ShouldBe(SubProcessCorrelationWithdrawal.Withdrawn);
        _parent.ChildCorrelations.ShouldBeEmpty();
        await _correlations.Received(1).ForgetUnstartedSubProcessAsync(_parent, record.Correlation.Id);
        AssertLogged(10291, LogLevel.Information);
    }

    [Fact]
    public async Task Withdraw_ARecordAnEndAlreadyClosed_KeepsIt()
    {
        // A start whose answer was lost although the child ran (and ended): the end is real, the record stays.
        var record = await RecordAsync();
        _correlations.TryDeleteOpenSubProcessAsync(record.Correlation.Id, CancellationToken.None).Returns(false);

        var outcome = await Recorder.WithdrawAsync(record);

        outcome.ShouldBe(SubProcessCorrelationWithdrawal.KeptClosed);
        _parent.ChildCorrelations.ShouldHaveSingleItem().ShouldBeSameAs(record.Correlation);
        await _correlations.DidNotReceiveWithAnyArgs().ForgetUnstartedSubProcessAsync(default!, default);
        AssertLogged(10292, LogLevel.Warning);
    }

    [Fact]
    public async Task Withdraw_ThatFails_IsLogged_NeverThrown()
    {
        var record = await RecordAsync();
        _correlations.TryDeleteOpenSubProcessAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("database down"));

        var outcome = await Recorder.WithdrawAsync(record);

        outcome.ShouldBe(SubProcessCorrelationWithdrawal.Failed);
        _parent.ChildCorrelations.ShouldHaveSingleItem();
        // Whether the row went is unknown: the tracked copy stays Unchanged on the parent and is never written.
        await _correlations.DidNotReceiveWithAnyArgs().ForgetUnstartedSubProcessAsync(default!, default);
        AssertLogged(10293, LogLevel.Error);
    }

    // ── the shared write gate ─────────────────────────────────────────────

    [Fact]
    public async Task Record_ConcurrentRecordsOnOneParent_AreSerialized_AndAllLand()
    {
        var tracker = new ReentrancyTracker();
        TrackRecords(tracker);

        var results = await Task.WhenAll(
            Recorder.RecordAsync(NewCorrelation(_parent)),
            Recorder.RecordAsync(NewCorrelation(_parent)),
            Recorder.RecordAsync(NewCorrelation(_parent)));

        results.ShouldAllBe(r => r.IsSuccess);
        tracker.MaxConcurrent.ShouldBe(1, "records on one parent must serialize on the shared per-instance gate");
        _parent.ChildCorrelations.Count.ShouldBe(3);
    }

    [Fact]
    public async Task Record_DoesNotOverlapAnotherHolderOfTheSharedGate()
    {
        // The SAME gate the instance-data write path takes: two separate striped arrays would let them overlap. The read
        // records whether the other holder had released when it ran — a broken gate is caught whenever the record runs,
        // not only when it happens to run within a time window.
        var released = false;
        var enteredWhileHeld = false;
        _instances.FindWithAllCorrelationsAsync(_parent.Id, Arg.Any<CancellationToken>()).Returns(_ =>
        {
            enteredWhileHeld |= !Volatile.Read(ref released);
            return _parent;
        });

        Task<BBT.Aether.Results.Result<SubProcessCorrelationRecord>> record;
        using (await InstanceWriteGate.AcquireAsync(_parent.Id))
        {
            record = Task.Run(() => Recorder.RecordAsync(NewCorrelation(_parent)));
            await Task.Delay(200); // gives a broken gate every chance to let the record in
            record.IsCompleted.ShouldBeFalse();
            Volatile.Write(ref released, true);
        }

        (await record).IsSuccess.ShouldBeTrue();
        enteredWhileHeld.ShouldBeFalse("the record read the parent while another writer held the gate");
    }

    [Fact]
    public async Task PinAndWithdraw_WaitForAnotherHolderOfTheSharedGate()
    {
        var pinRecord = await RecordAsync();
        var withdrawRecord = await RecordAsync();
        var released = false;
        var wroteWhileHeld = false;
        _correlations.TryPinSubFlowVersionAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            wroteWhileHeld |= !Volatile.Read(ref released);
            return true;
        });
        _correlations.TryDeleteOpenSubProcessAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            wroteWhileHeld |= !Volatile.Read(ref released);
            return true;
        });

        Task pin;
        Task<SubProcessCorrelationWithdrawal> withdraw;
        using (await InstanceWriteGate.AcquireAsync(_parent.Id))
        {
            pin = Task.Run(() => Recorder.PinVersionAsync(pinRecord, "1.0.3"));
            withdraw = Task.Run(() => Recorder.WithdrawAsync(withdrawRecord));
            await Task.Delay(200); // gives a broken gate every chance to let them in
            pin.IsCompleted.ShouldBeFalse();
            withdraw.IsCompleted.ShouldBeFalse();
            Volatile.Write(ref released, true);
        }

        await pin;
        (await withdraw).ShouldBe(SubProcessCorrelationWithdrawal.Withdrawn);
        wroteWhileHeld.ShouldBeFalse("a pin or withdraw wrote while another writer held the gate");
    }

    [Fact]
    public async Task Record_ParentsOnDifferentStripes_RunConcurrently()
    {
        // Striping must not degenerate into a global lock.
        var (firstId, secondId) = GuidsOnDifferentStripes();
        var first = NewParent(firstId);
        var second = NewParent(secondId);
        var firstInside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondInside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _instances.FindWithAllCorrelationsAsync(firstId, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            firstInside.TrySetResult();
            await secondInside.Task;
            return first;
        });
        _instances.FindWithAllCorrelationsAsync(secondId, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            secondInside.TrySetResult();
            await firstInside.Task;
            return second;
        });

        var both = Task.WhenAll(Recorder.RecordAsync(NewCorrelation(first)), Recorder.RecordAsync(NewCorrelation(second)));

        (await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(5)))).ShouldBe(both);
    }

    // ── plumbing ──────────────────────────────────────────────────────────

    private async Task<SubProcessCorrelationRecord> RecordAsync()
    {
        var result = await Recorder.RecordAsync(NewCorrelation(_parent));
        result.IsSuccess.ShouldBeTrue();
        return result.Value!;
    }

    private void TrackRecords(ReentrancyTracker tracker)
    {
        _instances.FindWithAllCorrelationsAsync(_parent.Id, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            tracker.Enter();
            await Task.Delay(60); // a real read hits the database: this makes an unguarded overlap observable
            return _parent;
        });
        _instances.UpdateAsync(Arg.Any<Instance>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await Task.Delay(20);
            tracker.Exit();
            return call.Arg<Instance>();
        });
    }

    private static Instance NewParent(Guid id)
    {
        var parent = Instance.Create(id, "parent-flow", "1.0", "parent-key");
        parent.ChangeState(State.Create("spawning", StateType.Intermediate, StateSubType.None, "Patch"));
        return parent;
    }

    private static InstanceCorrelation NewCorrelation(Instance parent) => InstanceCorrelation.Create(
        Guid.NewGuid(), parent.Id, parent.GetCurrentState, Guid.NewGuid(), SubFlowType.SubProcess.Code, "core", "doc", "1.0");

    private static (Guid First, Guid Second) GuidsOnDifferentStripes()
    {
        var first = Guid.NewGuid();
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            var candidate = Guid.NewGuid();
            if (InstanceWriteGate.StripeIndexOf(candidate) != InstanceWriteGate.StripeIndexOf(first))
                return (first, candidate);
        }

        throw new InvalidOperationException("Could not find two Guids on different stripes.");
    }

    private static int LogEventIdOf(string method) =>
        typeof(BBT.Workflow.Logging.WorkflowLogs).GetMethod(method)!
            .GetCustomAttributes(typeof(LoggerMessageAttribute), false)
            .Cast<LoggerMessageAttribute>().Single().EventId;

    private void AssertLogged(int eventId, params LogLevel[] levels) =>
        _logger.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(c => c.GetArguments())
            .ShouldContain(args => levels.Contains((LogLevel)args[0]!) && ((EventId)args[1]!).Id == eventId,
                $"expected log event {eventId}");

    /// <summary>Counts how many callers are inside the read-modify-write at once.</summary>
    private sealed class ReentrancyTracker
    {
        private int _active;
        private int _max;
        private int _everEntered;

        public int MaxConcurrent => Volatile.Read(ref _max);

        public bool EverEntered => Volatile.Read(ref _everEntered) == 1;

        public void Enter()
        {
            Volatile.Write(ref _everEntered, 1);
            var current = Interlocked.Increment(ref _active);
            int observed;
            while (current > (observed = Volatile.Read(ref _max)))
            {
                if (Interlocked.CompareExchange(ref _max, current, observed) == observed)
                    break;
            }
        }

        public void Exit() => Interlocked.Decrement(ref _active);
    }
}
