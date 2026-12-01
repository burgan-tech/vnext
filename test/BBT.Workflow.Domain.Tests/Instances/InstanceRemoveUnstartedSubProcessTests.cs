using System;
using BBT.Workflow.Definitions;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Instances;

/// <summary>
/// vnext#1259 — <see cref="Instance.RemoveUnstartedSubProcess"/>: the aggregate side of withdrawing the record of a
/// SubProcess child whose start failed. Only an open SubProcess record goes; a closed one (its end is real) and a
/// blocking SubFlow's never do.
/// </summary>
public sealed class InstanceRemoveUnstartedSubProcessTests
{
    [Fact]
    public void AnOpenSubProcess_IsDropped()
    {
        var parent = NewParent();
        var keep = Add(parent, SubFlowType.SubProcess);
        var drop = Add(parent, SubFlowType.SubProcess);

        parent.RemoveUnstartedSubProcess(drop.Id).ShouldBeTrue();

        parent.ChildCorrelations.ShouldHaveSingleItem().ShouldBeSameAs(keep);
        parent.ActiveCorrelations.ShouldHaveSingleItem().ShouldBeSameAs(keep);
    }

    [Fact]
    public void AClosedSubProcess_IsKept()
    {
        var parent = NewParent();
        var closed = Add(parent, SubFlowType.SubProcess);
        parent.CompleteCorrelation(closed.SubFlowInstanceId, SubItemTerminalOutcome.Completed).ShouldNotBeNull();

        parent.RemoveUnstartedSubProcess(closed.Id).ShouldBeFalse();

        parent.ChildCorrelations.ShouldHaveSingleItem().ShouldBeSameAs(closed);
    }

    [Fact]
    public void ABlockingSubFlow_IsKept()
    {
        var parent = NewParent();
        var subFlow = Add(parent, SubFlowType.SubFlow);

        parent.RemoveUnstartedSubProcess(subFlow.Id).ShouldBeFalse();

        parent.ChildCorrelations.ShouldHaveSingleItem().ShouldBeSameAs(subFlow);
    }

    [Fact]
    public void AnUnknownId_ChangesNothing()
    {
        var parent = NewParent();
        Add(parent, SubFlowType.SubProcess);

        parent.RemoveUnstartedSubProcess(Guid.NewGuid()).ShouldBeFalse();

        parent.ChildCorrelations.Count.ShouldBe(1);
    }

    private static Instance NewParent()
    {
        var parent = Instance.Create(Guid.NewGuid(), "parent-flow", "1.0", "parent-key");
        parent.ChangeState(State.Create("spawning", StateType.Intermediate, StateSubType.None, "Patch"));
        return parent;
    }

    private static InstanceCorrelation Add(Instance parent, SubFlowType type)
    {
        var correlation = InstanceCorrelation.Create(
            Guid.NewGuid(), parent.Id, parent.GetCurrentState, Guid.NewGuid(), type.Code, "core", "doc", "1.0");
        parent.AddCorrelation(correlation);
        return correlation;
    }
}
