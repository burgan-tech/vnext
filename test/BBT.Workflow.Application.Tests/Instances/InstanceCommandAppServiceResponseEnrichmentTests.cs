using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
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
/// The sync response projection (<c>EnrichOutputCoreAsync</c>): it is one attributable phase
/// (<c>Instance.EnrichResponse</c>), runtime-internal child calls — sub-start and subflow
/// forward — skip it entirely because nothing reads what it produces, and the phase no longer
/// evaluates extensions or builds a script context for a workflow with no output mapping.
/// </summary>
public class InstanceCommandAppServiceResponseEnrichmentTests : IDisposable
{
    private const string Domain = "test-domain";
    private const string Flow = "test-flow";
    private const string Version = "1.0.0";

    private readonly IInstanceRepository _instanceRepository = Substitute.For<IInstanceRepository>();
    private readonly IComponentCacheStore _componentCacheStore = Substitute.For<IComponentCacheStore>();
    private readonly IWorkflowExecutionService _executionService = Substitute.For<IWorkflowExecutionService>();
    private readonly IScriptContextFactory _scriptContextFactory = Substitute.For<IScriptContextFactory>();
    private readonly InstanceCommandAppService _service;
    private readonly IServiceProvider _ambient;
    private readonly IServiceProvider? _previousAmbient;

    public InstanceCommandAppServiceResponseEnrichmentTests()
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
            transitionAdmissionService: Substitute.For<ITransitionAdmissionService>(),
            representationEtagService: Substitute.For<IRepresentationEtagService>(),
            instanceDataReadService: new BBT.Workflow.Instances.InstanceDataReadService(Substitute.For<ISchemaFieldFilterService>()),
            scriptContextFactory: _scriptContextFactory,
            timerEvaluator: Substitute.For<ITimerEvaluator>(),
            transitionAuthorizationManager: Substitute.For<ITransitionAuthorizationManager>(),
            cancellationService: Substitute.For<IInstanceCancellationService>(),
            longPollAckResumeService: Substitute.For<ILongPollAckResumeService>(),
            instanceCommandGateway: Substitute.For<IInstanceCommandGateway>(),
            workflowOutputMappingService: Substitute.For<IWorkflowOutputMappingService>(),
            fileOffloadService: BBT.Workflow.Application.Files.FileTestDoubles.PassThroughOffload(),
            rawBodyProvider: Substitute.For<BBT.Workflow.Scripting.IRequestRawBodyProvider>(),
            subflowProxyService: Substitute.For<BBT.Workflow.SubFlow.ISubflowProxyService>(),
            logger: Substitute.For<ILogger<InstanceCommandAppService>>());
    }

    public void Dispose()
    {
        AmbientServiceProvider.Current = _previousAmbient;
        (_ambient as IDisposable)?.Dispose();
    }

    [Fact]
    public async Task TransitionAsync_SyncRequest_ProjectsTheResponseUnderAnEnrichSpan()
    {
        using var root = StartRoot();
        var collected = Listen(root);
        var instanceId = Guid.NewGuid();
        SetupActiveSnapshot(instanceId);
        SetupExecution(instanceId);
        // No PipelineInstance on the output and no row on the read-only reload: the projection
        // takes its early exit, which is enough to pin the span and its source tag.
        _instanceRepository.FindByIdentifierAsReadOnlyAsync(instanceId.ToString(), Arg.Any<CancellationToken>())
            .Returns((Instance?)null);

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", CreateInput(sync: true), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        var enrich = collected.Single(a => a.DisplayName == "Instance.EnrichResponse");
        enrich.GetTagItem(TelemetryConstants.TagNames.InstanceId).ShouldBe(instanceId.ToString());
        enrich.GetTagItem(TelemetryConstants.TagNames.Flow).ShouldBe(Flow);
        enrich.GetTagItem(TelemetryConstants.TagNames.EnrichSource).ShouldBe("reload");
        await _instanceRepository.Received(1)
            .FindByIdentifierAsReadOnlyAsync(instanceId.ToString(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TransitionAsync_SyncRequestWithSuppression_SkipsTheProjectionEntirely()
    {
        using var root = StartRoot();
        var collected = Listen(root);
        var instanceId = Guid.NewGuid();
        SetupActiveSnapshot(instanceId);
        SetupExecution(instanceId);
        var input = CreateInput(sync: true);
        input.SuppressResponseEnrichment = true;

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", input, CancellationToken.None);

        // Still a sync call — the caller awaited the pipeline — but the response is identity-only.
        result.IsSuccess.ShouldBeTrue();
        result.Value!.Id.ShouldBe(instanceId);
        result.Value.Key.ShouldBe("key");
        result.Value.Status.ShouldBe(InstanceStatus.Active);
        result.Value.Attributes.ShouldBeNull();
        result.Value.Extensions.ShouldBeNull();
        collected.ShouldNotContain(a => a.DisplayName == "Instance.EnrichResponse");
        await _instanceRepository.DidNotReceiveWithAnyArgs()
            .FindByIdentifierAsReadOnlyAsync(default!, default);
    }

    [Fact]
    public async Task TransitionAsync_SyncRequest_ReturnsAnEmptyExtensionsMapWithoutEvaluatingAnything()
    {
        using var root = StartRoot();
        var instanceId = Guid.NewGuid();
        SetupActiveSnapshot(instanceId);
        SetupExecution(instanceId);
        SetupReload(instanceId);

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", CreateInput(sync: true), CancellationToken.None);

        // The key survives so the response shape does not change, but it is always empty:
        // extensions are enrichment and belong to the read surfaces, not to a write response.
        result.IsSuccess.ShouldBeTrue();
        result.Value!.Extensions.ShouldNotBeNull();
        result.Value.Extensions!.ShouldBeEmpty();
    }

    [Fact]
    public async Task TransitionAsync_SyncRequestOnAWorkflowWithNoOutputScript_BuildsNoScriptContext()
    {
        using var root = StartRoot();
        var instanceId = Guid.NewGuid();
        SetupActiveSnapshot(instanceId);
        SetupExecution(instanceId);
        SetupReload(instanceId);

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", CreateInput(sync: true), CancellationToken.None);

        // Extensions were the only other consumer of the projection's ScriptContext. With them
        // gone, a workflow without an output mapping must not pay for one — building it
        // serializes the instance's whole latest data.
        result.IsSuccess.ShouldBeTrue();
        _scriptContextFactory.DidNotReceiveWithAnyArgs().NewBuilder(default!);
    }

    [Fact]
    public async Task TransitionAsync_AsyncRequest_NeverProjects()
    {
        using var root = StartRoot();
        var collected = Listen(root);
        var instanceId = Guid.NewGuid();
        SetupActiveSnapshot(instanceId);
        SetupExecution(instanceId);

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", CreateInput(sync: false), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        collected.ShouldNotContain(a => a.DisplayName == "Instance.EnrichResponse");
        await _instanceRepository.DidNotReceiveWithAnyArgs()
            .FindByIdentifierAsReadOnlyAsync(default!, default);
    }

    [Fact]
    public async Task TransitionAsync_SyncRequest_CarriesTheInstanceStateFromTheProjection()
    {
        var instanceId = Guid.NewGuid();
        SetupActiveSnapshot(instanceId);
        SetupExecution(instanceId);
        _instanceRepository.FindByIdentifierAsReadOnlyAsync(instanceId.ToString(), Arg.Any<CancellationToken>())
            .Returns(InstanceAt(instanceId, "otp-waiting"));

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", CreateInput(sync: true), CancellationToken.None);

        // vnext#1182: the state rides with the status, from the instance the projection already holds.
        result.IsSuccess.ShouldBeTrue();
        result.Value!.CurrentState.ShouldBe("otp-waiting");
        result.Value.EffectiveState.ShouldBe("otp-waiting");
        await _instanceRepository.Received(1)
            .FindByIdentifierAsReadOnlyAsync(instanceId.ToString(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TransitionAsync_SyncRequestWithSuppression_CarriesTheStateWithoutAnyRead()
    {
        var instanceId = Guid.NewGuid();
        SetupActiveSnapshot(instanceId);
        _executionService
            .ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Ok(new TransitionOutput
            {
                Id = instanceId,
                Status = InstanceStatus.Active,
                PipelineInstance = InstanceAt(instanceId, "approved")
            }));
        var input = CreateInput(sync: true);
        input.SuppressResponseEnrichment = true;

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", input, CancellationToken.None);

        // Identity-only stays identity-only in cost: the state comes off the pipeline's instance.
        result.IsSuccess.ShouldBeTrue();
        result.Value!.CurrentState.ShouldBe("approved");
        result.Value.EffectiveState.ShouldBe("approved");
        result.Value.Attributes.ShouldBeNull();
        await _instanceRepository.DidNotReceiveWithAnyArgs()
            .FindByIdentifierAsReadOnlyAsync(default!, default);
    }

    [Fact]
    public async Task TransitionAsync_AsyncRequest_CarriesNoState()
    {
        var instanceId = Guid.NewGuid();
        SetupActiveSnapshot(instanceId);
        _executionService
            .ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Ok(new TransitionOutput
            {
                Id = instanceId,
                Status = InstanceStatus.Busy,
                PipelineInstance = InstanceAt(instanceId, "approved")
            }));
        var input = CreateInput(sync: false);
        input.SuppressResponseEnrichment = true;

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", input, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.CurrentState.ShouldBeNull();
        result.Value.EffectiveState.ShouldBeNull();
    }

    [Fact]
    public async Task TransitionAsync_SyncRequest_TellsTheRunnerItRereadsTheInstance()
    {
        var instanceId = Guid.NewGuid();
        SetupActiveSnapshot(instanceId);
        SetupExecution(instanceId);
        SetupReload(instanceId);

        await _service.TransitionAsync(instanceId.ToString(), "regular-transition", CreateInput(sync: true), CancellationToken.None);

        await _executionService.Received(1).ExecuteTransitionAsync(
            Arg.Is<WorkflowExecutionContext>(c => c.ResponseRereadsInstance), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task TransitionAsync_AsyncOrIdentityOnlyRequest_DoesNotClaimToRereadTheInstance(bool sync, bool suppress)
    {
        var instanceId = Guid.NewGuid();
        SetupActiveSnapshot(instanceId);
        SetupExecution(instanceId);
        var input = CreateInput(sync: sync);
        input.SuppressResponseEnrichment = suppress;

        await _service.TransitionAsync(instanceId.ToString(), "regular-transition", input, CancellationToken.None);

        await _executionService.Received(1).ExecuteTransitionAsync(
            Arg.Is<WorkflowExecutionContext>(c => !c.ResponseRereadsInstance), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TransitionAsync_SkippedSettlement_TakesTheStatusFromTheResponseRead()
    {
        // Client settle skip: the runner skipped a settlement that could not write and handed back a
        // placeholder Busy; the enrichment's re-read is the authoritative status — here the parent an inline
        // child already resumed to Active, which the usual rule (Busy → only Completed) would never surface.
        var instanceId = Guid.NewGuid();
        SetupActiveSnapshot(instanceId);
        _executionService
            .ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Ok(new TransitionOutput
            {
                Id = instanceId,
                Status = InstanceStatus.Busy,
                StatusFromResponseRead = true
            }));
        var reloaded = InstanceAt(instanceId, "approved");
        reloaded.Active();
        _instanceRepository.FindByIdentifierAsReadOnlyAsync(instanceId.ToString(), Arg.Any<CancellationToken>())
            .Returns(reloaded);

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", CreateInput(sync: true), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.Status.ShouldBe(InstanceStatus.Active);
        result.Value.CurrentState.ShouldBe("approved");
    }

    [Fact]
    public async Task TransitionAsync_BusyOutputWithoutTheFlag_KeepsTheUsualStatusRule()
    {
        // Every other output is untouched: Busy is corrected only to Completed, never to Active.
        var instanceId = Guid.NewGuid();
        SetupActiveSnapshot(instanceId);
        _executionService
            .ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Ok(new TransitionOutput { Id = instanceId, Status = InstanceStatus.Busy }));
        var reloaded = InstanceAt(instanceId, "approved");
        reloaded.Active();
        _instanceRepository.FindByIdentifierAsReadOnlyAsync(instanceId.ToString(), Arg.Any<CancellationToken>())
            .Returns(reloaded);

        var result = await _service.TransitionAsync(
            instanceId.ToString(), "regular-transition", CreateInput(sync: true), CancellationToken.None);

        result.Value!.Status.ShouldBe(InstanceStatus.Busy);
    }

    private static Instance InstanceAt(Guid instanceId, string state)
    {
        var instance = Instance.Create(instanceId, Flow, Version, "key");
        instance.ChangeState(State.Create(state, StateType.Intermediate, StateSubType.None, "Patch"));
        return instance;
    }

    private void SetupActiveSnapshot(Guid instanceId)
        => _instanceRepository
            .LoadForIntakeAsync(instanceId.ToString(), Arg.Any<CancellationToken>())
            .Returns(new InstanceIntakeLoad(new InstanceExecutionSnapshot(
                instanceId, "key", InstanceStatus.Active, "state1", Flow, Version, false), null));

    private void SetupReload(Guid instanceId)
        => _instanceRepository
            .FindByIdentifierAsReadOnlyAsync(instanceId.ToString(), Arg.Any<CancellationToken>())
            .Returns(Instance.Create(instanceId, Flow, Version, "key"));

    private void SetupExecution(Guid instanceId)
        => _executionService
            .ExecuteTransitionAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Ok(new TransitionOutput
            {
                Id = instanceId,
                Status = InstanceStatus.Active
            }));

    private static Activity StartRoot()
    {
        var root = new Activity("enrich-test-root");
        root.SetIdFormat(ActivityIdFormat.W3C);
        root.Start();
        return root;
    }

    private static List<Activity> Listen(Activity root)
    {
        var collected = new List<Activity>();
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "BBT.Workflow.Pipeline",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a =>
            {
                if (a.TraceId != root.TraceId) return;
                lock (collected) collected.Add(a);
            }
        };
        ActivitySource.AddActivityListener(listener);
        return collected;
    }

    private static TransitionInput CreateInput(bool sync)
        => new(Domain, Flow, new TransitionDataInput(null), sync)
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
