using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Results;
using BBT.Aether.Users;
using BBT.Workflow.Authorization;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances;
using BBT.Workflow.Shared;
using BBT.Workflow.Validation;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Execution.Validation;

/// <summary>
/// vnext#1233: the gate in front of a JSON Patch <c>updateData</c>. The request-only half decides from the request alone
/// (kill switch, body shape, document, conventions, scope); the rules half adds the caller's field-security rules from the
/// master schema — before any data is read, so a refusal says nothing about the data — and builds the result check the
/// write funnel runs under the row lock.
/// </summary>
public class JsonPatchInputGateTests
{
    private const string Auditor = "morph-idm.auditor";
    private const string Viewer = "morph-idm.viewer";

    private const string MasterSchema = """
        { "type": "object", "properties": {
            "documents": { "type": "array", "items": { "type": "object", "properties": {
                "title": { "type": "string" },
                "addedBy": { "type": "string", "x-roles": [ { "role": "morph-idm.auditor", "grant": "allow" } ] } } } },
            "customer": { "type": "object", "properties": {
                "pan": { "type": "string", "x-masking": { "operator": "mask", "params": { "keepLast": 4 },
                         "roles": [ { "role": "morph-idm.auditor", "grant": "allow" } ] } },
                "ssn": { "type": "string", "x-encryption": { "type": "encrypt" } },
                "fullName": { "type": "string", "x-computed": { "evaluatedBy": "runtime", "expression": "x" } } } },
            "scan": { "type": "object", "x-storage": { "binding": "files" } },
            "caseRef": { "type": "string" } } }
        """;

    private static readonly Reference Master = new("master", "test-domain", "sys-schemas", "1.0.0");
    private static readonly Reference TransitionSchema = new("edit-schema", "test-domain", "sys-schemas", "1.0.0");

    private readonly IComponentCacheStore _cache = Substitute.For<IComponentCacheStore>();
    private readonly ICallerRoleResolver _roles = Substitute.For<ICallerRoleResolver>();
    private readonly ITransitionSchemaResolver _schemaResolver = Substitute.For<ITransitionSchemaResolver>();
    private readonly WorkflowExecutionOptions _options = new();
    private ISchemaFieldFilterService _filter;

    public JsonPatchInputGateTests()
    {
        _cache.GetSchemaAsync(Master.Domain, Master.Key, Master.Version, Arg.Any<CancellationToken>())
            .Returns(Result<SchemaDefinition>.Ok(Schema(Master, MasterSchema)));
        _schemaResolver.ResolveAsync(default!, default!, default!, default, default)
            .ReturnsForAnyArgs(Task.FromResult(Result<Reference?>.Ok(null)));

        _filter = new SchemaFieldFilterService(_cache,
            new TransitionAuthorizationManager(Substitute.For<ICurrentUser>(), Substitute.For<IInstanceTransitionRepository>()),
            _roles, new FakeFieldMaskingEngine(),
            Options.Create(new SchemaMaskingOptions()), Options.Create(new SchemaEncryptionOptions()));
        CallerHas(Viewer);
    }

    private JsonPatchInputGate Gate() => new(
        Options.Create(_options), _cache, _schemaResolver, _filter, new JsonSchemaValidator());

    private void CallerHas(params string[] roles)
        => _roles.ResolveRolesAsync(Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<CancellationToken>())
            .Returns(Result<string[]?>.Ok(roles));

    // ── request-only half ────────────────────────────────────────────────────

    [Fact]
    public void ADocumentOnTheTopLevelArrayOfThePublicEndpoint_IsRead()
    {
        var read = Gate().ReadDocument(Context("""[ { "op": "replace", "path": "/caseRef", "value": "x" } ]"""));

        read.IsSuccess.ShouldBeTrue();
        read.Value!.Operations.Count.ShouldBe(1);
    }

    [Fact]
    public void TheKillSwitch_RefusesBeforeAnythingElse_AndNeverFallsBackToAMerge()
    {
        _options.InstanceDataWrite.JsonPatchInput = false;

        var read = Gate().ReadDocument(Context("""{ "caseRef": "x" }"""));

        read.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchInputDisabled);
    }

    [Theory]
    [InlineData("""{ "caseRef": "x" }""")]
    [InlineData("null")]
    [InlineData("\"text\"")]
    public void ABodyThatIsNotAnArray_IsRefused(string body)
        => Gate().ReadDocument(Context(body)).Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchBodyRequired);

    [Fact]
    public void NoBody_IsRefused()
        => Gate().ReadDocument(Context(null)).Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchBodyRequired);

    [Fact]
    public void AnArrayThatDidNotArriveAsTheTopLevelBody_IsRefused()
    {
        // An envelope's attributes, a raw-mode body, a DirectTrigger or any relay: the flag is set by the public action only.
        var read = Gate().ReadDocument(Context("""[ { "op": "remove", "path": "/caseRef" } ]""", jsonPatchBody: false));

        read.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchBodyRequired);
    }

    [Fact]
    public void AJobReEntry_CarriesTheBodyItsAcceptChecked()
    {
        var read = Gate().ReadDocument(Context("""[ { "op": "remove", "path": "/caseRef" } ]""", jsonPatchBody: false, preReserved: true));

        read.IsSuccess.ShouldBeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")] // the client SDK's retry envelope with empty attributes carries nothing
    public void ARetryWithoutABody_HasNothingToApply(string? body)
    {
        var read = Gate().ReadDocument(Context(body, jsonPatchBody: false, retry: true));

        read.IsSuccess.ShouldBeTrue();
        read.Value.ShouldBeNull();
    }

    [Theory]
    [InlineData("""[ { "op": "remove", "path": "/caseRef" } ]""")]
    [InlineData("""{ "caseRef": "x" }""")]
    public void ARetryWithABody_IsRefused_TheHopAppliedItsPatchWhenItRan(string body)
    {
        var read = Gate().ReadDocument(Context(body, retry: true));

        read.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchBodyRequired);
        read.Error.Message.ShouldContain("without a body");
    }

    [Theory]
    [InlineData("""[ { "op": "test", "path": "/caseRef", "value": "x" } ]""")]
    [InlineData("""[ { "op": "move", "from": "/a", "path": "/caseRef" } ]""")]
    [InlineData("""[ { "op": "copy", "from": "/a", "path": "/caseRef" } ]""")]
    [InlineData("""[ { "op": "replace", "path": "", "value": {} } ]""")]
    [InlineData("""[ { "op": "replace", "path": "/Documents/0/title", "value": "x" } ]""")]
    public void AnOperationOutsideTheSupportedSubset_IsRefusedAs400(string body)
    {
        var read = Gate().ReadDocument(Context(body));

        read.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchInvalid);
        read.Error.Message.ShouldContain("operation 0");
    }

    [Fact]
    public void TheOperationLimit_IsTheConfiguredOne()
    {
        _options.InstanceDataWrite.JsonPatchMaxOperations = 2;
        var body = """
            [ { "op": "remove", "path": "/a" }, { "op": "remove", "path": "/b" }, { "op": "remove", "path": "/c" } ]
            """;

        Gate().ReadDocument(Context(body)).Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchInvalid);
    }

    [Fact]
    public void AnOperationOutsideTheDeclaredScope_IsRefused()
    {
        var read = Gate().ReadDocument(Context(
            """[ { "op": "add", "path": "/documents/-", "value": { "title": "a" } }, { "op": "remove", "path": "/caseRef" } ]""",
            scope: "/documents"));

        read.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchInvalid);
        read.Error.Message.ShouldContain("operation 1 (remove /caseRef)");
    }

    // ── rules half ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData("/documents/0/addedBy")]    // the hidden field itself
    [InlineData("/documents/0")]            // an element carries it
    [InlineData("/documents/-")]            // a new element would carry it (fail closed)
    [InlineData("/documents")]              // the array carries it
    public async Task AnOperationRelatedToAKeyTheCallerCannotSee_IsRefused(string path)
    {
        var result = await Gate().PrepareAsync(Context($$"""[ { "op": "add", "path": "{{path}}", "value": { "title": "a" } } ]"""),
            CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchProtectedField);
        result.Error.Message.ShouldNotContain("addedBy\"");  // names the path as sent, never the rule
    }

    [Fact]
    public async Task TheSameOperations_AreAddressableForACallerThatSeesTheKey()
    {
        CallerHas(Auditor);

        var result = await Gate().PrepareAsync(
            Context("""[ { "op": "add", "path": "/documents/-", "value": { "title": "a", "addedBy": "me" } } ]"""),
            CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task AMaskedField_IsWritableItself_ButNotThroughItsParent()
    {
        var leaf = await Gate().PrepareAsync(
            Context("""[ { "op": "replace", "path": "/customer/pan", "value": "4111111111111111" } ]"""), CancellationToken.None);
        var parent = await Gate().PrepareAsync(
            Context("""[ { "op": "replace", "path": "/customer", "value": { "pan": "x" } } ]"""), CancellationToken.None);

        leaf.IsSuccess.ShouldBeTrue();
        parent.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchProtectedField);
    }

    [Theory]
    [InlineData("/customer/fullName")] // x-computed: evaluated on read
    [InlineData("/scan")]              // x-storage: written through the files endpoint
    [InlineData("/scan/name")]
    public async Task ARuntimeOwnedField_IsNeverWritable(string path)
    {
        CallerHas(Auditor);

        var result = await Gate().PrepareAsync(Context($$"""[ { "op": "replace", "path": "{{path}}", "value": "x" } ]"""),
            CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchProtectedField);
    }

    [Fact]
    public async Task TheRefusal_IsTheSameWhetherOrNotTheTargetExists()
    {
        const string body = """[ { "op": "replace", "path": "/documents/0/addedBy", "value": "x" } ]""";

        var withData = await Gate().PrepareAsync(Context(body, storedData: """{ "documents": [ { "addedBy": "a" } ] }"""),
            CancellationToken.None);
        var withoutData = await Gate().PrepareAsync(Context(body), CancellationToken.None);

        withData.Error.ShouldBe(withoutData.Error);
    }

    [Fact]
    public async Task AWriteOfAProtectedValue_IsNeverDeduplicated()
    {
        CallerHas(Auditor);

        var sealedWrite = await Gate().PrepareAsync(
            Context("""[ { "op": "replace", "path": "/customer/ssn", "value": "123" } ]"""), CancellationToken.None);
        var plainWrite = await Gate().PrepareAsync(
            Context("""[ { "op": "replace", "path": "/caseRef", "value": "x" } ]"""), CancellationToken.None);

        sealedWrite.Value!.NeverDeduplicate.ShouldBeTrue();
        plainWrite.Value!.NeverDeduplicate.ShouldBeFalse();
    }

    [Fact]
    public async Task AMasterSchemaThatCannotBeRead_Refuses503_NothingIsAppliedUnchecked()
    {
        _cache.GetSchemaAsync(Master.Domain, Master.Key, Master.Version, Arg.Any<CancellationToken>())
            .Returns(Result<SchemaDefinition>.Fail(Error.Transient("cache", "down")));

        var result = await Gate().PrepareAsync(Context("""[ { "op": "remove", "path": "/caseRef" } ]"""), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchSchemaUnavailable);
    }

    [Fact]
    public async Task ACallerPlanThatCannotBeDecided_Refuses503()
    {
        _filter = Substitute.For<ISchemaFieldFilterService>();
        _filter.PrepareAsync(default, default, default, default).ReturnsForAnyArgs(SchemaExposurePlan.Unreadable);

        var result = await Gate().PrepareAsync(Context("""[ { "op": "remove", "path": "/caseRef" } ]"""), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchSchemaUnavailable);
    }

    [Fact]
    public async Task AFlowWithoutAMasterSchema_HasNoRules()
    {
        var context = Context("""[ { "op": "add", "path": "/anything", "value": 1 } ]""", withMaster: false);

        var result = await Gate().PrepareAsync(context, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.NeverDeduplicate.ShouldBeFalse();
        result.Value.VerifyResult.ShouldBeNull();
    }

    [Fact]
    public async Task ThePreparedPatch_IsMemoizedOnTheHop()
    {
        var context = Context("""[ { "op": "remove", "path": "/caseRef" } ]""");
        var gate = Gate();

        var first = await gate.PrepareAsync(context, CancellationToken.None);
        var second = await gate.PrepareAsync(context, CancellationToken.None);

        second.Value.ShouldBeSameAs(first.Value);
        await _roles.ReceivedWithAnyArgs(1).ResolveRolesAsync(default, default);
    }

    // ── result check ─────────────────────────────────────────────────────────

    [Fact]
    public async Task TheTransitionSchema_ValidatesWhatTheCallerSeesOfTheResult()
    {
        // additionalProperties: false over the documents' items — the hidden addedBy is pruned before the check, so a
        // caller that cannot see it is not refused for it.
        TransitionSchemaIs("""
            { "type": "object", "properties": {
                "documents": { "type": "array", "items": { "type": "object", "properties": { "title": { "type": "string" } },
                               "additionalProperties": false } },
                "caseRef": { "type": "string", "maxLength": 3 } } }
            """);

        var result = await Gate().PrepareAsync(Context("""[ { "op": "replace", "path": "/caseRef", "value": "ab" } ]"""),
            CancellationToken.None);
        var check = result.Value!.VerifyResult!;

        check(Json("""{ "caseRef": "ab", "documents": [ { "title": "a", "addedBy": "hidden" } ] }""")).IsSuccess.ShouldBeTrue();
        var refused = check(Json("""{ "caseRef": "abcd" }"""));
        refused.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchInvalid);
        refused.Error.ValidationErrors!.SelectMany(error => error.MemberNames).ShouldContain("caseRef");
    }

    [Fact]
    public async Task WithAScope_TheTransitionSchemaValidatesThatSubtree_AndNamesMembersFromTheRoot()
    {
        TransitionSchemaIs("""{ "type": "array", "maxItems": 1 }""");
        CallerHas(Auditor); // appends to documents: its items carry a field a viewer cannot see

        var result = await Gate().PrepareAsync(
            Context("""[ { "op": "add", "path": "/documents/-", "value": { "title": "a" } } ]""", scope: "/documents"),
            CancellationToken.None);
        var refused = result.Value!.VerifyResult!(Json("""{ "documents": [ { "title": "a" }, { "title": "b" } ] }"""));

        refused.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchInvalid);
        refused.Error.ValidationErrors!.SelectMany(error => error.MemberNames).ShouldAllBe(member => member.StartsWith("documents"));
    }

    [Fact]
    public async Task AMasterSchemaRefusal_KeepsOnlyWhatTheCallerMayKnow()
    {
        var context = Context("""[ { "op": "replace", "path": "/caseRef", "value": "x" } ]""");
        var gate = Gate();
        (await gate.PrepareAsync(context, CancellationToken.None)).IsSuccess.ShouldBeTrue();
        var master = Error.Validation(WorkflowErrorCodes.ValidationErrors, "JSON schema validation failed",
        [
            new ValidationResult("Value is not a string", ["caseRef"]),
            new ValidationResult("Value is not a string", ["documents[0].addedBy"]),
            new ValidationResult("Required properties [\"addedBy\"] are not present", ["documents.0"]),
        ]);

        var filtered = await gate.FilterResultErrorAsync(context, master, CancellationToken.None);

        filtered.Code.ShouldBe(WorkflowErrorCodes.JsonPatchInvalid);
        filtered.ValidationErrors!.Count.ShouldBe(1);
        filtered.ValidationErrors[0].MemberNames.ShouldBe(["caseRef"]);
    }

    [Fact]
    public async Task AMasterSchemaRefusal_WithoutThePreparedRules_WithholdsEveryMember()
    {
        var master = Error.Validation(WorkflowErrorCodes.ValidationErrors, "failed",
            [new ValidationResult("Value is not a string", ["caseRef"])]);

        var filtered = await Gate().FilterResultErrorAsync(Context("[]"), master, CancellationToken.None);

        filtered.Code.ShouldBe(WorkflowErrorCodes.JsonPatchInvalid);
        filtered.ValidationErrors.ShouldBeEmpty();
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private void TransitionSchemaIs(string schema)
    {
        _schemaResolver.ResolveAsync(default!, default!, default!, default, default)
            .ReturnsForAnyArgs(Task.FromResult(Result<Reference?>.Ok(TransitionSchema)));
        _cache.GetSchemaAsync(TransitionSchema.Domain, TransitionSchema.Key, TransitionSchema.Version, Arg.Any<CancellationToken>())
            .Returns(Result<SchemaDefinition>.Ok(Schema(TransitionSchema, schema)));
    }

    private static SchemaDefinition Schema(Reference reference, string schema)
    {
        var definition = JsonSerializer.Deserialize<SchemaDefinition>(
            $$"""{ "type": "schema", "schema": {{schema}} }""",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        definition.SetReference(reference);
        return definition;
    }

    private static JsonElement Json(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    internal static TransitionExecutionContext Context(
        string? body,
        bool jsonPatchBody = true,
        bool preReserved = false,
        bool retry = false,
        string? scope = null,
        string? storedData = null,
        bool withMaster = true)
    {
        var scopeMember = scope is null ? string.Empty : $$""", "scope": "{{scope}}" """;
        var workflow = JsonSerializer.Deserialize<Definitions.Workflow>($$"""
            { "type": "F", "labels": [], "functions": [], "features": [],
              "states": [ { "key": "state1", "type": "P", "transitions": [] } ],
              "sharedTransitions": [], "extensions": [],
              "updateData": { "key": "update", "target": "$self", "triggerType": "Manual", "versionStrategy": "Patch", "labels": [],
                              "inputFormat": { "type": "json-patch"{{scopeMember}} } },
              "startTransition": {"key": "start", "from": null, "target": "state1", "triggerType": "Manual", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [], "view": null} }
            """, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        })!;
        workflow.SetReference(new Reference("test-workflow", "test-domain", "sys-flows", "1.0.0"));
        if (withMaster)
            workflow.SetSchema(Master);

        var instanceId = Guid.NewGuid();
        var instance = Instance.Create(instanceId, "test-workflow", "1.0.0", "test-workflow");
        if (storedData is not null)
        {
            var row = new InstanceData(Guid.NewGuid(), instanceId, "1.0.0", new JsonData(storedData), true);
            typeof(InstanceData).GetProperty(nameof(InstanceData.VersionNo))!.SetValue(row, 1L);
            instance.AcceptPersistedData(row);
        }

        return new TransitionExecutionContext
        {
            InstanceId = instanceId,
            Domain = "test-domain",
            WorkflowKey = "test-workflow",
            TransitionKey = "update",
            Trigger = TriggerType.Manual,
            Actor = ExecutionActor.User,
            CorrelationId = Guid.NewGuid().ToString("N"),
            ExecutionChainId = Guid.NewGuid().ToString("N"),
            RequestedAt = DateTimeOffset.UtcNow,
            Workflow = workflow,
            Current = workflow.GetState("state1").Value!,
            Transition = workflow.UpdateData,
            Instance = instance,
            Data = body is null ? null : JsonSerializer.Deserialize<JsonElement>(body),
            JsonPatchBody = jsonPatchBody,
            IsPreReserved = preReserved,
            RetryOfTransitionRecordId = retry ? Guid.NewGuid() : null,
            TraceId = Guid.NewGuid().ToString("N"),
            SpanId = Guid.NewGuid().ToString("N")[..16],
            Headers = new Dictionary<string, string?>()
        };
    }
}
