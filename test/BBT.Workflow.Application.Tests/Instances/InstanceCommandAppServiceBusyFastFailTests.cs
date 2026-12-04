using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.BackgroundJob;
using BBT.Aether.DependencyInjection;
using BBT.Aether.Guids;
using BBT.Aether.Results;
using BBT.Aether.Uow;
using BBT.Aether.Users;
using BBT.Workflow.Authorization;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.LongPoll;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.Services;
using BBT.Workflow.Execution.Transitions.Services;
using BBT.Workflow.Execution.Validation;
using BBT.Workflow.Gateway;
using BBT.Workflow.Headers;
using BBT.Workflow.Logging;
using BBT.Workflow.RepresentationEtag;
using BBT.Workflow.Runtime;
using BBT.Workflow.Scripting;
using BBT.Workflow.Tasks.Evaluation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Instances;

/// <summary>
/// Unit tests for the light Busy fast-fail in <see cref="InstanceCommandAppService.TransitionAsync"/>:
/// a Busy instance is rejected from the single-row execution snapshot BEFORE the full aggregate
/// (DataList + correlations) is loaded; exempt kinds and Busy-with-active-subflow fall through to
/// the full path.
/// </summary>
public class InstanceCommandAppServiceBusyFastFailTests : IDisposable
{
    private const string Domain = "test-domain";
    private const string Flow = "test-flow";
    private const string Version = "1.0.0";

    private readonly IInstanceRepository _instanceRepository = Substitute.For<IInstanceRepository>();
    private readonly IComponentCacheStore _componentCacheStore = Substitute.For<IComponentCacheStore>();
    private readonly ITransitionAdmissionService _admissionService = Substitute.For<ITransitionAdmissionService>();
    private readonly IWorkflowExecutionService _executionService = Substitute.For<IWorkflowExecutionService>();
    private readonly BBT.Workflow.SubFlow.ISubflowProxyService _proxyService = Substitute.For<BBT.Workflow.SubFlow.ISubflowProxyService>();
    private readonly InstanceCommandAppService _service;
    private readonly IServiceProvider _ambient;
    private readonly IServiceProvider? _previousAmbient;

    public InstanceCommandAppServiceBusyFastFailTests()
    {
        var mockUoWManager = Substitute.For<IUnitOfWorkManager>();
        mockUoWManager.BeginAsync(Arg.Any<UnitOfWorkOptions>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Substitute.For<IUnitOfWork>()));
        var services = new ServiceCollection();
        services.AddSingleton(mockUoWManager);
        _ambient = services.BuildServiceProvider();
        _previousAmbient = AmbientServiceProvider.Current;
        AmbientServiceProvider.Current = _ambient;

        _componentCacheStore.GetFlowAsync(Domain, Flow, Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Result<Definitions.Workflow>.Ok(CreateWorkflow()));

        _service = new InstanceCommandAppService(
            serviceProvider: _ambient,
            runtimeInfoProvider: Substitute.For<IRuntimeInfoProvider>(),
            workflowExecutionService: _executionService,
            componentCacheStore: _componentCacheStore,
            instanceRepository: _instanceRepository,
            instanceDataWriteService: Substitute.For<IInstanceDataWriteService>(),
            instanceJobRepository: Substitute.For<IInstanceJobRepository>(),
            backgroundJobService: Substitute.For<IBackgroundJobService>(),
            guidGenerator: Substitute.For<IGuidGenerator>(),
            headerService: Substitute.For<IHeaderService>(),
            transitionDataMapper: Substitute.For<ITransitionDataMapper>(),
            transitionValidationService: Substitute.For<ITransitionValidationService>(),
            transitionAdmissionService: _admissionService,
            representationEtagService: Substitute.For<IRepresentationEtagService>(),
            instanceDataReadService: new BBT.Workflow.Instances.InstanceDataReadService(Substitute.For<ISchemaFieldFilterService>()),
            scriptContextFactory: Substitute.For<IScriptContextFactory>(),
            timerEvaluator: Substitute.For<ITimerEvaluator>(),
            transitionAuthorizationManager: Substitute.For<ITransitionAuthorizationManager>(),
            cancellationService: Substitute.For<IInstanceCancellationService>(),
            longPollAckResumeService: Substitute.For<ILongPollAckResumeService>(),
            instanceCommandGateway: Substitute.For<IInstanceCommandGateway>(),
            workflowOutputMappingService: Substitute.For<IWorkflowOutputMappingService>(),
            fileOffloadService: BBT.Workflow.Application.Files.FileTestDoubles.PassThroughOffload(),
            rawBodyProvider: Substitute.For<BBT.Workflow.Scripting.IRequestRawBodyProvider>(),
            subflowProxyService: _proxyService,
            logger: Substitute.For<ILogger<InstanceCommandAppService>>());
    }

    public void Dispose()
    {
        AmbientServiceProvider.Current = _previousAmbient;
        (_ambient as IDisposable)?.Dispose();
    }

    /// <summary>
    /// The intake (projection + definition resolve + Busy verdict) is the head of every transition
    /// request and used to sit unattributed under the server span. It is a span now — even when the
    /// request is rejected right there, which is when the verdict is most worth reading.
    /// </summary>
    [Fact]
    public async Task TransitionAsync_BusySnapshot_EmitsTransitionIntakeSpan()
    {
        // A root span scopes the process-wide listener to THIS test's trace.
        using var root = new System.Diagnostics.Activity("test-root");
        root.SetIdFormat(System.Diagnostics.ActivityIdFormat.W3C);
        root.Start();
        var collected = new List<System.Diagnostics.Activity>();
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == "BBT.Workflow.Pipeline",
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a =>
            {
                if (a.TraceId != root.TraceId) return;
                lock (collected) collected.Add(a);
            }
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);

        var instanceId = Guid.NewGuid();
        SetupSnapshot(instanceId, InstanceStatus.Busy, hasActiveSubFlow: false);
        _admissionService
            .ClassifyKey(Arg.Any<Definitions.Workflow>(), "regular-transition")
            .Returns(AdmissionKind.Normal);

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", CreateInput(), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        var intake = System.Linq.Enumerable.Single(collected, a => a.DisplayName == "Transition.Intake");
        intake.GetTagItem(TelemetryConstants.TagNames.TransitionKey).ShouldBe("regular-transition");
        intake.GetTagItem(TelemetryConstants.TagNames.InstanceBusy).ShouldBe(true);
    }

    [Fact]
    public async Task TransitionAsync_BusySnapshot_Returns409WithoutLoadingAggregate()
    {
        var instanceId = Guid.NewGuid();
        SetupSnapshot(instanceId, InstanceStatus.Busy, hasActiveSubFlow: false);
        _admissionService
            .ClassifyKey(Arg.Any<Definitions.Workflow>(), "regular-transition")
            .Returns(AdmissionKind.Normal);

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", CreateInput(), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.InstanceBusy);

        // The whole point: the full aggregate (DataList + correlations) is never loaded.
        await _instanceRepository.DidNotReceive()
            .GetActiveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TransitionAsync_BusyWithActiveSubflow_FallsThroughToFullPath()
    {
        // Forward adayı — fast-fail devreye girmez. The proxy declines here (the substitute answers
        // null, as it does for a non-forwardable key), so the request runs on the parent.
        var instanceId = Guid.NewGuid();
        SetupSnapshot(instanceId, InstanceStatus.Busy, hasActiveSubFlow: true);
        await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", CreateInput(), CancellationToken.None);

        // "Falls through" now means the request reaches the execution service. The intake no
        // longer materializes the aggregate — the execution entry does, in its own scope.
        await _executionService.Received(1)
            .ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>());
        await _instanceRepository.DidNotReceive()
            .GetActiveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TransitionAsync_BusyWithExemptKind_FallsThroughToFullPath()
    {
        // cancel/exit/updateData Busy'de fast-fail'e takılmaz.
        var instanceId = Guid.NewGuid();
        SetupSnapshot(instanceId, InstanceStatus.Busy, hasActiveSubFlow: false);
        _admissionService
            .ClassifyKey(Arg.Any<Definitions.Workflow>(), "cancel")
            .Returns(AdmissionKind.BypassBusyCheck);
        await _service.TransitionAsync(
            instanceId.ToString(), "cancel", CreateInput(), CancellationToken.None);

        // "Falls through" now means the request reaches the execution service; the intake no
        // longer materializes the aggregate.
        await _executionService.Received(1)
            .ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TransitionAsync_ActiveSnapshot_FallsThroughToFullPath()
    {
        var instanceId = Guid.NewGuid();
        SetupSnapshot(instanceId, InstanceStatus.Active, hasActiveSubFlow: false);
        await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", CreateInput(), CancellationToken.None);

        // "Falls through" now means the request reaches the execution service. The intake no
        // longer materializes the aggregate — the execution entry does, in its own scope.
        await _executionService.Received(1)
            .ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>());
        await _instanceRepository.DidNotReceive()
            .GetActiveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        _admissionService.DidNotReceive()
            .ClassifyKey(Arg.Any<Definitions.Workflow>(), Arg.Any<string>());
    }

    [Fact]
    public async Task TransitionAsync_BusyLeafWithChainReservedClaim_FallsThroughToFullPath()
    {
        // Relay to the leaf from an OLDER-version parent (the receiving side is kept, deprecation
        // subflow-chain-reserve-claim): its accept already flipped this instance Busy as part of its
        // SubFlow chain reserve, so the Busy the fast-fail sees is the relay's own. Without the
        // exemption the forward 409s and the flow deadlocks at the leaf.
        var instanceId = Guid.NewGuid();
        SetupSnapshot(instanceId, InstanceStatus.Busy, hasActiveSubFlow: false);
        _admissionService
            .ClassifyKey(Arg.Any<Definitions.Workflow>(), "regular-transition")
            .Returns(AdmissionKind.Normal);

        var input = CreateInput();
        input.ChainReserved = true;

        await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", input, CancellationToken.None);

        // The claim exempts the relay from the Busy fast-fail, so the request reaches execution as
        // an owner re-entry — and marked as a relay, so the leaf still runs the x-storage swap on it.
        await _executionService.Received(1)
            .ExecuteTransitionAsync(
                Arg.Is<WorkflowExecutionContext>(c =>
                    c.IsPreReserved && c.SubflowChainReserved && c.ChainReservedRelay),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TransitionAsync_WithoutClaim_IsNotMarkedAsAChainReservedRelay()
    {
        var instanceId = Guid.NewGuid();
        SetupSnapshot(instanceId, InstanceStatus.Active, hasActiveSubFlow: false);
        _admissionService
            .ClassifyKey(Arg.Any<Definitions.Workflow>(), "regular-transition")
            .Returns(AdmissionKind.Normal);

        await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", CreateInput(), CancellationToken.None);

        await _executionService.Received(1)
            .ExecuteTransitionAsync(
                Arg.Is<WorkflowExecutionContext>(c =>
                    !c.IsPreReserved && !c.SubflowChainReserved && !c.ChainReservedRelay),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TransitionAsync_BusyLeafWithoutClaim_StillReturns409()
    {
        // The claim is the only thing that opens this door — a leaf Busy for its own reasons must
        // still reject, or the Busy-as-mutex guarantee is gone.
        var instanceId = Guid.NewGuid();
        SetupSnapshot(instanceId, InstanceStatus.Busy, hasActiveSubFlow: false);
        _admissionService
            .ClassifyKey(Arg.Any<Definitions.Workflow>(), "regular-transition")
            .Returns(AdmissionKind.Normal);

        var input = CreateInput();
        input.ChainReserved = false;

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", input, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.InstanceBusy);
    }

    [Fact]
    public async Task TransitionAsync_NoSnapshotRow_ReturnsInstanceNotFound()
    {
        // The intake resolves the identifier through the projection now, so the not-found answer
        // has to come from here — it used to fall out of the aggregate load.
        var instanceId = Guid.NewGuid();
        _instanceRepository
            .LoadForIntakeAsync(instanceId.ToString(), Arg.Any<CancellationToken>())
            .Returns((InstanceIntakeLoad?)null);

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", CreateInput(), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.InstanceNotFound);
        await _executionService.DidNotReceiveWithAnyArgs()
            .ExecuteTransitionAsync(default!, default);
    }

    [Theory]
    [InlineData("C")]
    [InlineData("F")]
    [InlineData("P")]
    public async Task TransitionAsync_TerminalInstance_IsRejectedBeforeDispatch(string statusCode)
    {
        // Completed, Faulted and Passive are all terminal for admission — the aggregate load used
        // to enforce that, so the projection path must enforce exactly the same set.
        var instanceId = Guid.NewGuid();
        SetupSnapshot(instanceId, InstanceStatus.FromCode(statusCode), hasActiveSubFlow: false);

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", CreateInput(), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.InstanceCompleted);
        await _executionService.DidNotReceiveWithAnyArgs()
            .ExecuteTransitionAsync(default!, default);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("CANCEL")]
    public async Task TransitionAsync_ReservedCancelOnAFaultedInstance_IsDispatched(string transitionKey)
    {
        // vnext#1252: the one way to close an instance a failed hop left Faulted when retrying it is not wanted.
        var instanceId = Guid.NewGuid();
        SetupSnapshot(instanceId, InstanceStatus.Faulted, hasActiveSubFlow: false);

        await _service.TransitionAsync(instanceId.ToString(), transitionKey, CreateInput(), CancellationToken.None);

        await _executionService.Received(1)
            .ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TransitionAsync_ReservedCancelOnAFaultedInstance_RunsInlineEvenWhenAsyncWasAsked()
    {
        // Queued, the cancel would be a job on a still-Faulted instance, and the fault's own late cleanup cancels
        // every active job of a Faulted instance — the caller got 202 and the instance stayed Faulted (vnext#1252).
        var instanceId = Guid.NewGuid();
        SetupSnapshot(instanceId, InstanceStatus.Faulted, hasActiveSubFlow: false);
        var asyncInput = new TransitionInput(Domain, Flow, new TransitionDataInput(null), sync: false)
        {
            Headers = new Dictionary<string, string?>(),
            RouteValues = new Dictionary<string, string?>()
        };

        await _service.TransitionAsync(instanceId.ToString(), "cancel", asyncInput, CancellationToken.None);

        await _executionService.Received(1).ExecuteTransitionAsync(
            Arg.Is<WorkflowExecutionContext>(c => c.Mode == ExecMode.Sync && c.CallerMode == ExecMode.Async),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TransitionAsync_AsyncCancelOnAnActiveInstance_StaysAsync()
    {
        var instanceId = Guid.NewGuid();
        SetupSnapshot(instanceId, InstanceStatus.Active, hasActiveSubFlow: false);
        var asyncInput = new TransitionInput(Domain, Flow, new TransitionDataInput(null), sync: false)
        {
            Headers = new Dictionary<string, string?>(),
            RouteValues = new Dictionary<string, string?>()
        };

        await _service.TransitionAsync(instanceId.ToString(), "cancel", asyncInput, CancellationToken.None);

        await _executionService.Received(1).ExecuteTransitionAsync(
            Arg.Is<WorkflowExecutionContext>(c => c.Mode == ExecMode.Async),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("C")]
    [InlineData("P")]
    public async Task TransitionAsync_ReservedCancelOnACompletedOrPassiveInstance_IsStillRejected(string statusCode)
    {
        var instanceId = Guid.NewGuid();
        SetupSnapshot(instanceId, InstanceStatus.FromCode(statusCode), hasActiveSubFlow: false);

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "cancel", CreateInput(), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.InstanceCompleted);
        await _executionService.DidNotReceiveWithAnyArgs()
            .ExecuteTransitionAsync(default!, default);
    }

    [Theory]
    [InlineData("exit")]
    [InlineData("update-parent-data")]
    public async Task TransitionAsync_OtherReservedKeysOnAFaultedInstance_AreStillRejected(string transitionKey)
    {
        var instanceId = Guid.NewGuid();
        SetupSnapshot(instanceId, InstanceStatus.Faulted, hasActiveSubFlow: false);

        var result = await _service.TransitionAsync(
            instanceId.ToString(), transitionKey, CreateInput(), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.InstanceCompleted);
    }

    [Fact]
    public async Task TransitionAsync_ProxiedAsync_ReturnsParentIdentityWithoutRunningTheParent()
    {
        // A parent with an active SubFlow proxies a forwardable key: no execution entry (no lock,
        // no Busy, no job) on the parent, and the answer is the parent's id with the child's status.
        var instanceId = Guid.NewGuid();
        SetupSnapshot(instanceId, InstanceStatus.Busy, hasActiveSubFlow: true);
        _proxyService
            .TryProxyAsync(Arg.Any<InstanceExecutionSnapshot>(), Arg.Any<Definitions.Workflow>(),
                "regular-transition", Arg.Any<TransitionInput>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Ok(new TransitionOutput
            {
                Id = instanceId, Status = InstanceStatus.Busy, ExecutedAsync = true
            }));

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", CreateInput(), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.Id.ShouldBe(instanceId);
        result.Value.Status.ShouldBe(InstanceStatus.Busy);
        result.Value.ExecutedAsync.ShouldBe(true);
        result.Value.Key.ShouldBe("key");
        await _executionService.DidNotReceiveWithAnyArgs().ExecuteTransitionAsync(default!, default);
        // Async: identity only — the parent aggregate is not read for an enriched body.
        await _instanceRepository.DidNotReceiveWithAnyArgs().FindByIdentifierAsReadOnlyAsync(default!, default);
    }

    [Fact]
    public async Task TransitionAsync_ProxiedSync_EnrichesFromTheParent()
    {
        var instanceId = Guid.NewGuid();
        SetupSnapshot(instanceId, InstanceStatus.Busy, hasActiveSubFlow: true);
        _proxyService
            .TryProxyAsync(Arg.Any<InstanceExecutionSnapshot>(), Arg.Any<Definitions.Workflow>(),
                "regular-transition", Arg.Any<TransitionInput>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Ok(new TransitionOutput
            {
                Id = instanceId, Status = InstanceStatus.Active, ExecutedAsync = false
            }));

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", CreateInput(), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.Status.ShouldBe(InstanceStatus.Active);
        await _executionService.DidNotReceiveWithAnyArgs().ExecuteTransitionAsync(default!, default);
        // The sync body is the parent's, as it was when the parent ran the forward itself.
        await _instanceRepository.Received(1)
            .FindByIdentifierAsReadOnlyAsync(instanceId.ToString(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TransitionAsync_ProxyError_IsReturnedAsIs()
    {
        var instanceId = Guid.NewGuid();
        SetupSnapshot(instanceId, InstanceStatus.Busy, hasActiveSubFlow: true);
        var childError = Error.Validation("Instance:999", "child said no");
        _proxyService
            .TryProxyAsync(Arg.Any<InstanceExecutionSnapshot>(), Arg.Any<Definitions.Workflow>(),
                "regular-transition", Arg.Any<TransitionInput>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Fail(childError));

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", CreateInput(), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe("Instance:999");
        await _executionService.DidNotReceiveWithAnyArgs().ExecuteTransitionAsync(default!, default);
    }

    [Fact]
    public async Task TransitionAsync_TerminalParent_IsNeverProxied()
    {
        var instanceId = Guid.NewGuid();
        SetupSnapshot(instanceId, InstanceStatus.Faulted, hasActiveSubFlow: true);

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", CreateInput(), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.InstanceCompleted);
        await _proxyService.DidNotReceiveWithAnyArgs()
            .TryProxyAsync(default!, default!, default!, default!, default);
    }

    /// <summary>
    /// vnext#1258: the app service is also called in-process (trigger/SubProcess/SubFlow tasks, event
    /// delivery, scheduled start, inside a TransitionJob) and must honour the token it is GIVEN — e.g. the
    /// job's own timeout. Detaching from a disconnected client happens only at the HTTP boundary (the
    /// controller), never here.
    /// </summary>
    [Fact]
    public async Task TransitionAsync_PassesTheCallersTokenThroughUnchanged()
    {
        var instanceId = Guid.NewGuid();
        SetupSnapshot(instanceId, InstanceStatus.Active, hasActiveSubFlow: false);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", CreateInput(), cts.Token);

        await _executionService.Received(1).ExecuteTransitionAsync(
            Arg.Any<WorkflowExecutionContext>(), cts.Token);
    }

    private void SetupSnapshot(Guid instanceId, InstanceStatus status, bool hasActiveSubFlow)
        => _instanceRepository
            .LoadForIntakeAsync(instanceId.ToString(), Arg.Any<CancellationToken>())
            .Returns(new InstanceIntakeLoad(new InstanceExecutionSnapshot(
                instanceId, "key", status, "state1", Flow, Version, hasActiveSubFlow), null));

    private static TransitionInput CreateInput()
        => new(Domain, Flow, new TransitionDataInput(null), sync: true)
        {
            Headers = new Dictionary<string, string?>(),
            RouteValues = new Dictionary<string, string?>()
        };

    private static Definitions.Workflow CreateWorkflow()
    {
        var workflow = Definitions.Workflow.Create();
        workflow.SetReference(new Reference(Flow, Domain, "sys-flows", Version));
        return workflow;
    }
}
