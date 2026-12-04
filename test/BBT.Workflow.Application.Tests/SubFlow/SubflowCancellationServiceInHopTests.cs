using System;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Events;
using BBT.Aether.Uow;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.Services;
using BBT.Workflow.Instances;
using BBT.Workflow.SubFlow;
using BBT.Workflow.SubFlow.PendingCorrelation;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.SubFlow;

/// <summary>
/// Single-commit hop, Phase 5B item 7: the cancellation receiver stores the terminal of a SubProcess child the parent's
/// running hop is starting, and takes the durable database path for every other correlation.
/// </summary>
public sealed class SubflowCancellationServiceInHopTests
{
    private readonly IUnitOfWorkManager _uowManager = Substitute.For<IUnitOfWorkManager>();
    private readonly IInstanceRepository _repository = Substitute.For<IInstanceRepository>();
    private readonly ITransitionLockScopeFactory _locks = Substitute.For<ITransitionLockScopeFactory>();
    private readonly ISubItemTerminalGuard _guard = Substitute.For<ISubItemTerminalGuard>();
    private readonly IPendingSubItemCorrelationStore _pending = Substitute.For<IPendingSubItemCorrelationStore>();

    [Fact]
    public async Task ChildTheRunningHopIsStarting_IsStoredOnTheHop_AndTouchesNoDatabase()
    {
        var parent = Instance.Create(Guid.NewGuid(), "parent-flow", "1.0.0", "parent-key");
        var subInstanceId = Guid.NewGuid();
        var input = Input(parent.Id, subInstanceId);

        using (HopDataView.Enter(parent))
        {
            HopDataView.ExpectChild(parent.Id, subInstanceId).ShouldBeTrue();

            await CreateService().CancellationAsync(input);

            HopDataView.TakeExpectedChild(parent.Id, subInstanceId)
                .ShouldBe(new HopChildTerminal(SubItemTerminalOutcome.Canceled, "child-canceled", input.CanceledAt));
        }

        _guard.ReceivedCalls().ShouldBeEmpty();
        _locks.ReceivedCalls().ShouldBeEmpty();
        _repository.ReceivedCalls().ShouldBeEmpty();
        _uowManager.ReceivedCalls().ShouldBeEmpty();
    }

    [Fact]
    public async Task ParentMidAnotherHop_WithTheCorrelationLoadedFromTheDatabase_TakesTheDatabasePath()
    {
        var parent = Instance.Create(Guid.NewGuid(), "parent-flow", "1.0.0", "parent-key");
        var subInstanceId = Guid.NewGuid();
        parent.AddCorrelation(InstanceCorrelation.Create(
            Guid.NewGuid(), parent.Id, "launching", subInstanceId, SubFlowType.SubProcess.Code,
            "bank", "child-flow", "1.0.0"));
        _guard.ProbeAsync(parent.Id, subInstanceId, SubItemTerminalOutcome.Canceled, Arg.Any<CancellationToken>())
            .Returns(SubItemTerminalProbe.AlreadySettled);

        using (HopDataView.Enter(parent))
        {
            await CreateService().CancellationAsync(Input(parent.Id, subInstanceId));
        }

        await _guard.Received(1).ProbeAsync(
            parent.Id, subInstanceId, SubItemTerminalOutcome.Canceled, Arg.Any<CancellationToken>());
        parent.FindCorrelationBySubInstanceId(subInstanceId)!.IsCompleted.ShouldBeFalse();
    }

    private SubflowCancellationService CreateService() => new(
        _uowManager,
        Substitute.For<IComponentCacheStore>(),
        _repository,
        Substitute.For<IWorkflowExecutionService>(),
        _locks,
        _guard,
        Substitute.For<IDistributedEventBus>(),
        Options.Create(new WorkflowExecutionOptions()),
        _pending,
        NullLogger<SubflowCancellationService>.Instance);

    private static SubItemCanceledInput Input(Guid parentId, Guid subInstanceId) => new()
    {
        InstanceId = parentId,
        SubInstanceId = subInstanceId,
        Domain = "bank",
        Flow = "parent-flow",
        Version = "1.0.0",
        CanceledState = "child-canceled",
        CanceledAt = DateTime.UtcNow.AddSeconds(-2)
    };
}
