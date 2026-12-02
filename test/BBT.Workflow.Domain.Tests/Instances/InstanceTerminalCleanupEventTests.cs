using System;
using System.Collections.Generic;
using System.Linq;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances.Events;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Instances;

/// <summary>
/// Pins the opt-out of the terminal cleanup events: <c>publishCleanup: false</c> suppresses only
/// <see cref="InstanceCompletedCleanupEvent"/> / <see cref="InstanceFaultedCleanupEvent"/>; every
/// parent/child event a terminal instance raises is unaffected, and the default still raises the cleanup.
/// </summary>
public class InstanceTerminalCleanupEventTests : DomainTestBase<DomainEntryPoint>
{
    private static Instance NewSubFlowChild()
    {
        var instance = InstanceFactory.CreateDefault();
        instance.ExtraProperties[DomainConsts.MetaDataKeys.FlowType] = WorkflowType.SubFlow.Code;
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Id] = Guid.NewGuid().ToString();
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Domain] = "test-domain";
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Flow] = "parent-flow";
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Version] = "1.0.0";
        return instance;
    }

    private static List<object> Events(Instance instance) =>
        instance.GetDomainEvents().Select(e => (object)e.Event).ToList();

    [Fact]
    public void Complete_by_default_raises_the_cleanup_event()
    {
        var instance = InstanceFactory.CreateDefault();

        instance.Complete("test-domain");

        Events(instance).OfType<InstanceCompletedCleanupEvent>().ShouldHaveSingleItem();
    }

    [Fact]
    public void Complete_without_cleanup_raises_no_cleanup_event_but_still_completes()
    {
        var instance = InstanceFactory.CreateDefault();

        instance.Complete("test-domain", publishCleanup: false);

        instance.Status.ShouldBe(InstanceStatus.Completed);
        instance.CompletedAt.ShouldNotBeNull();
        Events(instance).OfType<InstanceCompletedCleanupEvent>().ShouldBeEmpty();
    }

    [Fact]
    public void Complete_without_cleanup_still_tells_the_parent()
    {
        var instance = NewSubFlowChild();

        instance.Complete("child-domain", publishCleanup: false);

        var events = Events(instance);
        events.OfType<InstanceCompletedCleanupEvent>().ShouldBeEmpty();
        events.OfType<InstanceSubCompletedEvent>().ShouldHaveSingleItem();
    }

    [Fact]
    public void Fault_by_default_raises_the_cleanup_event_stamped_with_the_fault()
    {
        var instance = InstanceFactory.CreateDefault();

        instance.Fault("test-domain");

        var cleanup = Events(instance).OfType<InstanceFaultedCleanupEvent>().ShouldHaveSingleItem();
        cleanup.FaultedAt.ShouldBe(instance.CompletedAt!.Value);
    }

    [Fact]
    public void Fault_without_cleanup_raises_no_cleanup_event_but_still_tells_the_parent()
    {
        var instance = NewSubFlowChild();

        instance.Fault("child-domain", publishCleanup: false);

        instance.Status.ShouldBe(InstanceStatus.Faulted);
        var events = Events(instance);
        events.OfType<InstanceFaultedCleanupEvent>().ShouldBeEmpty();
        events.OfType<InstanceSubFaultedEvent>().ShouldHaveSingleItem();
    }
}
