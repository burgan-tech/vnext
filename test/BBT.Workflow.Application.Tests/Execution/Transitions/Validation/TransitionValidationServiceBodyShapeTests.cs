using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Results;
using BBT.Workflow.Authorization;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.Policies;
using BBT.Workflow.Definitions.Specifications;
using BBT.Workflow.Execution.Transitions;
using BBT.Workflow.Instances;
using BBT.Workflow.Runtime;
using BBT.Workflow.Scripting;
using BBT.Workflow.Shared;
using BBT.Workflow.Validation;
using BBT.Workflow.Versions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Execution.Validation;

/// <summary>
/// Instance data is a JSON object a request body is merged into key by key. A body that is an array, a string, a number
/// or a boolean has no keys: before this guard the write funnel stored it as the WHOLE document (every field the instance
/// had was gone), or faulted the instance under a master schema. Intake now refuses it with a 400 before anything else
/// runs, unless the transition's mapping turns it into the object it writes.
/// </summary>
public class TransitionValidationServiceBodyShapeTests
{
    private readonly ITransitionSpecification _policy = Substitute.For<ITransitionSpecification>();
    private readonly IJsonSchemaValidator _schemaValidator = Substitute.For<IJsonSchemaValidator>();
    private readonly ITransitionSchemaResolver _schemaResolver = Substitute.For<ITransitionSchemaResolver>();
    private readonly IInstanceDataWriteService _dataWriteService = Substitute.For<IInstanceDataWriteService>();
    private readonly TransitionValidationService _service;

    public TransitionValidationServiceBodyShapeTests()
    {
        _policy.IsApplicable(default!).ReturnsForAnyArgs(true);
        _policy.IsSatisfiedBy(default!).ReturnsForAnyArgs(Result.Ok());
        _dataWriteService.PreviewAppendAsync(default!, default!, default!, default, default).ReturnsForAnyArgs(Result.Ok());
        _schemaResolver.ResolveAsync(default!, default!, default!, default, default)
            .ReturnsForAnyArgs(Task.FromResult(Result<Reference?>.Ok(null)));

        _service = new TransitionValidationService(
            new TransitionExecutionPolicy(new CompositeTransitionSpecification(
                [_policy], Substitute.For<ILogger<CompositeTransitionSpecification>>())),
            _schemaValidator,
            Substitute.For<IComponentCacheStore>(),
            Substitute.For<IVersionRegistryWriteGuard>(),
            _schemaResolver,
            Substitute.For<ISchemaFieldFilterService>(),
            _dataWriteService);
    }

    [Theory]
    [InlineData("[1, 2, 3]", "array")]
    [InlineData("[]", "array")]
    [InlineData("[{\"name\": \"x\"}]", "array")]
    [InlineData("\"text\"", "string")]
    [InlineData("42", "number")]
    [InlineData("true", "boolean")]
    [InlineData("false", "boolean")]
    public async Task ANonObjectBody_ForATransitionWithoutAMapping_IsRefusedWithTheKindOnly(string body, string kind)
    {
        var result = await _service.ValidateAsync(CreateContext(body), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.InstanceDataNotAnObject);
        result.Error.Message!.ShouldContain($"a JSON {kind}");
        result.Error.Message!.ShouldNotContain("name"); // the kind is named, never the content
        result.Error.Target.ShouldBe("attributes");
    }

    [Fact]
    public async Task TheRefusal_ComesBeforeTheSchemaThePolicyAndTheMasterSchemaPreview()
    {
        var result = await _service.ValidateAsync(CreateContext("[1, 2, 3]"), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        await _schemaResolver.DidNotReceiveWithAnyArgs().ResolveAsync(default!, default!, default!, default, default);
        _policy.DidNotReceiveWithAnyArgs().IsSatisfiedBy(default!);
        await _dataWriteService.DidNotReceiveWithAnyArgs().PreviewAppendAsync(default!, default!, default!, default, default);
    }

    [Theory]
    [InlineData("{ \"name\": \"Ali\" }")]
    [InlineData("{}")]
    [InlineData("null")]
    public async Task AnObjectOrNullBody_Passes(string body)
        => (await _service.ValidateAsync(CreateContext(body), CancellationToken.None)).IsSuccess.ShouldBeTrue();

    [Fact]
    public async Task NoBody_Passes()
        => (await _service.ValidateAsync(CreateContext(null), CancellationToken.None)).IsSuccess.ShouldBeTrue();

    [Theory]
    [InlineData("[1, 2, 3]")]
    [InlineData("\"text\"")]
    public async Task ATransitionWithAMappingScript_TakesAnyJson(string body)
    {
        var transition = Transition.Create("edit", null, "state1", TriggerType.Manual, VersionStrategy.IncreasePatch.Code);
        transition.SetMapping(new ScriptCode("./src/Map.csx", "Y2xhc3MgTWFwIHt9"));

        (await _service.ValidateAsync(CreateContext(body, transition), CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task ATransitionWithADeclarativeOutputBlock_TakesAnyJson()
    {
        var transition = JsonSerializer.Deserialize<Transition>(
            """{ "key": "edit", "target": "state1", "triggerType": 0, "versionStrategy": "Patch", "output": { "set": { "count": "1" } } }""",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        transition.HasDataMapping.ShouldBeTrue();

        (await _service.ValidateAsync(CreateContext("[1, 2, 3]", transition), CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    [Theory]
    [InlineData(TriggerType.Automatic)]
    [InlineData(TriggerType.Scheduled)]
    [InlineData(TriggerType.Event)]
    public async Task EveryTrigger_IsGuarded(TriggerType trigger)
    {
        // An event mapping (or any runtime caller) handing an array to an unmapped transition would wipe the data the same way.
        var result = await _service.ValidateAsync(CreateContext("[1, 2, 3]", trigger: trigger), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.InstanceDataNotAnObject);
    }

    [Fact]
    public async Task AStart_WithANonObjectBody_IsRefusedBeforeTheInstanceIsPersisted()
    {
        var workflow = CreateWorkflow();
        var instance = Instance.Create(Guid.NewGuid(), "test-workflow", "1.0.0", "test-workflow");
        var runtime = Substitute.For<IRuntimeInfoProvider>();
        runtime.Domain.Returns("test-domain");

        var result = await _service.ValidateStartTransitionAsync(
            workflow, instance, workflow.StartTransition, JsonSerializer.Deserialize<JsonElement>("[1, 2, 3]"), runtime);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.InstanceDataNotAnObject);
    }

    [Fact]
    public async Task AStart_WithAnObjectBody_Passes()
    {
        var workflow = CreateWorkflow();
        var instance = Instance.Create(Guid.NewGuid(), "test-workflow", "1.0.0", "test-workflow");
        var runtime = Substitute.For<IRuntimeInfoProvider>();
        runtime.Domain.Returns("test-domain");

        var result = await _service.ValidateStartTransitionAsync(
            workflow, instance, workflow.StartTransition, JsonSerializer.Deserialize<JsonElement>("""{ "name": "Ali" }"""), runtime);

        result.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task AManualRequestTheParentRelaysToItsActiveSubFlow_IsLeftToTheLeaf()
    {
        // The leaf validates the body against ITS transition (which may map the array); the parent writes nothing.
        var context = CreateContext("[1, 2, 3]");
        WithActiveSubFlow(context);

        (await _service.ValidateAsync(context, CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    [Theory]
    [InlineData(TriggerType.Event)]
    [InlineData(TriggerType.Scheduled)]
    [InlineData(TriggerType.Automatic)]
    public async Task AHopWhoseProfileDoesNotForward_IsCheckedEvenUnderAnActiveSubFlow(TriggerType trigger)
    {
        // Only the Manual profile runs ForwardToActiveSubflowStep: any other hop writes its body on this instance.
        var context = CreateContext("[1, 2, 3]", trigger: trigger);
        WithActiveSubFlow(context);

        var result = await _service.ValidateAsync(context, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.InstanceDataNotAnObject);
    }

    [Fact]
    public async Task AnErrorBoundaryHopUnderAnActiveSubFlow_IsChecked()
    {
        var context = CreateContext("[1, 2, 3]", errorBoundary: true);
        WithActiveSubFlow(context);

        (await _service.ValidateAsync(context, CancellationToken.None)).IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task UpdateDataOnAParentWithAnActiveSubFlow_IsChecked()
    {
        // updateData is never forwarded: it writes on the parent (HandleUpdateDataDataOnlyStep).
        var workflow = JsonSerializer.Deserialize<Definitions.Workflow>("""
            { "type": "F", "labels": [], "functions": [], "features": [],
              "states": [ { "key": "state1", "type": "P", "transitions": [] } ],
              "sharedTransitions": [], "extensions": [],
              "updateData": { "key": "update", "target": "$self", "triggerType": "Manual", "versionStrategy": "Minor", "labels": [] },
              "startTransition": {"key": "start", "from": null, "target": "state1", "triggerType": "Manual", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [], "view": null} }
            """, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        })!;
        workflow.SetReference(new Reference("test-workflow", "test-domain", "sys-flows", "1.0.0"));
        var context = CreateContext("[1, 2, 3]", workflow.UpdateData, workflow: workflow, transitionKey: "update");
        WithActiveSubFlow(context);

        var result = await _service.ValidateAsync(context, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.InstanceDataNotAnObject);
    }

    private static void WithActiveSubFlow(TransitionExecutionContext context)
    {
        context.Instance.AddCorrelation(InstanceCorrelation.Create(
            Guid.NewGuid(), context.Instance.Id, "state1", Guid.NewGuid(), SubFlowType.SubFlow.Code,
            "test-domain", "child-flow", "1.0.0"));
        context.Instance.HasActiveSubFlow.ShouldBeTrue();
    }

    private static Definitions.Workflow CreateWorkflow()
    {
        var workflow = JsonSerializer.Deserialize<Definitions.Workflow>("""
            { "type": "F", "labels": [], "functions": [], "features": [],
              "states": [ { "key": "state1", "type": "P", "transitions": [] } ],
              "sharedTransitions": [], "extensions": [],
              "startTransition": {"key": "start", "from": null, "target": "state1", "triggerType": "Manual", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [], "view": null} }
            """, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        })!;
        workflow.SetReference(new Reference("test-workflow", "test-domain", "sys-flows", "1.0.0"));
        return workflow;
    }

    private static TransitionExecutionContext CreateContext(
        string? body, Transition? transition = null, TriggerType trigger = TriggerType.Manual,
        bool errorBoundary = false, Definitions.Workflow? workflow = null, string transitionKey = "edit")
    {
        var instanceId = Guid.NewGuid();
        workflow ??= CreateWorkflow();

        return new TransitionExecutionContext
        {
            InstanceId = instanceId,
            Domain = "test-domain",
            WorkflowKey = "test-workflow",
            TransitionKey = transitionKey,
            Trigger = trigger,
            IsErrorBoundaryTransition = errorBoundary,
            Actor = trigger == TriggerType.Manual ? ExecutionActor.User : ExecutionActor.System,
            CorrelationId = Guid.NewGuid().ToString("N"),
            ExecutionChainId = Guid.NewGuid().ToString("N"),
            RequestedAt = DateTimeOffset.UtcNow,
            Workflow = workflow,
            Current = workflow.GetState("state1").Value!,
            Transition = transition ?? Transition.Create("edit", null, "state1", TriggerType.Manual, VersionStrategy.IncreasePatch.Code),
            Instance = Instance.Create(instanceId, "test-workflow", "1.0.0", "test-workflow"),
            Data = body is null ? null : JsonSerializer.Deserialize<JsonElement>(body),
            TraceId = Guid.NewGuid().ToString("N"),
            SpanId = Guid.NewGuid().ToString("N")[..16],
            Headers = new Dictionary<string, string?>()
        };
    }
}
