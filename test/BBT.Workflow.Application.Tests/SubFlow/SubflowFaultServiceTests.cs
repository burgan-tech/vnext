using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Events;
using BBT.Aether.Results;
using BBT.Aether.Uow;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.ExceptionHandling;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.ErrorHandling;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.Services;
using BBT.Workflow.Instances;
using BBT.Workflow.Instances.Events;
using BBT.Workflow.Logging;
using BBT.Workflow.Shared;
using BBT.Workflow.SubFlow;
using BBT.Workflow.SubFlow.Headers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.SubFlow;

public sealed class SubflowFaultServiceTests
{
    private readonly Mock<IUnitOfWorkManager> _uowManager = new();
    private readonly Mock<IUnitOfWork> _uow = new();
    private readonly Mock<IComponentCacheStore> _componentCacheStore = new();
    private readonly Mock<IInstanceRepository> _instanceRepository = new();
    private readonly Mock<IWorkflowExecutionService> _workflowExecutionService = new();
    private readonly Mock<ISubflowOutputMappingService> _outputMappingService = new();
    private readonly Mock<ITransitionLockScopeFactory> _lockScopeFactory = new();
    private readonly Mock<ISubItemTerminalGuard> _terminalGuard = new();
    private readonly Mock<ITransitionLockScope> _lockScope = new();
    private readonly Mock<IDistributedEventBus> _eventBus = new();
    private readonly Mock<ILogger<SubflowFaultService>> _logger = new();
    private readonly Mock<ISubProcessParentWakeService> _subProcessWake = new();

    public SubflowFaultServiceTests()
    {
        _uow.Setup(u => u.CommitAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _eventBus
            .Setup(x => x.PublishAsync(
                It.IsAny<InstanceSubFaultedEvent>(),
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _uow.Setup(u => u.DisposeAsync())
            .Returns(ValueTask.CompletedTask);

        _uowManager
            .Setup(m => m.Begin(It.IsAny<UnitOfWorkOptions>()))
            .Returns(_uow.Object);

        _outputMappingService
            .Setup(x => x.ApplyAsync(
                It.IsAny<Instance>(),
                It.IsAny<Definitions.Workflow>(),
                It.IsAny<string>(),
                It.IsAny<JsonElement?>(), It.IsAny<SubflowSettlement>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.Ok());
        _lockScope.SetupGet(x => x.IsAcquired).Returns(true);
        _lockScope.Setup(x => x.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _lockScopeFactory
            .Setup(x => x.AcquireAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_lockScope.Object);
        _lockScopeFactory
            .Setup(x => x.AcquireAsync(
                It.IsAny<string>(), It.IsAny<LockAcquireWait>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_lockScope.Object);
        // Default: the pre-lock probe finds nothing terminal, so every test exercises the
        // authoritative locked path unless it explicitly overrides this.
        _terminalGuard
            .Setup(x => x.ProbeAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(),
                It.IsAny<SubItemTerminalOutcome>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SubItemTerminalProbe.Proceed);
        _logger.Setup(x => x.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
    }

    [Fact]
    public async Task FaultAsync_WhenParentLockCannotBeAcquired_ShouldThrowRetryableLockException()
    {
        var input = CreateInput(Guid.NewGuid(), Guid.NewGuid(), CreateJsonElement("{}"));
        _lockScope.SetupGet(x => x.IsAcquired).Returns(false);

        var exception = await Should.ThrowAsync<SubflowTerminalLockNotAcquiredException>(
            () => CreateService().FaultAsync(input));

        exception.Code.ShouldBe(WorkflowErrorCodes.SubflowTerminalLockNotAcquired);
        _lockScopeFactory.Verify(x => x.AcquireAsync(
            $"vnext:{input.Domain}:{input.Flow}:{input.InstanceId}:sub:{input.SubInstanceId:N}",
            It.IsAny<LockAcquireWait>(),
            It.IsAny<CancellationToken>()), Times.Once);
        _instanceRepository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task FaultAsync_WithAbortBoundary_ShouldCompleteCorrelationRunMappingAndFaultParent()
    {
        var childData = CreateJsonElement("""{"childStatus":"Faulted"}""");
        var parentInstance = CreateParentInstance(out var subInstanceId);
        var parentWorkflow = CreateParentWorkflow(ErrorBoundary.AbortAll);
        var input = CreateInput(parentInstance.Id, subInstanceId, childData);

        SetupParent(parentInstance, parentWorkflow);

        await CreateService().FaultAsync(input, CancellationToken.None);

        var correlation = parentInstance.FindCorrelationBySubInstanceId(subInstanceId)!;
        correlation.IsCompleted.ShouldBeTrue();
        correlation.SubFlowCurrentState.ShouldBe("child-task");
        parentInstance.GetEffectiveState.ShouldBe("waiting-child");
        parentInstance.Status.ShouldBe(InstanceStatus.Faulted);
        parentInstance.HasActiveIncident.ShouldBeTrue();

        _outputMappingService.Verify(
            x => x.ApplyAsync(
                parentInstance,
                parentWorkflow,
                "waiting-child",
                It.Is<JsonElement?>(body => body.HasValue && body.Value.GetProperty("childStatus").GetString() == "Faulted"),
                SubflowSettlement.Faulted,
                CancellationToken.None),
            Times.Once);
        _workflowExecutionService.Verify(
            x => x.ExecuteTransitionAsync(It.IsAny<WorkflowExecutionContext>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task FaultAsync_WithNotifyBoundary_ShouldExecuteFallbackAsErrorBoundaryTransition()
    {
        var parentInstance = CreateParentInstance(out var subInstanceId);
        var parentWorkflow = CreateParentWorkflow(
            ErrorBoundary.Builder()
                .OnError(ErrorAction.Notify, transition: "error-fallback")
                .Build());
        var input = CreateInput(parentInstance.Id, subInstanceId, CreateJsonElement("""{"result":404}"""));

        WorkflowExecutionContext? capturedContext = null;
        SetupParent(parentInstance, parentWorkflow);
        _workflowExecutionService
            .Setup(x => x.ExecuteTransitionAsync(It.IsAny<WorkflowExecutionContext>(), It.IsAny<CancellationToken>()))
            .Callback<WorkflowExecutionContext, CancellationToken>((context, _) => capturedContext = context)
            .ReturnsAsync(Result<TransitionOutput>.Ok(new TransitionOutput
            {
                Id = parentInstance.Id,
                Status = InstanceStatus.Active
            }));

        await CreateService().FaultAsync(input, CancellationToken.None);

        parentInstance.FindCorrelationBySubInstanceId(subInstanceId)!.IsCompleted.ShouldBeTrue();
        parentInstance.Status.ShouldBe(InstanceStatus.Busy);
        capturedContext.ShouldNotBeNull();
        capturedContext!.TransitionKey.ShouldBe("error-fallback");
        capturedContext.IsErrorBoundaryTransition.ShouldBeTrue();
        capturedContext.IsReentry.ShouldBeTrue();
        capturedContext.Mode.ShouldBe(ExecMode.Sync);
    }

    [Fact]
    public async Task FaultAsync_WhenFallbackTransitionFails_ShouldRevertCorrelationForRetry()
    {
        var parentInstance = CreateParentInstance(out var subInstanceId);
        var parentWorkflow = CreateParentWorkflow(
            ErrorBoundary.Builder()
                .OnError(ErrorAction.Notify, transition: "error-fallback")
                .Build());
        var input = CreateInput(parentInstance.Id, subInstanceId, CreateJsonElement("""{"result":404}"""));

        SetupParent(parentInstance, parentWorkflow);
        _workflowExecutionService
            .Setup(x => x.ExecuteTransitionAsync(It.IsAny<WorkflowExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<TransitionOutput>.Fail(Error.Validation("transition-failed", "Fallback failed")));

        await Should.ThrowAsync<SubflowCompletionException>(
            () => CreateService().FaultAsync(input, CancellationToken.None));

        parentInstance.FindCorrelationBySubInstanceId(subInstanceId)!.IsCompleted.ShouldBeFalse();
        parentInstance.Status.ShouldBe(InstanceStatus.Busy);
        _uowManager.Verify(
            x => x.Begin(It.IsAny<UnitOfWorkOptions>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task FaultAsync_ShouldRecordIncidentBeforeRunningOutputMapping()
    {
        var parentInstance = CreateParentInstance(out var subInstanceId);
        var parentWorkflow = CreateParentWorkflow(ErrorBoundary.AbortAll);
        var input = CreateInput(parentInstance.Id, subInstanceId, CreateJsonElement("""{"childStatus":"Faulted"}"""));

        SetupParent(parentInstance, parentWorkflow);

        // Capture whether the parent already carries the subflow incident at the moment
        // output mapping runs, so the mapping script can route on the fault.
        var incidentVisibleToMapping = false;
        _outputMappingService
            .Setup(x => x.ApplyAsync(
                It.IsAny<Instance>(),
                It.IsAny<Definitions.Workflow>(),
                It.IsAny<string>(),
                It.IsAny<JsonElement?>(), It.IsAny<SubflowSettlement>(),
                It.IsAny<CancellationToken>()))
            .Callback(() => incidentVisibleToMapping = parentInstance.HasActiveIncident)
            .ReturnsAsync(Result.Ok());

        await CreateService().FaultAsync(input, CancellationToken.None);

        incidentVisibleToMapping.ShouldBeTrue();
    }

    [Theory]
    [InlineData(true, ExecMode.Sync)]
    [InlineData(false, ExecMode.Async)]
    public async Task FaultAsync_WithNotifyBoundary_ShouldPropagateCallerModeFromInput(bool sync, ExecMode expectedCallerMode)
    {
        var parentInstance = CreateParentInstance(out var subInstanceId);
        var parentWorkflow = CreateParentWorkflow(
            ErrorBoundary.Builder()
                .OnError(ErrorAction.Notify, transition: "error-fallback")
                .Build());
        var input = CreateInput(parentInstance.Id, subInstanceId, CreateJsonElement("""{"result":404}"""), sync);

        SetupParent(parentInstance, parentWorkflow);
        _workflowExecutionService
            .Setup(x => x.ExecuteTransitionAsync(It.IsAny<WorkflowExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<TransitionOutput>.Ok(new TransitionOutput
            {
                Id = parentInstance.Id,
                Status = InstanceStatus.Active
            }));

        await CreateService().FaultAsync(input, CancellationToken.None);

        _workflowExecutionService.Verify(
            x => x.ExecuteTransitionAsync(
                It.Is<WorkflowExecutionContext>(ctx =>
                    ctx.TransitionKey == "error-fallback" &&
                    ctx.CallerMode == expectedCallerMode),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task FaultAsync_WithIgnoreBoundary_ResumesParentPipelineWithSubFlowResumeInstanceId()
    {
        var parentInstance = CreateParentInstance(out var subInstanceId);
        var parentWorkflow = CreateParentWorkflow(
            ErrorBoundary.Builder()
                .OnError(ErrorAction.Ignore)
                .Build());
        var input = CreateInput(parentInstance.Id, subInstanceId, CreateJsonElement("""{"result":404}"""));

        WorkflowExecutionContext? captured = null;
        SetupParent(parentInstance, parentWorkflow);
        _workflowExecutionService
            .Setup(x => x.ExecuteTransitionAsync(It.IsAny<WorkflowExecutionContext>(), It.IsAny<CancellationToken>()))
            .Callback<WorkflowExecutionContext, CancellationToken>((ctx, _) => captured = ctx)
            .ReturnsAsync(Result<TransitionOutput>.Ok(new TransitionOutput
            {
                Id = parentInstance.Id,
                Status = InstanceStatus.Active
            }));

        await CreateService().FaultAsync(input, CancellationToken.None);

        captured.ShouldNotBeNull();
        captured.Execution!.IsSubFlowResume.ShouldBeTrue();
        captured.Execution.SubFlowResumeInstanceId.ShouldBe(subInstanceId);
    }

    [Fact]
    public async Task FaultAsync_WhenIgnoreBoundaryResumeFails_RevertsCorrelationViaUnfilteredLoad()
    {
        var parentInstance = CreateParentInstance(out var subInstanceId);
        var parentWorkflow = CreateParentWorkflow(
            ErrorBoundary.Builder()
                .OnError(ErrorAction.Ignore)
                .Build());
        var input = CreateInput(parentInstance.Id, subInstanceId, CreateJsonElement("""{"result":404}"""));

        SetupParent(parentInstance, parentWorkflow);
        _instanceRepository
            .Setup(x => x.UpdateAsync(It.IsAny<Instance>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Instance i, bool _, CancellationToken _) => i);

        // Resume fails hard (lock conflict) -> revert path must run.
        _workflowExecutionService
            .Setup(x => x.ExecuteTransitionAsync(It.IsAny<WorkflowExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<TransitionOutput>.Fail(WorkflowErrors.InstanceLockConflict(parentInstance.Id)));

        // The revert reload returns a fresh entity WITH the completed correlation
        // (what FindWithAllCorrelationsAsync guarantees and FindAsync does not).
        var reloaded = CloneParentWithCompletedCorrelation(parentInstance, subInstanceId);
        _instanceRepository
            .Setup(x => x.FindWithAllCorrelationsAsync(parentInstance.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(reloaded);

        await Should.ThrowAsync<SubflowCompletionException>(
            () => CreateService().FaultAsync(input, CancellationToken.None));

        _instanceRepository.Verify(
            x => x.FindWithAllCorrelationsAndDataAsync(parentInstance.Id, It.IsAny<CancellationToken>()),
            Times.Once);
        _instanceRepository.Verify(
            x => x.FindWithAllCorrelationsAsync(parentInstance.Id, It.IsAny<CancellationToken>()),
            Times.Once);
        reloaded.FindCorrelationBySubInstanceId(subInstanceId)!.IsCompleted.ShouldBeFalse();
        _instanceRepository.Verify(
            x => x.UpdateAsync(reloaded, true, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task FaultAsync_WhenParentTerminatesBeforeCompensation_ShouldLockReloadAndNotReopen()
    {
        var parent = CreateParentInstance(out var subInstanceId);
        var workflow = CreateParentWorkflow(ErrorBoundary.Builder().OnError(ErrorAction.Ignore).Build());
        var input = CreateInput(parent.Id, subInstanceId, CreateJsonElement("{}"));
        var terminalReload = CloneParentWithCompletedCorrelation(parent, subInstanceId);
        terminalReload.Complete("bank");
        var order = new List<string>();
        var lockCall = 0;
        // Main path takes the waiting overload; the compensation path still fails fast.
        _lockScopeFactory
            .Setup(x => x.AcquireAsync(
                $"vnext:{input.Domain}:{input.Flow}:{input.InstanceId}:sub:{input.SubInstanceId:N}",
                It.IsAny<LockAcquireWait>(),
                It.IsAny<CancellationToken>()))
            .Callback(() => order.Add($"lock-{++lockCall}"))
            .ReturnsAsync(_lockScope.Object);
        _lockScopeFactory
            .Setup(x => x.AcquireAsync(
                $"vnext:{input.Domain}:{input.Flow}:{input.InstanceId}:sub:{input.SubInstanceId:N}",
                It.IsAny<CancellationToken>()))
            .Callback(() => order.Add($"lock-{++lockCall}"))
            .ReturnsAsync(_lockScope.Object);
        var loadCall = 0;
        _instanceRepository
            .Setup(x => x.FindWithAllCorrelationsAndDataAsync(parent.Id, It.IsAny<CancellationToken>()))
            .Callback(() => order.Add($"load-{++loadCall}"))
            .ReturnsAsync(parent);
        _instanceRepository
            .Setup(x => x.FindWithAllCorrelationsAsync(parent.Id, It.IsAny<CancellationToken>()))
            .Callback(() => order.Add($"load-{++loadCall}"))
            .ReturnsAsync(terminalReload);
        _instanceRepository
            .Setup(x => x.UpdateAsync(It.IsAny<Instance>(), true, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Instance instance, bool _, CancellationToken _) => instance);
        _componentCacheStore
            .Setup(x => x.GetFlowAsync("bank", "parent-flow", "1.0.0", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<Definitions.Workflow>.Ok(workflow));
        _workflowExecutionService
            .Setup(x => x.ExecuteTransitionAsync(It.IsAny<WorkflowExecutionContext>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("resume"))
            .ReturnsAsync(Result<TransitionOutput>.Fail(WorkflowErrors.InstanceLockConflict(parent.Id)));

        await Should.ThrowAsync<SubflowCompletionException>(
            () => CreateService().FaultAsync(input, CancellationToken.None));

        order.ShouldBe(["lock-1", "load-1", "resume", "lock-2", "load-2"]);
        terminalReload.FindCorrelationBySubInstanceId(subInstanceId)!.IsCompleted.ShouldBeTrue();
        _lockScopeFactory.Verify(x => x.AcquireAsync(
            $"vnext:{input.Domain}:{input.Flow}:{input.InstanceId}:sub:{input.SubInstanceId:N}",
            It.IsAny<LockAcquireWait>(), CancellationToken.None), Times.Once);
        _lockScopeFactory.Verify(x => x.AcquireAsync(
            $"vnext:{input.Domain}:{input.Flow}:{input.InstanceId}:sub:{input.SubInstanceId:N}", CancellationToken.None), Times.Once);
        _instanceRepository.Verify(x => x.UpdateAsync(
            terminalReload, true, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task FaultAsync_SubProcess_ShouldOnlyCloseCorrelation()
    {
        var parent = CreateParentInstance(out var subInstanceId, SubFlowType.SubProcess);
        var faultedAt = DateTime.UtcNow.AddMinutes(-1);
        var input = CreateInput(parent.Id, subInstanceId, CreateJsonElement("{}")) with
        {
            FaultedAt = faultedAt
        };
        SetupParentInstance(parent);

        SetupParentFlow();

        await CreateService().FaultAsync(input);

        var correlation = parent.FindCorrelationBySubInstanceId(input.SubInstanceId)!;
        correlation.IsCompleted.ShouldBeTrue();
        correlation.TerminalOutcome.ShouldBe(SubItemTerminalOutcome.Faulted);
        correlation.CompletedAt.ShouldBe(faultedAt);
        correlation.SubFlowCurrentState.ShouldBe(input.FaultedState);
        correlation.SubFlowStateChangedAt.ShouldBe(faultedAt);
        parent.Status.ShouldBe(InstanceStatus.Active);
        parent.GetLoadedIncidents().ShouldBeEmpty();
        correlation.SettledAt.ShouldNotBeNull(); // nobody waits on it: settled at close, as before vnext#1259
        _componentCacheStore.Verify(
            x => x.GetFlowAsync("bank", "parent-flow", "1.0.0", It.IsAny<CancellationToken>()), Times.Once);
        _componentCacheStore.VerifyNoOtherCalls();
        _subProcessWake.VerifyNoOtherCalls();
        _outputMappingService.VerifyNoOtherCalls();
        _workflowExecutionService.VerifyNoOtherCalls();
        _instanceRepository.Verify(
            x => x.UpdateAsync(parent, true, It.IsAny<CancellationToken>()),
            Times.Once);
        _uow.Verify(x => x.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FaultAsync_SubProcessAWaitingStateNames_LeavesItUnsettledAndWakesTheParent()
    {
        // vnext#1259: a faulted child counts as ended for a fan-in gate; the end is owed and the parent is woken.
        var parent = CreateParentInstance(out var subInstanceId, SubFlowType.SubProcess);
        SetupParentInstance(parent);
        SetupParentFlow("child-flow");

        await CreateService().FaultAsync(CreateInput(parent.Id, subInstanceId, CreateJsonElement("{}")));

        var correlation = parent.FindCorrelationBySubInstanceId(subInstanceId)!;
        correlation.TerminalOutcome.ShouldBe(SubItemTerminalOutcome.Faulted);
        correlation.SettledAt.ShouldBeNull();
        parent.Status.ShouldBe(InstanceStatus.Active); // a SubProcess fault never faults the parent
        VerifyWokeParent(parent.Id, Times.Once());
        _workflowExecutionService.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task FaultAsync_WhenTheWakeIsStillOwed_RunsOnlyTheWake()
    {
        var input = CreateInput(Guid.NewGuid(), Guid.NewGuid(), CreateJsonElement("{}"));
        _terminalGuard
            .Setup(x => x.ProbeAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<SubItemTerminalOutcome>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SubItemTerminalProbe.WakeOwed);

        await CreateService().FaultAsync(input);

        VerifyWokeParent(input.InstanceId, Times.Once());
        _instanceRepository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task FaultAsync_WhenASubProcessCorrelationIsNotWrittenYetOnALiveParent_FailsForRedelivery()
    {
        var parent = Instance.Create(Guid.NewGuid(), "parent-flow", "1.0.0", "parent-key");
        SetupParentInstance(parent);
        var input = CreateInput(parent.Id, Guid.NewGuid(), CreateJsonElement("{}")) with { SubItemType = SubItemType.SubProcess };
        SetupParentFlow("child-flow");

        await Should.ThrowAsync<SubProcessEndNotYetCorrelatedException>(() => CreateService().FaultAsync(input));

        _subProcessWake.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task FaultAsync_WhenASubProcessCorrelationIsMissing_OnAFlowThatDoesNotOptIn_IsAcknowledgedAsBefore()
    {
        var parent = Instance.Create(Guid.NewGuid(), "parent-flow", "1.0.0", "parent-key");
        SetupParentInstance(parent);
        var input = CreateInput(parent.Id, Guid.NewGuid(), CreateJsonElement("{}")) with { SubItemType = SubItemType.SubProcess };
        SetupParentFlow();

        await CreateService().FaultAsync(input);

        _subProcessWake.VerifyNoOtherCalls();
        parent.Status.ShouldBe(InstanceStatus.Active);
    }

    [Fact]
    public async Task FaultAsync_SubProcessAWaitingStateNames_OnASyncRelay_WakesTheParentInline()
    {
        var parent = CreateParentInstance(out var subInstanceId, SubFlowType.SubProcess);
        SetupParentInstance(parent);
        SetupParentFlow("child-flow");

        await CreateService().FaultAsync(CreateInput(parent.Id, subInstanceId, CreateJsonElement("{}"), sync: true));

        parent.FindCorrelationBySubInstanceId(subInstanceId)!.SettledAt.ShouldBeNull();
        VerifyWokeParent(parent.Id, Times.Once());
    }

    [Fact]
    public async Task FaultAsync_WhenTheLockWaitEndsOnAnOwedWake_RunsTheWake()
    {
        // The other delivery of the same end closed it while this one waited: this delivery runs the wake too.
        var input = CreateInput(Guid.NewGuid(), Guid.NewGuid(), CreateJsonElement("{}"));
        _lockScope.SetupGet(x => x.IsAcquired).Returns(false);
        _terminalGuard
            .SetupSequence(x => x.ProbeAsync(
                input.InstanceId, input.SubInstanceId, SubItemTerminalOutcome.Faulted, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SubItemTerminalProbe.Proceed)   // pre-lock
            .ReturnsAsync(SubItemTerminalProbe.WakeOwed); // after the wait

        await CreateService().FaultAsync(input);

        VerifyWokeParent(input.InstanceId, Times.Once());
        _instanceRepository.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task FaultAsync_SubProcessWithTerminalParent_ShouldCloseCorrelationOnly()
    {
        var parent = CreateParentInstance(out var subInstanceId, SubFlowType.SubProcess);
        parent.Complete("bank");
        parent.SetEffectiveState("terminal-parent");
        var faultedAt = DateTime.UtcNow.AddMinutes(-1);
        var input = CreateInput(parent.Id, subInstanceId, CreateJsonElement("{}")) with
        {
            FaultedAt = faultedAt
        };
        SetupParentInstance(parent);

        await CreateService().FaultAsync(input);

        var correlation = parent.FindCorrelationBySubInstanceId(subInstanceId)!;
        correlation.TerminalOutcome.ShouldBe(SubItemTerminalOutcome.Faulted);
        correlation.CompletedAt.ShouldBe(faultedAt);
        correlation.SubFlowCurrentState.ShouldBe(input.FaultedState);
        parent.Status.ShouldBe(InstanceStatus.Completed);
        parent.GetEffectiveState.ShouldBe("terminal-parent");
        parent.GetLoadedIncidents().ShouldBeEmpty();
        _componentCacheStore.VerifyNoOtherCalls();
        _outputMappingService.VerifyNoOtherCalls();
        _workflowExecutionService.VerifyNoOtherCalls();
        _instanceRepository.Verify(
            x => x.UpdateAsync(parent, true, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task FaultAsync_WhenFaultOutcomeAlreadyRecorded_ShouldNoOp()
    {
        var parent = CreateParentInstance(out var subInstanceId, SubFlowType.SubProcess);
        Activity? terminalActivity = null;
        using var activityListener = CaptureTerminalActivity(parent.Id, activity => terminalActivity = activity);
        var originalCompletedAt = DateTime.UtcNow.AddMinutes(-2);
        parent.CompleteCorrelation(subInstanceId, SubItemTerminalOutcome.Faulted, originalCompletedAt);
        var input = CreateInput(parent.Id, subInstanceId, CreateJsonElement("{}"));
        SetupParentInstance(parent);

        await CreateService().FaultAsync(input);

        var correlation = parent.FindCorrelationBySubInstanceId(subInstanceId)!;
        correlation.TerminalOutcome.ShouldBe(SubItemTerminalOutcome.Faulted);
        correlation.CompletedAt.ShouldBe(originalCompletedAt);
        correlation.SubFlowCurrentState.ShouldBeNull();
        _instanceRepository.Verify(
            x => x.UpdateAsync(It.IsAny<Instance>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _componentCacheStore.VerifyNoOtherCalls();
        _outputMappingService.VerifyNoOtherCalls();
        _workflowExecutionService.VerifyNoOtherCalls();
        _uow.Verify(x => x.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
        GetTelemetryScope()[TelemetryConstants.TagNames.SubItemType]
            .ShouldBe(SubFlowType.SubProcess.Code);
        terminalActivity!.GetTagItem(TelemetryConstants.TagNames.SubItemType)
            .ShouldBe(SubFlowType.SubProcess.Code);
    }

    [Fact]
    public async Task FaultAsync_WhenDifferentOutcomeAlreadyRecorded_ShouldNotOverwriteOrRunBlockingPath()
    {
        var parent = CreateParentInstance(out var subInstanceId);
        var originalCompletedAt = DateTime.UtcNow.AddMinutes(-2);
        parent.CompleteCorrelation(subInstanceId, SubItemTerminalOutcome.Canceled, originalCompletedAt);
        var input = CreateInput(parent.Id, subInstanceId, CreateJsonElement("{}"));
        SetupParentInstance(parent);

        await CreateService().FaultAsync(input);

        var correlation = parent.FindCorrelationBySubInstanceId(subInstanceId)!;
        correlation.TerminalOutcome.ShouldBe(SubItemTerminalOutcome.Canceled);
        correlation.CompletedAt.ShouldBe(originalCompletedAt);
        correlation.SubFlowCurrentState.ShouldBeNull();
        parent.GetLoadedIncidents().ShouldBeEmpty();
        _instanceRepository.Verify(
            x => x.UpdateAsync(It.IsAny<Instance>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _componentCacheStore.VerifyNoOtherCalls();
        _outputMappingService.VerifyNoOtherCalls();
        _workflowExecutionService.VerifyNoOtherCalls();
        VerifyTerminalConflictLogged("Canceled");
        _uow.Verify(x => x.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FaultAsync_WhenLegacyCompletedCorrelationHasNoOutcome_ShouldNotOverwrite()
    {
        var parent = CreateParentInstance(out var subInstanceId);
        parent.CompleteCorrelation(subInstanceId);
        var correlation = parent.FindCorrelationBySubInstanceId(subInstanceId)!;
        typeof(InstanceCorrelation).GetProperty(nameof(InstanceCorrelation.TerminalOutcome))!
            .SetValue(correlation, null);
        var originalCompletedAt = correlation.CompletedAt;
        var input = CreateInput(parent.Id, subInstanceId, CreateJsonElement("{}"));
        SetupParentInstance(parent);

        await CreateService().FaultAsync(input);

        correlation.TerminalOutcome.ShouldBeNull();
        correlation.CompletedAt.ShouldBe(originalCompletedAt);
        correlation.SubFlowCurrentState.ShouldBeNull();
        _componentCacheStore.VerifyNoOtherCalls();
        _outputMappingService.VerifyNoOtherCalls();
        _workflowExecutionService.VerifyNoOtherCalls();
        VerifyTerminalConflictLogged("legacy");
        _uow.Verify(x => x.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FaultAsync_WhenParentIsTerminal_ShouldNoOpAndCommit()
    {
        var parent = CreateParentInstance(out var subInstanceId);
        parent.Complete("bank");
        var input = CreateInput(parent.Id, subInstanceId, CreateJsonElement("{}"));
        SetupParentInstance(parent);

        await CreateService().FaultAsync(input);

        var correlation = parent.FindCorrelationBySubInstanceId(subInstanceId)!;
        correlation.IsCompleted.ShouldBeFalse();
        _instanceRepository.Verify(
            x => x.UpdateAsync(It.IsAny<Instance>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _componentCacheStore.VerifyNoOtherCalls();
        _outputMappingService.VerifyNoOtherCalls();
        _workflowExecutionService.VerifyNoOtherCalls();
        _uow.Verify(x => x.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FaultAsync_BlockingSubFlowWithPassiveParent_ShouldNoOpAndCommit()
    {
        var parent = CreateParentInstance(out var subInstanceId, SubFlowType.SubFlow);
        typeof(Instance).GetProperty(nameof(Instance.Status))!
            .SetValue(parent, InstanceStatus.Passive);
        var input = CreateInput(parent.Id, subInstanceId, CreateJsonElement("{}"));
        SetupParentInstance(parent);

        await CreateService().FaultAsync(input);

        parent.FindCorrelationBySubInstanceId(subInstanceId)!.IsCompleted.ShouldBeFalse();
        parent.GetLoadedIncidents().ShouldBeEmpty();
        _instanceRepository.Verify(
            x => x.UpdateAsync(It.IsAny<Instance>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _componentCacheStore.VerifyNoOtherCalls();
        _outputMappingService.VerifyNoOtherCalls();
        _workflowExecutionService.VerifyNoOtherCalls();
        _uow.Verify(x => x.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FaultAsync_SubProcessWithPassiveParent_ShouldCloseCorrelationOnly()
    {
        var parent = CreateParentInstance(out var subInstanceId, SubFlowType.SubProcess);
        typeof(Instance).GetProperty(nameof(Instance.Status))!
            .SetValue(parent, InstanceStatus.Passive);
        parent.SetEffectiveState("terminal-parent");
        var input = CreateInput(parent.Id, subInstanceId, CreateJsonElement("{}"));
        SetupParentInstance(parent);

        await CreateService().FaultAsync(input);

        var correlation = parent.FindCorrelationBySubInstanceId(subInstanceId)!;
        correlation.TerminalOutcome.ShouldBe(SubItemTerminalOutcome.Faulted);
        correlation.SubFlowCurrentState.ShouldBe(input.FaultedState);
        parent.Status.ShouldBe(InstanceStatus.Passive);
        parent.GetEffectiveState.ShouldBe("terminal-parent");
        parent.GetLoadedIncidents().ShouldBeEmpty();
        _componentCacheStore.VerifyNoOtherCalls();
        _outputMappingService.VerifyNoOtherCalls();
        _workflowExecutionService.VerifyNoOtherCalls();
        _instanceRepository.Verify(
            x => x.UpdateAsync(parent, true, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task FaultAsync_WhenCorrelationDoesNotExist_ShouldNoOpAndCommit()
    {
        var parent = Instance.Create(Guid.NewGuid(), "parent-flow", "1.0.0", "parent-key");
        var input = CreateInput(parent.Id, Guid.NewGuid(), CreateJsonElement("{}"));
        SetupParentInstance(parent);

        await CreateService().FaultAsync(input);

        _instanceRepository.Verify(
            x => x.UpdateAsync(It.IsAny<Instance>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _componentCacheStore.VerifyNoOtherCalls();
        _outputMappingService.VerifyNoOtherCalls();
        _workflowExecutionService.VerifyNoOtherCalls();
        _uow.Verify(x => x.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FaultAsync_WhenPayloadClaimsSubProcessButStoredTypeIsSubFlow_ShouldRunBlockingPath()
    {
        var parent = CreateParentInstance(out var subInstanceId, SubFlowType.SubFlow);
        var workflow = CreateParentWorkflow(ErrorBoundary.AbortAll);
        var input = CreateInput(parent.Id, subInstanceId, CreateJsonElement("{}"));
        var subItemTypeProperty = typeof(SubFlowFaultedInput).GetProperty("SubItemType");
        subItemTypeProperty.ShouldNotBeNull();
        subItemTypeProperty.SetValue(input, SubItemType.SubProcess);
        SetupParent(parent, workflow);

        await CreateService().FaultAsync(input);

        parent.Status.ShouldBe(InstanceStatus.Faulted);
        parent.FindCorrelationBySubInstanceId(subInstanceId)!.TerminalOutcome
            .ShouldBe(SubItemTerminalOutcome.Faulted);
        _outputMappingService.Verify(
            x => x.ApplyAsync(
                parent,
                workflow,
                "waiting-child",
                It.IsAny<JsonElement?>(), It.IsAny<SubflowSettlement>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public void SubFlowFaultedInput_ShouldExposeTerminalPropagationContract()
    {
        typeof(SubFlowFaultedInput).GetProperty("SubItemType").ShouldNotBeNull();
        typeof(SubFlowFaultedInput).GetProperty("Termination").ShouldNotBeNull();
        typeof(SubFlowFaultedInput).GetProperty("RootInstanceId").ShouldNotBeNull();
    }

    private static Instance CloneParentWithCompletedCorrelation(Instance source, Guid subInstanceId)
    {
        var clone = Instance.Create(source.Id, "parent-flow", "1.0.0", "parent-key");
        clone.ChangeState(StateFactory.CreateDefault("waiting-child", StateType.SubFlow));
        clone.SetEffectiveState("child-active");
        clone.AddCorrelation(InstanceCorrelation.Create(
            Guid.NewGuid(), clone.Id, "waiting-child", subInstanceId,
            SubFlowType.SubFlow.Code, "bank", "child-flow", "1.0.0"));
        clone.CompleteCorrelation(subInstanceId);
        return clone;
    }

    [Theory]
    [InlineData(false, new string[0])]
    [InlineData(true, new[] { "role", "sub" })]
    public async Task FaultAsync_ResumeHeaders_FollowApplyToResume(bool applyToResume, string[] expectedKeys)
    {
        var parentInstance = CreateParentInstance(out var subInstanceId);
        var parentWorkflow = CreateParentWorkflow(
            ErrorBoundary.Builder().OnError(ErrorAction.Ignore).Build());
        var input = CreateInput(parentInstance.Id, subInstanceId, CreateJsonElement("""{"result":404}""")) with
        {
            CarriedHeaders = new Dictionary<string, string?>
            {
                ["role"] = "approver", ["sub"] = "u1", ["authorization"] = "Bearer forged"
            }
        };

        var captured = SetupCapturingResume(parentInstance, parentWorkflow);

        await CreateService(CreatePolicy(applyToResume)).FaultAsync(input, CancellationToken.None);

        captured.Value.ShouldNotBeNull();
        captured.Value!.Actor.ShouldBe(ExecutionActor.System);
        captured.Value.Headers.Keys.OrderBy(k => k).ShouldBe(expectedKeys.OrderBy(k => k));
    }

    [Fact]
    public async Task FaultAsync_NotifyBoundaryTransition_GetsAppliedHeaders()
    {
        var parentInstance = CreateParentInstance(out var subInstanceId);
        var parentWorkflow = CreateParentWorkflow(
            ErrorBoundary.Builder().OnError(ErrorAction.Notify, transition: "error-fallback").Build());
        var input = CreateInput(parentInstance.Id, subInstanceId, CreateJsonElement("""{"result":404}""")) with
        {
            CarriedHeaders = new Dictionary<string, string?> { ["role"] = "approver" }
        };

        var captured = SetupCapturingResume(parentInstance, parentWorkflow);

        await CreateService(CreatePolicy(applyToResume: true)).FaultAsync(input, CancellationToken.None);

        captured.Value!.TransitionKey.ShouldBe("error-fallback");
        captured.Value.Headers.Keys.ShouldBe(new[] { "role" });
    }

    [Fact]
    public async Task FaultAsync_NullCarriedHeaders_ResumesWithEmptyHeaders()
    {
        var parentInstance = CreateParentInstance(out var subInstanceId);
        var parentWorkflow = CreateParentWorkflow(
            ErrorBoundary.Builder().OnError(ErrorAction.Ignore).Build());
        var input = CreateInput(parentInstance.Id, subInstanceId, CreateJsonElement("""{"result":404}"""));

        var captured = SetupCapturingResume(parentInstance, parentWorkflow);

        await CreateService(CreatePolicy(applyToResume: true)).FaultAsync(input, CancellationToken.None);

        captured.Value!.Headers.ShouldBeEmpty();
    }

    [Fact]
    public async Task FaultAsync_PassesCarriedHeadersToOutputMapping()
    {
        var parentInstance = CreateParentInstance(out var subInstanceId);
        var parentWorkflow = CreateParentWorkflow(
            ErrorBoundary.Builder().OnError(ErrorAction.Ignore).Build());
        var carried = new Dictionary<string, string?> { ["sub"] = "u1" };
        var input = CreateInput(parentInstance.Id, subInstanceId, CreateJsonElement("""{"result":404}""")) with
        {
            CarriedHeaders = carried
        };
        SetupCapturingResume(parentInstance, parentWorkflow);
        _outputMappingService
            .Setup(x => x.ApplyAsync(
                It.IsAny<Instance>(), It.IsAny<Definitions.Workflow>(), It.IsAny<string>(),
                It.IsAny<JsonElement?>(), It.IsAny<SubflowSettlement>(), It.IsAny<CancellationToken>(),
                It.IsAny<IReadOnlyDictionary<string, string?>?>()))
            .ReturnsAsync(Result.Ok());

        await CreateService(CreatePolicy(applyToResume: false)).FaultAsync(input, CancellationToken.None);

        _outputMappingService.Verify(x => x.ApplyAsync(
            parentInstance, parentWorkflow, It.IsAny<string>(), It.IsAny<JsonElement?>(), It.IsAny<SubflowSettlement>(),
            It.IsAny<CancellationToken>(), carried), Times.Once);
    }

    private StrongBox<WorkflowExecutionContext?> SetupCapturingResume(
        Instance parentInstance, Definitions.Workflow parentWorkflow)
    {
        var box = new StrongBox<WorkflowExecutionContext?>();
        SetupParent(parentInstance, parentWorkflow);
        _workflowExecutionService
            .Setup(x => x.ExecuteTransitionAsync(It.IsAny<WorkflowExecutionContext>(), It.IsAny<CancellationToken>()))
            .Callback<WorkflowExecutionContext, CancellationToken>((c, _) => box.Value = c)
            .ReturnsAsync(Result<TransitionOutput>.Ok(new TransitionOutput
            {
                Id = parentInstance.Id,
                Status = InstanceStatus.Active
            }));
        return box;
    }


    [Theory]
    [InlineData(true, new[] { "sub" })]
    [InlineData(false, null)]
    public async Task FaultAsync_ParentFaultCascade_RefiltersCarriedHeadersThroughLocalPolicy(
        bool emit, string[]? expectedKeys)
    {
        var parentInstance = CreateParentInstance(out var subInstanceId);
        MakeSubFlowChild(parentInstance);
        SetupParentInstance(parentInstance);
        _instanceRepository
            .Setup(x => x.UpdateAsync(parentInstance, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(parentInstance);
        // Parent workflow definition cannot be loaded: the parent faults and the error climbs upward.
        _componentCacheStore
            .Setup(x => x.GetFlowAsync("bank", "parent-flow", "1.0.0", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<Definitions.Workflow>.Fail(
                Error.NotFound(WorkflowErrorCodes.NotFoundWorkflow, "not found", "parent-flow")));
        var input = CreateInput(parentInstance.Id, subInstanceId, CreateJsonElement("""{"childStatus":"Faulted"}"""))
            with { CarriedHeaders = ForgedHeaders() };

        await CreateService(CreateEmitPolicy(emit)).FaultAsync(input, CancellationToken.None);

        var forwarded = GrandparentHeaders(parentInstance);
        if (expectedKeys is null)
        {
            forwarded.ShouldBeNull();
        }
        else
        {
            forwarded.ShouldNotBeNull();
            forwarded.Keys.ShouldBe(expectedKeys);
        }
    }

    private static void MakeSubFlowChild(Instance instance)
    {
        instance.ExtraProperties[DomainConsts.MetaDataKeys.FlowType] = WorkflowType.SubFlow.Code;
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Id] = Guid.NewGuid().ToString();
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Domain] = "bank";
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Flow] = "grandparent-flow";
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Version] = "1.0.0";
    }

    private static Dictionary<string, string?> ForgedHeaders() => new()
    {
        ["authorization"] = "Bearer forged", ["sub"] = "u1"
    };

    private static CarriedHeaderPolicy CreateEmitPolicy(bool emit) => new(
        Options.Create(new SubFlowCarriedHeadersOptions { Emit = emit }),
        NullLogger<CarriedHeaderPolicy>.Instance);

    private static Dictionary<string, string?>? GrandparentHeaders(Instance parent) =>
        parent.GetDomainEvents().Select(e => e.Event).OfType<InstanceSubFaultedEvent>().Single().CarriedHeaders;

    private static CarriedHeaderPolicy CreatePolicy(bool applyToResume) => new(
        Options.Create(new SubFlowCarriedHeadersOptions { ApplyToResume = applyToResume }),
        NullLogger<CarriedHeaderPolicy>.Instance);

    private SubflowFaultService CreateService(ICarriedHeaderPolicy? policy = null)
    {
        var resolver = new ErrorBoundaryResolver(Mock.Of<ILogger<ErrorBoundaryResolver>>());
        var executor = new ErrorActionExecutor(Mock.Of<ILogger<ErrorActionExecutor>>());

        return new SubflowFaultService(
            _uowManager.Object,
            _componentCacheStore.Object,
            _instanceRepository.Object,
            _workflowExecutionService.Object,
            _outputMappingService.Object,
            resolver,
            executor,
            _lockScopeFactory.Object,
            _terminalGuard.Object,
            _eventBus.Object,
            Options.Create(new WorkflowExecutionOptions()),
            _logger.Object,
            _subProcessWake.Object,
            carriedHeaderPolicy: policy);
    }

    private void VerifyTerminalConflictLogged(string existingOutcome)
    {
        _logger.Verify(
            x => x.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((value, _) =>
                    value.ToString()!.Contains("terminal outcome conflict") &&
                    value.ToString()!.Contains(existingOutcome)),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    private Dictionary<string, object> GetTelemetryScope() =>
        _logger.Invocations
            .Single(x => x.Method.Name == nameof(ILogger.BeginScope))
            .Arguments[0]
            .ShouldBeOfType<Dictionary<string, object>>();

    private static ActivityListener CaptureTerminalActivity(Guid parentInstanceId, Action<Activity> onStopped)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "BBT.Workflow.SubFlow",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem(TelemetryConstants.TagNames.InstanceId)?.ToString() == parentInstanceId.ToString())
                {
                    onStopped(activity);
                }
            }
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private void SetupParent(Instance parentInstance, Definitions.Workflow parentWorkflow)
    {
        SetupParentInstance(parentInstance);
        _instanceRepository
            .Setup(x => x.UpdateAsync(parentInstance, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(parentInstance);
        _componentCacheStore
            .Setup(x => x.GetFlowAsync("bank", "parent-flow", "1.0.0", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<Definitions.Workflow>.Ok(parentWorkflow));
    }

    private void SetupParentInstance(Instance parentInstance)
    {
        // Main load (correlations + data) and compensation reload (correlations only)
        // both resolve to the same entity unless a test overrides the revert path.
        _instanceRepository
            .Setup(x => x.FindWithAllCorrelationsAndDataAsync(parentInstance.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(parentInstance);
        _instanceRepository
            .Setup(x => x.FindWithAllCorrelationsAsync(parentInstance.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(parentInstance);
    }

    private static Instance CreateParentInstance(
        out Guid subInstanceId,
        SubFlowType? subFlowType = null)
    {
        subInstanceId = Guid.NewGuid();
        var parentInstance = Instance.Create(Guid.NewGuid(), "parent-flow", "1.0.0", "parent-key");
        parentInstance.ChangeState(StateFactory.CreateDefault("waiting-child", StateType.SubFlow));
        parentInstance.SetEffectiveState("child-active");
        parentInstance.AddCorrelation(InstanceCorrelation.Create(
            Guid.NewGuid(),
            parentInstance.Id,
            "waiting-child",
            subInstanceId,
            (subFlowType ?? SubFlowType.SubFlow).Code,
            "bank",
            "child-flow",
            "1.0.0"));

        return parentInstance;
    }

    private static Definitions.Workflow CreateParentWorkflow(ErrorBoundary boundary)
    {
        var workflow = WorkflowFactory.CreateDefault("parent-flow", "bank", "1.0.0");
        workflow.SetErrorBoundary(boundary);
        workflow.AddState(StateFactory.CreateDefault("waiting-child", StateType.SubFlow));
        return workflow;
    }

    private static SubFlowFaultedInput CreateInput(
        Guid parentInstanceId,
        Guid subInstanceId,
        JsonElement childData,
        bool sync = false)
    {
        return new SubFlowFaultedInput
        {
            Sync = sync,
            InstanceId = parentInstanceId,
            Domain = "bank",
            Flow = "parent-flow",
            Version = "1.0.0",
            SubInstanceId = subInstanceId,
            FaultedState = "child-task",
            FaultedStateType = (int)StateType.Intermediate,
            FaultedStateSubType = (int)StateSubType.None,
            InstanceData = childData,
            FaultedAt = DateTime.UtcNow,
            SubFlowName = "child-flow",
            IncidentMessage = "HTTP 404",
            IncidentErrorCode = "Http.NotFound",
            IncidentErrorLayer = ErrorLayer.Task.ToString(),
            IncidentStatusCode = 404,
            IncidentStackTrace = "at Child.CallApi() in Child.cs:line 12",
            IncidentTaskKey = "call-child-api",
            IncidentTransition = "submit"
        };
    }

    private static JsonElement CreateJsonElement(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>
    /// The parent definition a SubProcess end reads to know whether a state waits on it (vnext#1259): with
    /// <paramref name="wakeKeys"/>, a waiting state names those child flows; without, no state waits.
    /// </summary>
    private void SetupParentFlow(params string[] wakeKeys)
    {
        var workflow = WorkflowFactory.CreateDefault("parent-flow", "bank", "1.0.0");
        if (wakeKeys.Length > 0)
        {
            var waiting = StateFactory.CreateDefault("waiting-children", StateType.Intermediate);
            waiting.SetWakeOnSubProcessEnd(wakeKeys);
            workflow.AddState(waiting);
        }

        _componentCacheStore
            .Setup(x => x.GetFlowAsync("bank", "parent-flow", "1.0.0", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<Definitions.Workflow>.Ok(workflow));
    }

    private void VerifyWokeParent(Guid parentId, Times times) =>
        _subProcessWake.Verify(
            x => x.WakeAsync(
                It.Is<SubProcessWakeRequest>(r => r.ParentInstanceId == parentId && r.Domain == "bank" && r.Flow == "parent-flow"),
                It.IsAny<CancellationToken>()),
            times);
}
