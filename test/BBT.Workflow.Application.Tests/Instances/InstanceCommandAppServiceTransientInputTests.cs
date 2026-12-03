using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.BackgroundJob;
using BBT.Aether.DependencyInjection;
using BBT.Aether.Guids;
using BBT.Aether.Results;
using BBT.Aether.Uow;
using BBT.Workflow.Authorization;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.Schemas;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.LongPoll;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.Services;
using BBT.Workflow.Execution.Transitions.Services;
using BBT.Workflow.Execution.Validation;
using BBT.Workflow.Files;
using BBT.Workflow.Gateway;
using BBT.Workflow.Headers;
using BBT.Workflow.Logging;
using BBT.Workflow.RepresentationEtag;
using BBT.Workflow.Runtime;
using BBT.Workflow.Scripting;
using BBT.Workflow.Shared;
using BBT.Workflow.Tasks.Evaluation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Instances;

/// <summary>
/// vnext#1237 in <see cref="InstanceCommandAppService"/>: a transition or a start transition that declares
/// <c>transientInput</c> always runs synchronously (a queued request is stored with its body) — whatever the caller asked,
/// the definition's <c>executionType</c> said, or the relaying parent resolved — and the declaring start validates through
/// the payload-returning variant, continues with the admitted payload and hands the values to the start mapping and the
/// start hop in memory.
/// </summary>
public sealed class InstanceCommandAppServiceTransientInputTests : IDisposable
{
    private const string Domain = "test-domain";
    private const string Flow = "test-flow";
    private const string Version = "1.0.0";
    private const string Secret = "VALUE-1234";

    private readonly IInstanceRepository _instanceRepository = Substitute.For<IInstanceRepository>();
    private readonly IComponentCacheStore _componentCacheStore = Substitute.For<IComponentCacheStore>();
    private readonly IWorkflowExecutionService _execution = Substitute.For<IWorkflowExecutionService>();
    private readonly ITransitionValidationService _validation = Substitute.For<ITransitionValidationService>();
    private readonly ITransitionDataMapper _mapper = Substitute.For<ITransitionDataMapper>();
    private readonly InstanceCommandAppService _service;
    private readonly IServiceProvider _ambient;
    private readonly IServiceProvider? _previousAmbient;
    private readonly List<string> _order = [];
    private WorkflowExecutionContext? _captured;
    private TransientInputValues? _mappedWith;
    private object? _mappedPayload;

    public InstanceCommandAppServiceTransientInputTests()
    {
        var uowManager = Substitute.For<IUnitOfWorkManager>();
        uowManager.BeginAsync(Arg.Any<UnitOfWorkOptions>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Substitute.For<IUnitOfWork>()));
        uowManager.Begin(Arg.Any<UnitOfWorkOptions>()).Returns(Substitute.For<IUnitOfWork>());
        var services = new ServiceCollection();
        services.AddSingleton(uowManager);
        services.AddSingleton<ILazyServiceProvider>(sp => new LazyServiceProvider(sp));
        _ambient = services.BuildServiceProvider();
        _previousAmbient = AmbientServiceProvider.Current;
        AmbientServiceProvider.Current = _ambient;

        _execution
            .ExecuteTransitionAsync(Arg.Do<WorkflowExecutionContext>(c => _captured = c), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Ok(new TransitionOutput { Id = Guid.NewGuid(), Status = InstanceStatus.Active }));
        _instanceRepository.InsertAsync(default!, default, default)
            .ReturnsForAnyArgs(ci => { _order.Add("insert"); return ci.Arg<Instance>(); });
        _mapper.MapTransitionDataAsync(default, default, default!, default!, default, default, default, default, default)
            .ReturnsForAnyArgs(ci =>
            {
                _order.Add("map");
                _mappedPayload = ci.ArgAt<object?>(0);
                _mappedWith = ci.ArgAt<TransientInputValues?>(8);
                return Result<object?>.Ok(ci.ArgAt<object?>(0));
            });

        var offload = Substitute.For<IFileOffloadService>();
        offload.GetFieldsAsync(default!, default).ReturnsForAnyArgs(Result<IReadOnlyList<FileStorageField>>.Ok([]));

        _service = new InstanceCommandAppService(
            serviceProvider: _ambient,
            runtimeInfoProvider: Substitute.For<IRuntimeInfoProvider>(),
            workflowExecutionService: _execution,
            componentCacheStore: _componentCacheStore,
            instanceRepository: _instanceRepository,
            instanceDataWriteService: Substitute.For<IInstanceDataWriteService>(),
            instanceJobRepository: Substitute.For<IInstanceJobRepository>(),
            backgroundJobService: Substitute.For<IBackgroundJobService>(),
            guidGenerator: Substitute.For<IGuidGenerator>(),
            headerService: Substitute.For<IHeaderService>(),
            transitionDataMapper: _mapper,
            transitionValidationService: _validation,
            transitionAdmissionService: Substitute.For<ITransitionAdmissionService>(),
            representationEtagService: Substitute.For<IRepresentationEtagService>(),
            instanceDataReadService: new InstanceDataReadService(Substitute.For<ISchemaFieldFilterService>()),
            scriptContextFactory: Substitute.For<IScriptContextFactory>(),
            timerEvaluator: Substitute.For<ITimerEvaluator>(),
            transitionAuthorizationManager: Substitute.For<ITransitionAuthorizationManager>(),
            cancellationService: Substitute.For<IInstanceCancellationService>(),
            longPollAckResumeService: Substitute.For<ILongPollAckResumeService>(),
            instanceCommandGateway: Substitute.For<IInstanceCommandGateway>(),
            workflowOutputMappingService: Substitute.For<IWorkflowOutputMappingService>(),
            fileOffloadService: offload,
            rawBodyProvider: Substitute.For<IRequestRawBodyProvider>(),
            subflowProxyService: Substitute.For<BBT.Workflow.SubFlow.ISubflowProxyService>(),
            logger: Substitute.For<ILogger<InstanceCommandAppService>>());
    }

    public void Dispose()
    {
        AmbientServiceProvider.Current = _previousAmbient;
        (_ambient as IDisposable)?.Dispose();
    }

    // ---- transitions --------------------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData("A")] // a definition published before the rule required "S"
    [InlineData("S")]
    public async Task ADeclaringTransition_RunsSync_ForAnAsyncCaller(string? executionType)
    {
        SetupInstance(FlowWithTransition("go", executionType, declares: true));

        await _service.TransitionAsync(Guid.NewGuid().ToString(), "go", Input(sync: false), CancellationToken.None);

        _captured!.Mode.ShouldBe(ExecMode.Sync);
        _captured.CallerMode.ShouldBe(ExecMode.Async, "the caller's own ask is kept for the response shape");
    }

    [Fact]
    public async Task ADeclaringTransition_RelayedByAnAsyncParent_RunsSync()
    {
        // The SubFlow proxy resolves the mode on the parent, whose definition does not know the child's transition, and
        // relays it with SuppressResponseEnrichment: the leaf still runs the declaring transition synchronously.
        SetupInstance(FlowWithTransition("go", executionType: null, declares: true));
        var relay = new TransitionInput(Domain, Flow, null, sync: false) { SuppressResponseEnrichment = true };

        await _service.TransitionAsync(Guid.NewGuid().ToString(), "go", relay, CancellationToken.None);

        _captured!.Mode.ShouldBe(ExecMode.Sync);
    }

    [Fact]
    public async Task AnOrdinaryRelay_KeepsTheParentsMode()
    {
        SetupInstance(FlowWithTransition("go", executionType: null, declares: false));
        var relay = new TransitionInput(Domain, Flow, null, sync: false) { SuppressResponseEnrichment = true };

        await _service.TransitionAsync(Guid.NewGuid().ToString(), "go", relay, CancellationToken.None);

        _captured!.Mode.ShouldBe(ExecMode.Async);
    }

    [Fact]
    public async Task AnOrdinaryTransition_KeepsTheCallersMode()
    {
        SetupInstance(FlowWithTransition("go", executionType: null, declares: false));

        await _service.TransitionAsync(Guid.NewGuid().ToString(), "go", Input(sync: false), CancellationToken.None);

        _captured!.Mode.ShouldBe(ExecMode.Async);
    }

    // ---- start --------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeclaringStart_ContinuesWithTheAdmittedPayload_AndHandsTheValuesOn(bool trusted)
    {
        var workflow = FlowWithDeclaringStart(declares: true);
        SetupFlow(workflow);
        var values = new TransientInputValues(new Dictionary<string, string> { ["password"] = Secret });
        var admitted = JsonDocument.Parse("""{"userName":"ali"}""").RootElement.Clone();
        _validation.ValidateStartTransitionPayloadAsync(default!, default)
            .ReturnsForAnyArgs(_ =>
            {
                _order.Add("validate");
                return Result<StartPayloadAdmission>.Ok(new StartPayloadAdmission(admitted, values));
            });
        var input = StartInput(sync: false);
        input.TrustedPayload = trusted;

        var result = await _service.StartAsync(input, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Message);
        _order.ShouldBe(["validate", "insert", "map"]);
        await _validation.Received(1).ValidateStartTransitionPayloadAsync(
            Arg.Is<StartPayloadValidation>(r =>
                ((JsonElement)r.Data!).GetRawText().Contains(Secret) && r.TrustedPayload == trusted),
            Arg.Any<CancellationToken>());
        await _validation.DidNotReceiveWithAnyArgs().ValidateStartTransitionAsync(default!, default!, default!, default, default!, default, default);
        input.Instance.Attributes!.Value.GetRawText().ShouldBe(admitted.GetRawText());
        ((JsonElement)_mappedPayload!).GetRawText().ShouldNotContain(Secret);
        _mappedWith.ShouldBeSameAs(values, "the start mapping reads the values");
        _captured!.TransientInput.ShouldBeSameAs(values, "the start hop reads the values");
        _captured.Data!.Attributes!.Value.GetRawText().ShouldNotContain(Secret);
        _captured.Mode.ShouldBe(ExecMode.Sync, "a declaring start always runs synchronously");
        _captured.CallerMode.ShouldBe(ExecMode.Async);
        _captured.TrustedPayload.ShouldBe(trusted);
    }

    [Fact]
    public async Task ADeclaringStartWhoseMappingFails_DropsTheValues_AndRunsNoHop()
    {
        SetupFlow(FlowWithDeclaringStart(declares: true));
        var values = new TransientInputValues(new Dictionary<string, string> { ["password"] = Secret });
        _validation.ValidateStartTransitionPayloadAsync(default!, default)
            .ReturnsForAnyArgs(Result<StartPayloadAdmission>.Ok(new StartPayloadAdmission(
                JsonDocument.Parse("""{"userName":"ali"}""").RootElement.Clone(), values)));
        _mapper.MapTransitionDataAsync(default, default, default!, default!, default, default, default, default, default)
            .ReturnsForAnyArgs(Result<object?>.Fail(Error.Failure("Execution:200002", TransientInputDiagnostics.WithheldText)));

        var result = await _service.StartAsync(StartInput(sync: true), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        values.Count.ShouldBe(0, "no start hop will run to drop them");
        await _execution.DidNotReceiveWithAnyArgs().ExecuteTransitionAsync(default!, default);
    }

    [Fact]
    public async Task ADeclaringStart_RelayedAsync_StillRunsSync()
    {
        SetupFlow(FlowWithDeclaringStart(declares: true));
        _validation.ValidateStartTransitionPayloadAsync(default!, default)
            .ReturnsForAnyArgs(Result<StartPayloadAdmission>.Ok(new StartPayloadAdmission(null, TransientInputValues.Empty)));
        var input = StartInput(sync: false);
        input.SuppressResponseEnrichment = true;

        await _service.StartAsync(input, CancellationToken.None);

        _captured!.Mode.ShouldBe(ExecMode.Sync);
    }

    [Fact]
    public async Task ADeclaringStartRefusedByValidation_CreatesNoInstance()
    {
        SetupFlow(FlowWithDeclaringStart(declares: true));
        _validation.ValidateStartTransitionPayloadAsync(default!, default)
            .ReturnsForAnyArgs(Result<StartPayloadAdmission>.Fail(WorkflowErrors.TransientInputNotString("start", "password")));

        var result = await _service.StartAsync(StartInput(sync: true), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.TransientInputNotString);
        await _instanceRepository.DidNotReceiveWithAnyArgs().InsertAsync(default!, default, default);
        await _execution.DidNotReceiveWithAnyArgs().ExecuteTransitionAsync(default!, default);
    }

    [Fact]
    public async Task AnOrdinaryStart_KeepsThePlainValidation_AndCarriesNoValues()
    {
        SetupFlow(FlowWithDeclaringStart(declares: false));
        _validation.ValidateStartTransitionAsync(default!, default!, default!, default, default!, default, default)
            .ReturnsForAnyArgs(Result.Ok());
        var input = StartInput(sync: false);

        await _service.StartAsync(input, CancellationToken.None);

        await _validation.DidNotReceiveWithAnyArgs()
            .ValidateStartTransitionPayloadAsync(default!, default);
        input.Instance.Attributes!.Value.GetRawText().ShouldContain(Secret, Case.Sensitive, "nothing declared, nothing taken out");
        _mappedWith.ShouldBeNull();
        _captured!.TransientInput.ShouldBeNull();
        _captured.Mode.ShouldBe(ExecMode.Async);
    }

    // ---- helpers ------------------------------------------------------------------------------

    private void SetupInstance(Definitions.Workflow workflow)
    {
        _instanceRepository
            .GetExecutionSnapshotAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new InstanceExecutionSnapshot(
                Guid.NewGuid(), "k", InstanceStatus.Active, "s1", Flow, Version, HasActiveSubFlow: false));
        SetupFlow(workflow);
    }

    private void SetupFlow(Definitions.Workflow workflow)
        => _componentCacheStore
            .GetFlowAsync(Domain, Flow, Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Result<Definitions.Workflow>.Ok(workflow));

    private static Definitions.Workflow FlowWithTransition(string key, string? executionType, bool declares)
    {
        var workflow = Definitions.Workflow.Create();
        workflow.SetReference(new Reference(Flow, Domain, "sys-flows", Version));
        workflow.SetStartTransition(Transition.Create("start", null, "s1", TriggerType.Manual, "Patch"));
        workflow.AddSharedTransition(DeserializeTransition(key, "s1", executionType, declares));
        return workflow;
    }

    private static Definitions.Workflow FlowWithDeclaringStart(bool declares)
    {
        var workflow = Definitions.Workflow.Create();
        workflow.SetReference(new Reference(Flow, Domain, "sys-flows", Version));
        workflow.SetType("F");
        workflow.SetStartTransition(DeserializeTransition("start", "s1", declares ? "S" : null, declares));
        return workflow;
    }

    private static Transition DeserializeTransition(string key, string target, string? executionType, bool declares)
    {
        var execution = executionType is null ? string.Empty : $"\"executionType\": \"{executionType}\",";
        var transient = declares ? "\"transientInput\": [\"password\"]," : string.Empty;
        var json = $$"""
        {
            "key": "{{key}}", "from": null, "target": "{{target}}", "triggerType": "manual",
            {{execution}} {{transient}}
            "versionStrategy": "Patch", "labels": [], "onExecutionTasks": []
        }
        """;
        return JsonSerializer.Deserialize<Transition>(json, JsonSerializerConstants.JsonOptions)!;
    }

    private static TransitionInput Input(bool sync) => new(Domain, Flow, null, sync);

    private static StartInstanceInput StartInput(bool sync)
        => new(Domain, Flow, Version)
        {
            Instance = new CreateInstanceInput
            {
                Key = "k-" + Guid.NewGuid(),
                Attributes = JsonDocument.Parse($$"""{"userName":"ali","password":"{{Secret}}"}""").RootElement.Clone()
            },
            StrictIdempotency = true,
            Sync = sync
        };
}
