using System;
using System.Threading;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Domain.Tests.Instances;

/// <summary>
/// Single-commit hop, Phase 5B item 7: the running hop's record of the SubProcess children it is starting. Only those
/// children are answered, only while the hop's <see cref="HopDataView.Enter"/> scope is open.
/// </summary>
public sealed class HopDataViewExpectedChildTests
{
    private static readonly HopChildTerminal Done =
        new(SubItemTerminalOutcome.Completed, "done", new DateTime(2026, 12, 4, 9, 0, 0, DateTimeKind.Utc));

    private readonly Instance _parent = Instance.Create(Guid.NewGuid(), "parent-flow", "1.0.0", "parent-key");
    private readonly Guid _child = Guid.NewGuid();

    [Fact]
    public void Outside_a_hop_nothing_is_expected_or_recorded()
    {
        HopDataView.ExpectChild(_parent.Id, _child).ShouldBeFalse();
        HopDataView.TryRecordChildTerminal(_parent.Id, _child, Done).ShouldBe(HopChildTerminalRecording.NotExpected);
        HopDataView.TakeExpectedChild(_parent.Id, _child).ShouldBeNull();
    }

    [Fact]
    public void Another_instances_hop_does_not_answer_for_this_parent()
    {
        var other = Instance.Create(Guid.NewGuid(), "other-flow", "1.0.0", "other-key");
        using var _ = HopDataView.Enter(other);

        HopDataView.ExpectChild(_parent.Id, _child).ShouldBeFalse();
        HopDataView.TryRecordChildTerminal(_parent.Id, _child, Done).ShouldBe(HopChildTerminalRecording.NotExpected);
    }

    [Fact]
    public void Only_an_expected_child_is_recorded_and_the_first_outcome_stands()
    {
        using var _ = HopDataView.Enter(_parent);
        HopDataView.ExpectChild(_parent.Id, _child).ShouldBeTrue();

        HopDataView.TryRecordChildTerminal(_parent.Id, Guid.NewGuid(), Done).ShouldBe(HopChildTerminalRecording.NotExpected);
        HopDataView.TakeExpectedChild(_parent.Id, _child).ShouldBeNull(); // expected, nothing stored yet

        HopDataView.ExpectChild(_parent.Id, _child).ShouldBeTrue();
        HopDataView.TryRecordChildTerminal(_parent.Id, _child, Done).ShouldBe(HopChildTerminalRecording.Recorded);
        HopDataView.TryRecordChildTerminal(_parent.Id, _child, Done).ShouldBe(HopChildTerminalRecording.Duplicate);
        HopDataView.TryRecordChildTerminal(_parent.Id, _child, Done with { Outcome = SubItemTerminalOutcome.Faulted })
            .ShouldBe(HopChildTerminalRecording.Conflict);

        HopDataView.TakeExpectedChild(_parent.Id, _child).ShouldBe(Done);
        HopDataView.TakeExpectedChild(_parent.Id, _child).ShouldBeNull();
        HopDataView.TryRecordChildTerminal(_parent.Id, _child, Done).ShouldBe(HopChildTerminalRecording.NotExpected);
    }

    [Fact]
    public void A_correlation_on_the_hops_aggregate_is_not_an_expected_child()
    {
        _parent.AddCorrelation(InstanceCorrelation.Create(
            Guid.NewGuid(), _parent.Id, "s", _child, SubFlowType.SubProcess.Code, "core", "child", "1.0.0"));
        using var _ = HopDataView.Enter(_parent);

        HopDataView.TryRecordChildTerminal(_parent.Id, _child, Done).ShouldBe(HopChildTerminalRecording.NotExpected);
    }

    [Fact]
    public async Task A_flow_that_outlives_the_scope_is_answered_nothing()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(Instance? hop, HopChildTerminalRecording recording)> captured;
        using (HopDataView.Enter(_parent))
        {
            HopDataView.ExpectChild(_parent.Id, _child).ShouldBeTrue();
            // Captures the scope (AsyncLocal) and runs on after it is disposed.
            captured = Task.Run(async () =>
            {
                await release.Task;
                return (HopDataView.RunningHopOf(_parent.Id), HopDataView.TryRecordChildTerminal(_parent.Id, _child, Done));
            });
        }

        release.SetResult();
        var (hop, recording) = await captured;
        hop.ShouldBeNull();
        recording.ShouldBe(HopChildTerminalRecording.NotExpected);
    }

    [Fact]
    public void A_nested_scope_restores_the_outer_hop_and_its_records()
    {
        var child = Instance.Create(Guid.NewGuid(), "child-flow", "1.0.0", "child-key");
        using var _ = HopDataView.Enter(_parent);
        HopDataView.ExpectChild(_parent.Id, _child).ShouldBeTrue();

        using (HopDataView.Enter(child))
        {
            // The child's own hop: the parent is not answered from inside it.
            HopDataView.TryRecordChildTerminal(_parent.Id, _child, Done).ShouldBe(HopChildTerminalRecording.NotExpected);
        }

        // The child's relay runs after its hop: the parent's hop answers again.
        HopDataView.TryRecordChildTerminal(_parent.Id, _child, Done).ShouldBe(HopChildTerminalRecording.Recorded);
    }
}
