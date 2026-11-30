using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Results;
using BBT.Aether.Users;
using BBT.Workflow.Authorization;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.Policies;
using BBT.Workflow.Definitions.Specifications;
using BBT.Workflow.Execution.Transitions;
using BBT.Workflow.Instances;
using BBT.Workflow.Scripting;
using BBT.Workflow.Shared;
using BBT.Workflow.Validation;
using BBT.Workflow.Versions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Execution.Validation;

/// <summary>
/// vnext#1261 write guard: a merge replaces an array whole, so a caller that reads an array's elements without a field
/// (x-roles) or with it masked (x-masking) may not write that array back through a direct merge — it would erase the
/// field, or store the mask, in every element. Refused with a 400 before admission, whatever the array holds.
/// </summary>
public class TransitionValidationServiceProtectedArrayWriteTests
{
    private const string Auditor = "morph-idm.auditor";
    private const string Viewer = "morph-idm.viewer";

    private const string MasterSchema = """
        { "type": "object", "properties": {
            "documents": { "type": "array", "items": { "type": "object", "properties": {
                "title": { "type": "string" },
                "addedBy": { "type": "string", "x-roles": [ { "role": "morph-idm.auditor", "grant": "allow" } ] } } } },
            "customer": { "type": "object", "properties": {
                "cards": { "type": "array", "items": { "type": "object", "properties": {
                    "pan": { "type": "string", "x-masking": { "operator": "mask", "params": { "keepLast": 4 },
                             "roles": [ { "role": "morph-idm.auditor", "grant": "allow" } ] } } } } } } },
            "ssns": { "type": "array", "items": { "type": "object", "properties": {
                "ssn": { "type": "string", "x-encryption": { "type": "encrypt" } } } } },
            "labels": { "type": "array", "items": { "type": "string" } },
            "caseRef": { "type": "string" } } }
        """;

    private readonly IComponentCacheStore _cache = Substitute.For<IComponentCacheStore>();
    private readonly ICallerRoleResolver _roles = Substitute.For<ICallerRoleResolver>();
    private readonly ITransitionSpecification _policy = Substitute.For<ITransitionSpecification>();
    private readonly IInstanceDataWriteService _dataWriteService = Substitute.For<IInstanceDataWriteService>();
    private readonly TransitionValidationService _service;

    public TransitionValidationServiceProtectedArrayWriteTests()
    {
        _policy.IsApplicable(default!).ReturnsForAnyArgs(true);
        _policy.IsSatisfiedBy(default!).ReturnsForAnyArgs(Result.Ok());
        _dataWriteService.PreviewAppendAsync(default!, default!, default!, default, default).ReturnsForAnyArgs(Result.Ok());
        var schemaResolver = Substitute.For<ITransitionSchemaResolver>();
        schemaResolver.ResolveAsync(default!, default!, default!, default, default)
            .ReturnsForAnyArgs(Task.FromResult(Result<Reference?>.Ok(null)));

        var master = new Reference("master", "test-domain", "sys-schemas", "1.0.0");
        var schema = JsonSerializer.Deserialize<SchemaDefinition>(
            $$"""{ "type": "master", "schema": {{MasterSchema}} }""",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        schema.SetReference(master);
        _cache.GetSchemaAsync(master.Domain, master.Key, master.Version, Arg.Any<CancellationToken>())
            .Returns(Result<SchemaDefinition>.Ok(schema));

        var filter = new SchemaFieldFilterService(_cache,
            new TransitionAuthorizationManager(Substitute.For<ICurrentUser>(), Substitute.For<IInstanceTransitionRepository>()),
            _roles, new BBT.Workflow.Authorization.FakeFieldMaskingEngine(),
            Options.Create(new SchemaMaskingOptions()), Options.Create(new SchemaEncryptionOptions()));

        _service = new TransitionValidationService(
            new TransitionExecutionPolicy(new CompositeTransitionSpecification(
                [_policy], Substitute.For<ILogger<CompositeTransitionSpecification>>())),
            Substitute.For<IJsonSchemaValidator>(),
            _cache,
            Substitute.For<IVersionRegistryWriteGuard>(),
            schemaResolver,
            filter,
            _dataWriteService);
    }

    private void CallerHas(params string[] roles)
        => _roles.ResolveRolesAsync(Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<CancellationToken>())
            .Returns(Result<string[]?>.Ok(roles));

    [Theory]
    [InlineData("""{ "documents": [ { "title": "edited" } ] }""", "documents")]
    [InlineData("""{ "documents": [] }""", "documents")]
    [InlineData("""{ "customer": { "cards": [ { "pan": "1234" } ] } }""", "customer.cards")]
    [InlineData("""{ "caseRef": "x", "documents": [ { "title": "a", "addedBy": "chosen-by-viewer" } ] }""", "documents")]
    public async Task ACallerThatReadsTheElementsIncompletely_CannotWriteTheArrayBack(string body, string array)
    {
        CallerHas(Viewer);

        var result = await _service.ValidateAsync(CreateContext(body), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.ProtectedArrayWriteRefused);
        result.Error.Target.ShouldBe(array);
        result.Error.Message.ShouldNotContain("addedBy"); // the refusal names the array, never the hidden field
        result.Error.Message.ShouldNotContain("pan");
        await _dataWriteService.DidNotReceiveWithAnyArgs().PreviewAppendAsync(default!, default!, default!, default, default);
    }

    [Fact]
    public async Task ACallerThatSeesEveryElementField_WritesTheArray()
    {
        CallerHas(Auditor);

        var result = await _service.ValidateAsync(
            CreateContext("""{ "documents": [ { "title": "a" } ], "customer": { "cards": [] } }"""), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
    }

    [Theory]
    [InlineData("""{ "caseRef": "x" }""")]
    [InlineData("""{ "labels": [ "a" ] }""")]
    [InlineData("""{ "customer": { } }""")]
    public async Task ABodyWithoutAGuardedArray_ResolvesNoRoles(string body)
    {
        CallerHas(Viewer);

        (await _service.ValidateAsync(CreateContext(body), CancellationToken.None)).IsSuccess.ShouldBeTrue();

        await _roles.DidNotReceiveWithAnyArgs().ResolveRolesAsync(default, default);
    }

    [Fact]
    public async Task AnArrayWhoseItemsAreOnlyEncrypted_IsWritten_BecauseTokensRoundTrip()
    {
        CallerHas(Viewer);

        (await _service.ValidateAsync(CreateContext("""{ "ssns": [ { "ssn": "x" } ] }"""), CancellationToken.None))
            .IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task ATransitionWithAMapping_IsExempt_BecauseItReadsTheStoredDataUnfiltered()
    {
        CallerHas(Viewer);
        var context = CreateContext("""{ "documents": [ { "title": "a" } ] }""");
        context.Transition!.SetMapping(new ScriptCode(
            location: "inline", code: "mapping", type: MappingType.Local, encoding: CodeEncoding.Native));

        (await _service.ValidateAsync(context, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        await _roles.DidNotReceiveWithAnyArgs().ResolveRolesAsync(default, default);
    }

    [Theory]
    [InlineData(TriggerType.Automatic)]
    [InlineData(TriggerType.Scheduled)]
    [InlineData(TriggerType.Event)]
    public async Task ASystemHop_IsNotGuarded(TriggerType trigger)
    {
        CallerHas(Viewer);

        (await _service.ValidateAsync(CreateContext("""{ "documents": [] }""", trigger), CancellationToken.None))
            .IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task APolicyRefusal_WinsAndResolvesNoRoles()
    {
        var policyFailure = Error.Forbidden("Transition:Denied", "not allowed");
        _policy.IsSatisfiedBy(default!).ReturnsForAnyArgs(Result.Fail(policyFailure));

        var result = await _service.ValidateAsync(CreateContext("""{ "documents": [] }"""), CancellationToken.None);

        result.Error.ShouldBe(policyFailure);
        await _roles.DidNotReceiveWithAnyArgs().ResolveRolesAsync(default, default);
    }

    [Fact]
    public async Task AFailedRoleResolution_RefusesTheWrite()
    {
        _roles.ResolveRolesAsync(Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<CancellationToken>())
            .Returns(Result<string[]?>.Fail(Error.Failure("roles", "provider down")));

        var result = await _service.ValidateAsync(CreateContext("""{ "documents": [] }"""), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.ProtectedArrayWriteRefused);
    }

    [Fact]
    public async Task ABodyRelayedToTheActiveSubFlow_IsLeftToTheLeaf()
    {
        // The parent forwards the request to its child, whose intake guards it against the child's own master schema.
        CallerHas(Viewer);
        var context = CreateContext("""{ "documents": [ { "title": "a" } ] }""");
        context.Instance!.AddCorrelation(InstanceCorrelation.Create(
            Guid.NewGuid(), context.Instance.Id, "state1", Guid.NewGuid(), SubFlowType.SubFlow.Code,
            "test-domain", "child-flow", "1.0.0"));
        SubflowForwardRule.WillForward(context).ShouldBeTrue();

        (await _service.ValidateAsync(context, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        await _roles.DidNotReceiveWithAnyArgs().ResolveRolesAsync(default, default);
    }

    [Fact]
    public async Task AStart_IsNotGuarded_BecauseNothingIsStoredYet()
    {
        CallerHas(Viewer);

        (await _service.ValidateAsync(CreateContext("""{ "documents": [ { "title": "a" } ] }""", stored: false), CancellationToken.None))
            .IsSuccess.ShouldBeTrue();
        await _roles.DidNotReceiveWithAnyArgs().ResolveRolesAsync(default, default);
    }

    [Fact]
    public async Task AnUnreadableMasterSchema_IsLeftToTheWriteFunnel()
    {
        _cache.GetSchemaAsync("test-domain", "master", "1.0.0", Arg.Any<CancellationToken>())
            .Returns(Result<SchemaDefinition>.Fail(Error.Failure("cache", "down")));
        CallerHas(Viewer);

        (await _service.ValidateAsync(CreateContext("""{ "documents": [] }"""), CancellationToken.None)).IsSuccess.ShouldBeTrue();
    }

    /// <summary>An instance whose stored data holds the array — the read-modify-write the guard protects.</summary>
    private static Instance InstanceWithStoredData(Guid instanceId)
    {
        var instance = Instance.Create(instanceId, "test-workflow", "1.0.0", "test-workflow");
        var row = new InstanceData(Guid.NewGuid(), instance.Id, "1.0.0",
            new JsonData("""{ "documents": [ { "title": "t", "addedBy": "u-1" } ] }"""), true);
        typeof(InstanceData).GetProperty(nameof(InstanceData.VersionNo))!.SetValue(row, 1L);
        instance.AcceptPersistedData(row);
        return instance;
    }

    private static TransitionExecutionContext CreateContext(string body, TriggerType trigger = TriggerType.Manual, bool stored = true)
    {
        var instanceId = Guid.NewGuid();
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
        workflow.SetSchema(new Reference("master", "test-domain", "sys-schemas", "1.0.0"));

        return new TransitionExecutionContext
        {
            InstanceId = instanceId,
            Domain = "test-domain",
            WorkflowKey = "test-workflow",
            TransitionKey = "edit",
            Trigger = trigger,
            Actor = trigger == TriggerType.Manual ? ExecutionActor.User : ExecutionActor.System,
            CorrelationId = Guid.NewGuid().ToString("N"),
            ExecutionChainId = Guid.NewGuid().ToString("N"),
            RequestedAt = DateTimeOffset.UtcNow,
            Workflow = workflow,
            Current = workflow.GetState("state1").Value!,
            Transition = Transition.Create("edit", null, "state1", TriggerType.Manual, VersionStrategy.IncreasePatch.Code),
            Instance = stored ? InstanceWithStoredData(instanceId) : Instance.Create(instanceId, "test-workflow", "1.0.0", "test-workflow"),
            Data = JsonSerializer.Deserialize<JsonElement>(body),
            TraceId = Guid.NewGuid().ToString("N"),
            SpanId = Guid.NewGuid().ToString("N")[..16],
            Headers = new Dictionary<string, string?>()
        };
    }
}
