using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Results;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.Policies;
using BBT.Workflow.Definitions.Specifications;
using BBT.Workflow.Instances;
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
/// vnext#1237 at intake: the declared fields are checked before the transition schema (so a schema message never quotes a
/// non-string value), validated with the whole body, and taken out before anything reads the payload for storage — the
/// master-schema preview, the record, the raw body.
/// </summary>
public class TransitionValidationServiceTransientInputTests
{
    private const string Secret = "VALUE-1234";

    private readonly IJsonSchemaValidator _schemaValidator = Substitute.For<IJsonSchemaValidator>();
    private readonly IComponentCacheStore _componentCacheStore = Substitute.For<IComponentCacheStore>();
    private readonly ITransitionSchemaResolver _schemaResolver = Substitute.For<ITransitionSchemaResolver>();
    private readonly IInstanceDataWriteService _dataWriteService = Substitute.For<IInstanceDataWriteService>();
    private readonly ITransitionSpecification _policy = Substitute.For<ITransitionSpecification>();
    private readonly IRequestRawBodyProvider _rawBody = Substitute.For<IRequestRawBodyProvider>();
    private readonly Reference _schemaRef = new("login-input", "test-domain", "sys-schemas", "1.0.0");
    private readonly TransitionValidationService _service;
    private JsonElement? _validatedBody;

    public TransitionValidationServiceTransientInputTests()
    {
        _policy.IsApplicable(default!).ReturnsForAnyArgs(true);
        _policy.IsSatisfiedBy(default!).ReturnsForAnyArgs(Result.Ok());
        _schemaResolver
            .ResolveAsync(default!, default!, default!, default, default)
            .ReturnsForAnyArgs(call => Task.FromResult(Result<Reference?>.Ok(call.ArgAt<Transition>(2)?.Schema)));
        _componentCacheStore
            .GetSchemaAsync(_schemaRef.Domain, _schemaRef.Key, _schemaRef.Version, Arg.Any<CancellationToken>())
            .Returns(Result<SchemaDefinition>.Ok(CreateSchemaDefinition(_schemaRef)));
        _schemaValidator
            .Validate(Arg.Any<JsonElement>(), Arg.Any<JsonElement?>(), Arg.Any<SchemaValidationOptions>())
            .Returns(call =>
            {
                _validatedBody = call.ArgAt<JsonElement?>(1);
                return Result.Ok();
            });
        _dataWriteService
            .PreviewAppendAsync(default!, default!, default!, default, default)
            .ReturnsForAnyArgs(Result.Ok());

        _service = new TransitionValidationService(
            new TransitionExecutionPolicy(new CompositeTransitionSpecification(
                new[] { _policy }, Substitute.For<ILogger<CompositeTransitionSpecification>>())),
            _schemaValidator,
            _componentCacheStore,
            Substitute.For<IVersionRegistryWriteGuard>(),
            _schemaResolver,
            Substitute.For<BBT.Workflow.Authorization.ISchemaFieldFilterService>(),
            _dataWriteService,
            new TransientInputAdmission(_rawBody));
    }

    [Fact]
    public async Task DeclaredField_IsValidatedWithTheBody_ThenTakenOutOfEverythingTheRunStores()
    {
        var context = CreateContext($$"""{"userName":"ali","password":"{{Secret}}"}""");

        var result = await _service.ValidateAsync(context, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        // The transition schema saw the field (it validates it).
        _validatedBody!.Value.GetProperty("password").GetString().ShouldBe(Secret);
        // Everything after it does not.
        context.DataElement!.Value.GetRawText().ShouldNotContain(Secret);
        JsonSerializer.SerializeToElement(context.HopInput).GetRawText().ShouldNotContain(Secret);
        context.DataElement.Value.GetProperty("userName").GetString().ShouldBe("ali");
        context.TransientInput!.GetString("password").ShouldBe(Secret);
        await _dataWriteService.Received(1).PreviewAppendAsync(
            context.Instance,
            Arg.Is<JsonData>(d => !d.JsonElement.GetRawText().Contains(Secret)),
            context.Workflow,
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
        _rawBody.Received(1).RemoveRawBodyAttributePaths(Arg.Is<IReadOnlyList<string>>(p => p.Single() == "password"));
    }

    [Fact]
    public async Task NonStringValue_IsRefusedBeforeTheSchemaRuns()
    {
        var context = CreateContext("""{"password":123456}""");

        var result = await _service.ValidateAsync(context, CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.TransientInputNotString);
        _schemaValidator.DidNotReceiveWithAnyArgs().Validate(default, default, default!);
        context.TransientInput.ShouldBeNull();
    }

    [Fact]
    public async Task CaseVariant_IsRefusedBeforeTheSchemaRuns()
    {
        var result = await _service.ValidateAsync(CreateContext($$"""{"Password":"{{Secret}}"}"""), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.TransientInputNameConflict);
        result.Error.Message.ShouldNotBeNull().ShouldNotContain(Secret);
        _schemaValidator.DidNotReceiveWithAnyArgs().Validate(default, default, default!);
    }

    [Fact]
    public async Task SchemaFailure_StopsBeforeExtraction()
    {
        _schemaValidator
            .Validate(Arg.Any<JsonElement>(), Arg.Any<JsonElement?>(), Arg.Any<SchemaValidationOptions>())
            .Returns(Result.Fail(Error.Validation("Validation:Failed", "schema")));
        var context = CreateContext($$"""{"password":"{{Secret}}"}""");

        var result = await _service.ValidateAsync(context, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        context.TransientInput.ShouldBeNull();
        _rawBody.DidNotReceiveWithAnyArgs().RemoveRawBodyAttributePaths(default!);
    }

    [Fact]
    public async Task RequestWithoutTheField_StillAdmits_AnEmptyHolder()
    {
        var context = CreateContext("""{"userName":"ali"}""");

        (await _service.ValidateAsync(context, CancellationToken.None)).IsSuccess.ShouldBeTrue();

        context.TransientInput.ShouldNotBeNull();
        context.TransientInput!.Count.ShouldBe(0);
        context.DataElement!.Value.GetProperty("userName").GetString().ShouldBe("ali");
    }

    [Fact]
    public async Task TransitionWithoutTheDeclaration_IsUntouched()
    {
        var context = CreateContext($$"""{"password":"{{Secret}}"}""", declare: false);

        (await _service.ValidateAsync(context, CancellationToken.None)).IsSuccess.ShouldBeTrue();

        context.TransientInput.ShouldBeNull();
        context.DataElement!.Value.GetProperty("password").GetString().ShouldBe(Secret);
        _rawBody.DidNotReceiveWithAnyArgs().RemoveRawBodyAttributePaths(default!);
    }

    [Fact]
    public async Task StartValidation_ReturnsTheAdmittedPayloadAndTheValues()
    {
        var context = CreateContext($$"""{"userName":"ali","password":"{{Secret}}"}""");
        var body = context.DataElement;

        var admitted = await _service.ValidateStartTransitionPayloadAsync(new StartPayloadValidation(
            context.Workflow, context.Instance, context.Transition!, body, Substitute.For<BBT.Workflow.Runtime.IRuntimeInfoProvider>()));

        admitted.IsSuccess.ShouldBeTrue();
        JsonSerializer.SerializeToElement(admitted.Value!.Data).GetRawText().ShouldNotContain(Secret);
        admitted.Value.TransientInput!.GetString("password").ShouldBe(Secret);
    }

    [Fact]
    public async Task StartValidation_WithoutTheDeclaration_ReturnsTheBodyAsIs()
    {
        var context = CreateContext($$"""{"password":"{{Secret}}"}""", declare: false);
        var body = context.DataElement;

        var admitted = await _service.ValidateStartTransitionPayloadAsync(new StartPayloadValidation(
            context.Workflow, context.Instance, context.Transition!, body, Substitute.For<BBT.Workflow.Runtime.IRuntimeInfoProvider>()));

        admitted.Value!.TransientInput.ShouldBeNull();
        ((JsonElement)admitted.Value.Data!).GetProperty("password").GetString().ShouldBe(Secret);
        (await _service.ValidateStartTransitionAsync(
            context.Workflow, context.Instance, context.Transition!, body,
            Substitute.For<BBT.Workflow.Runtime.IRuntimeInfoProvider>())).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void Admission_IsIdempotent_AndSkipsAPayloadTheParentRelays()
    {
        var admission = new TransientInputAdmission(_rawBody);
        var context = CreateContext($$"""{"password":"{{Secret}}"}""");

        admission.Admit(context).IsSuccess.ShouldBeTrue();
        var first = context.TransientInput;
        admission.Admit(context).IsSuccess.ShouldBeTrue();
        context.TransientInput.ShouldBeSameAs(first);
        _rawBody.Received(1).RemoveRawBodyAttributePaths(Arg.Any<IReadOnlyList<string>>());
        admission.Check(context).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void Admission_OfARuntimeProducedPayload_ExtractsButLeavesTheOuterRawBodyAlone()
    {
        // A sub-instance start or a trigger task runs inside an outer request: the raw body in scope is that request's,
        // and a member of it named like the declared field is not this transition's to remove.
        var context = CreateContext($$"""{"password":"{{Secret}}"}""");
        context.TrustedPayload = true;

        new TransientInputAdmission(_rawBody).Admit(context).IsSuccess.ShouldBeTrue();

        context.TransientInput!.GetString("password").ShouldBe(Secret);
        context.DataElement!.Value.GetRawText().ShouldNotContain(Secret);
        _rawBody.DidNotReceiveWithAnyArgs().RemoveRawBodyAttributePaths(default!);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartValidation_RewritesTheRawBodyOnlyForAClientPayload(bool trusted)
    {
        var context = CreateContext($$"""{"userName":"ali","password":"{{Secret}}"}""");

        var admitted = await _service.ValidateStartTransitionPayloadAsync(new StartPayloadValidation(
            context.Workflow, context.Instance, context.Transition!, context.DataElement,
            Substitute.For<BBT.Workflow.Runtime.IRuntimeInfoProvider>(), TrustedPayload: trusted));

        admitted.IsSuccess.ShouldBeTrue();
        admitted.Value!.TransientInput!.GetString("password").ShouldBe(Secret);
        JsonSerializer.SerializeToElement(admitted.Value.Data).GetRawText().ShouldNotContain(Secret);
        _rawBody.ReceivedWithAnyArgs(trusted ? 0 : 1).RemoveRawBodyAttributePaths(default!);
    }

    [Fact]
    public async Task StartValidation_RefusedAfterAdmission_DropsTheValues()
    {
        var context = CreateContext($$"""{"password":"{{Secret}}"}""");
        TransientInputValues? admittedHolder = null;
        _policy.IsSatisfiedBy(default!).ReturnsForAnyArgs(call =>
        {
            admittedHolder = call.Arg<TransitionExecutionContext>().TransientInput;
            return Result.Fail(Error.Validation("Transition:Policy", "not allowed"));
        });

        var admitted = await _service.ValidateStartTransitionPayloadAsync(new StartPayloadValidation(
            context.Workflow, context.Instance, context.Transition!, context.DataElement,
            Substitute.For<BBT.Workflow.Runtime.IRuntimeInfoProvider>()));

        admitted.IsSuccess.ShouldBeFalse();
        admittedHolder.ShouldNotBeNull().Count.ShouldBe(0, "the values were admitted, then dropped by the refusal");
    }

    [Fact]
    public async Task Admission_WithoutAnyRegistration_StillExtracts()
    {
        // The validation service and the pipeline fall back to a real admission: no registration may store the value.
        var service = new TransitionValidationService(
            new TransitionExecutionPolicy(new CompositeTransitionSpecification(
                new[] { _policy }, Substitute.For<ILogger<CompositeTransitionSpecification>>())),
            _schemaValidator, _componentCacheStore, Substitute.For<IVersionRegistryWriteGuard>(), _schemaResolver,
            Substitute.For<BBT.Workflow.Authorization.ISchemaFieldFilterService>());
        var context = CreateContext($$"""{"password":"{{Secret}}"}""");

        (await service.ValidateAsync(context, CancellationToken.None)).IsSuccess.ShouldBeTrue();

        context.TransientInput!.GetString("password").ShouldBe(Secret);
        context.DataElement!.Value.GetRawText().ShouldNotContain(Secret);
    }

    private TransitionExecutionContext CreateContext(string body, bool declare = true)
    {
        var instanceId = Guid.NewGuid();
        var workflow = CreateWorkflow();
        var transition = Transition.Create("login", null, "state1", TriggerType.Manual, VersionStrategy.IncreasePatch.Code);
        transition.SetSchema(_schemaRef);
        if (declare)
            transition.SetTransientInput(new[] { "password" });
        var data = JsonDocument.Parse(body).RootElement.Clone();

        return new TransitionExecutionContext
        {
            InstanceId = instanceId,
            Domain = "test-domain",
            WorkflowKey = "test-workflow",
            TransitionKey = "login",
            Trigger = TriggerType.Manual,
            Actor = ExecutionActor.User,
            CorrelationId = Guid.NewGuid().ToString("N"),
            ExecutionChainId = Guid.NewGuid().ToString("N"),
            RequestedAt = DateTimeOffset.UtcNow,
            Workflow = workflow,
            Current = workflow.GetState("state1").Value!,
            Transition = transition,
            Instance = Instance.Create(instanceId, "test-workflow", "1.0.0", "test-workflow"),
            Data = data,
            HopInput = data,
            TraceId = Guid.NewGuid().ToString("N"),
            SpanId = Guid.NewGuid().ToString("N")[..16],
            Headers = new Dictionary<string, string?>()
        };
    }

    private static Definitions.Workflow CreateWorkflow()
    {
        var json = """
        {
            "type": "F", "timeout": null, "labels": [], "functions": [], "features": [],
            "states": [ { "key": "state1", "type": "P", "transitions": [] } ],
            "sharedTransitions": [], "extensions": [],
            "startTransition": {"key": "start", "from": null, "target": "state1", "triggerType": "Manual", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [], "view": null}
        }
        """;
        var workflow = JsonSerializer.Deserialize<Definitions.Workflow>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        })!;
        workflow.SetReference(new Reference("test-workflow", "test-domain", "sys-flows", "1.0.0"));
        workflow.SetSchema(new Reference("master", "test-domain", "sys-schemas", "1.0.0"));
        return workflow;
    }

    private static SchemaDefinition CreateSchemaDefinition(Reference reference)
    {
        var schema = JsonSerializer.Deserialize<SchemaDefinition>(
            """{ "type": "workflow", "schema": { "type": "object" } }""",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        schema.SetReference(reference);
        return schema;
    }
}
