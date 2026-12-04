using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Domain.EntityFrameworkCore;
using BBT.Aether.Results;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.Caching;
using BBT.Workflow.Data;
using BBT.Workflow.Definitions;
using BBT.Workflow.ExceptionHandling;
using BBT.Workflow.Instances;
using BBT.Workflow.Shared.Merging;
using BBT.Workflow.Shared.Patching;
using BBT.Workflow.Validation;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Infrastructure.Tests.Data;

/// <summary>
/// vnext#1233, the write funnel's JSON Patch path without the database: the intake preview answers what the apply under
/// the row lock would refuse (a missing target is the RFC's conflict, a reserved value is never introduced, the caller's
/// check and the master schema run on the patched document), and the version plan is the one a merge writes. The
/// locked apply itself is exercised against PostgreSQL end to end, as the merge path is.
/// </summary>
public class InstanceDataWriteServicePatchTests
{
    private const string ClosedSchema =
        """
        {
          "type": "object",
          "properties": {
            "code": { "type": "string" },
            "documents": { "type": "array", "items": { "type": "object", "properties": { "title": { "type": "string" } } } }
          },
          "required": ["code"],
          "additionalProperties": false
        }
        """;

    private readonly IAetherDbContextProvider<WorkflowDbContext> _dbContextProvider =
        Substitute.For<IAetherDbContextProvider<WorkflowDbContext>>();
    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();
    private readonly IComponentCacheStore _componentCache = Substitute.For<IComponentCacheStore>();
    private readonly WorkflowExecutionOptions _options = new();

    public InstanceDataWriteServicePatchTests()
    {
        _serviceProvider.GetService(typeof(IComponentCacheStore)).Returns(_componentCache);
        UseSchema(ClosedSchema);
    }

    // ── Preview: what the operations do to the stored data ─────────────────

    [Fact]
    public async Task AMissingTarget_IsTheRfcConflict_409()
    {
        var instance = await InstanceWithDataAsync("""{"code":"A1"}""");

        var result = await CreateService().PreviewPatchAsync(
            instance, Patch("""[ { "op": "remove", "path": "/name" } ]"""), CreateWorkflow());

        result.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchConflict);
        result.Error.Message.ShouldContain("operation 0");
    }

    [Fact]
    public async Task AnIndexPastTheEnd_IsAConflict_NotAnAppend()
    {
        var instance = await InstanceWithDataAsync("""{"code":"A1","documents":[{"title":"a"}]}""");

        var result = await CreateService().PreviewPatchAsync(
            instance, Patch("""[ { "op": "replace", "path": "/documents/1/title", "value": "b" } ]"""), CreateWorkflow());

        result.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchConflict);
    }

    [Fact]
    public async Task TheErrorNamesTheOperation_NeverTheValue()
    {
        var instance = await InstanceWithDataAsync("""{"code":"A1"}""");

        var result = await CreateService().PreviewPatchAsync(
            instance,
            Patch("""[ { "op": "add", "path": "/code", "value": "x" }, { "op": "replace", "path": "/missing", "value": "secret-42" } ]"""),
            CreateWorkflow());

        result.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchConflict);
        result.Error.Message.ShouldContain("operation 1");
        (result.Error.Message + result.Error.Detail).ShouldNotContain("secret-42");
    }

    [Fact]
    public async Task AValidPatch_IsAccepted_AndChangesNothing()
    {
        var instance = await InstanceWithDataAsync("""{"code":"A1","documents":[{"title":"a"},{"title":"b"}]}""");
        var before = instance.LatestData;
        var pending = instance.DataBuffer!.AccumulatedDelta!.Json;

        var result = await CreateService().PreviewPatchAsync(
            instance,
            Patch("""[ { "op": "remove", "path": "/documents/0" }, { "op": "add", "path": "/documents/-", "value": { "title": "c" } } ]"""),
            CreateWorkflow());

        result.IsSuccess.ShouldBeTrue();
        instance.LatestData.ShouldBeSameAs(before);
        instance.DataBuffer!.AccumulatedDelta!.Json.ShouldBe(pending);
        await _dbContextProvider.DidNotReceive().GetDbContextAsync();
    }

    [Fact]
    public async Task AnInstanceWithoutData_IsPatchedFromAnEmptyObject()
    {
        var instance = InstanceFactory.CreateDefault();

        var added = await CreateService().PreviewPatchAsync(
            instance, Patch("""[ { "op": "add", "path": "/code", "value": "A1" } ]"""), CreateWorkflow());
        var removed = await CreateService().PreviewPatchAsync(
            instance, Patch("""[ { "op": "remove", "path": "/code" } ]"""), CreateWorkflow());

        added.IsSuccess.ShouldBeTrue();
        removed.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchConflict);
    }

    // ── Preview: what the patched document may hold ─────────────────────────

    [Theory]
    [InlineData("ENCRYPTED:AES256:abc")]
    [InlineData("HASHED:SHA256:abc")]
    public async Task AReservedValueTheDataDoesNotHold_IsRefused(string reserved)
    {
        var instance = await InstanceWithDataAsync("""{"code":"A1"}""");

        var result = await CreateService().PreviewPatchAsync(
            instance, Patch($$"""[ { "op": "replace", "path": "/code", "value": "{{reserved}}" } ]"""), CreateWorkflow());

        result.Error.Code.ShouldBe(WorkflowErrorCodes.EncryptedValueReserved);
    }

    [Fact]
    public async Task TheCallersCheck_ReadsThePatchedDocument_AndItsRefusalIsTheAnswer()
    {
        var instance = await InstanceWithDataAsync("""{"code":"A1","documents":[{"title":"a"}]}""");
        JsonElement? seen = null;
        var refusal = Error.Validation(WorkflowErrorCodes.JsonPatchInvalid, "refused by the transition schema");
        var patch = Patch("""[ { "op": "replace", "path": "/documents/0/title", "value": "b" } ]""", verify: element =>
        {
            seen = element.Clone();
            return Result.Fail(refusal);
        });

        var result = await CreateService().PreviewPatchAsync(instance, patch, CreateWorkflow());

        result.Error.ShouldBe(refusal);
        seen!.Value.GetProperty("documents")[0].GetProperty("title").GetString().ShouldBe("b");
        seen.Value.GetProperty("code").GetString().ShouldBe("A1");
    }

    [Fact]
    public async Task TheMasterSchema_ValidatesThePatchedDocument()
    {
        var instance = await InstanceWithDataAsync("""{"code":"A1"}""");

        var result = await CreateService().PreviewPatchAsync(
            instance, Patch("""[ { "op": "add", "path": "/actor", "value": "someone" } ]"""), CreateWorkflow());

        result.Error.Code.ShouldBe(WorkflowErrorCodes.ValidationErrors);
        result.Error.ValidationErrors!.SelectMany(e => e.MemberNames).ShouldContain("actor");
    }

    [Fact]
    public async Task RemovingARequiredField_IsRefusedByTheMasterSchema()
    {
        var instance = await InstanceWithDataAsync("""{"code":"A1"}""");

        var result = await CreateService().PreviewPatchAsync(
            instance, Patch("""[ { "op": "remove", "path": "/code" } ]"""), CreateWorkflow());

        result.Error.Code.ShouldBe(WorkflowErrorCodes.ValidationErrors);
    }

    [Fact]
    public async Task WithoutAMasterSchema_OnlyTheOperationsAreChecked()
    {
        var instance = await InstanceWithDataAsync("""{"code":"A1"}""");

        var result = await CreateService().PreviewPatchAsync(
            instance, Patch("""[ { "op": "add", "path": "/actor", "value": "someone" } ]"""), CreateWorkflow(withSchema: false));

        result.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task WhatThePreviewCannotEvaluate_IsLeftToTheApply()
    {
        var instance = await InstanceWithDataAsync("""{"code":"A1"}""");
        _componentCache.GetSchemaAsync("test-domain", "master", "1.0.0", Arg.Any<CancellationToken>())
            .Returns<Task<Result<SchemaDefinition>>>(_ => throw new InvalidOperationException("cache down"));

        var result = await CreateService().PreviewPatchAsync(
            instance, Patch("""[ { "op": "add", "path": "/actor", "value": "someone" } ]"""), CreateWorkflow());

        result.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task AConflict_IsAnsweredEvenWhenTheSchemaIsUnavailable()
    {
        var instance = await InstanceWithDataAsync("""{"code":"A1"}""");
        _componentCache.GetSchemaAsync("test-domain", "master", "1.0.0", Arg.Any<CancellationToken>())
            .Returns<Task<Result<SchemaDefinition>>>(_ => throw new InvalidOperationException("cache down"));

        var result = await CreateService().PreviewPatchAsync(
            instance, Patch("""[ { "op": "remove", "path": "/name" } ]"""), CreateWorkflow());

        result.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchConflict);
    }

    [Fact]
    public async Task ACancellation_IsNotSwallowed()
    {
        var instance = await InstanceWithDataAsync("""{"code":"A1"}""");
        _componentCache.GetSchemaAsync("test-domain", "master", "1.0.0", Arg.Any<CancellationToken>())
            .Returns<Task<Result<SchemaDefinition>>>(_ => throw new OperationCanceledException());

        await Should.ThrowAsync<OperationCanceledException>(() => CreateService().PreviewPatchAsync(
            instance, Patch("""[ { "op": "add", "path": "/actor", "value": "x" } ]"""), CreateWorkflow()));
    }

    [Fact]
    public async Task KillSwitchOfTheMasterPreview_SkipsOnlyTheMasterSchema()
    {
        _options.InstanceDataWrite.IntakeMasterSchemaPreview = false;
        var instance = await InstanceWithDataAsync("""{"code":"A1"}""");

        var schemaOnly = await CreateService().PreviewPatchAsync(
            instance, Patch("""[ { "op": "add", "path": "/actor", "value": "someone" } ]"""), CreateWorkflow());
        var conflict = await CreateService().PreviewPatchAsync(
            instance, Patch("""[ { "op": "remove", "path": "/name" } ]"""), CreateWorkflow());

        schemaOnly.IsSuccess.ShouldBeTrue();
        conflict.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchConflict);
    }

    // ── The apply ───────────────────────────────────────────────────────────

    [Fact]
    public async Task ABufferedInstance_IsRefused_NeverFoldedIntoAMerge()
    {
        var instance = await InstanceWithDataAsync("""{"code":"A1"}""");
        var before = instance.DataBuffer!.AccumulatedDelta!.Json;

        var refused = await Should.ThrowAsync<InstanceDataPatchRefusedException>(() => CreateService().AppendPatchAsync(
            instance, Patch("""[ { "op": "replace", "path": "/code", "value": "B2" } ]"""),
            VersionStrategy.IncreasePatch, CreateWorkflow(), touchInstance: true));

        refused.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchInvalid);
        instance.DataBuffer!.AccumulatedDelta!.Json.ShouldBe(before);
        await _dbContextProvider.DidNotReceive().GetDbContextAsync();
    }

    // ── The version plan ────────────────────────────────────────────────────

    [Fact]
    public void TheFirstRow_TakesTheDefaultVersion_InTheCanonicalForm()
    {
        var plan = InstanceDataWriteService.PlanPatch(
            head: null, new JsonData("""{"b":1,"a":{"d":2,"c":3}}"""), VersionStrategy.IncreaseMinor, JsonNumberPolicy.Legacy);

        plan.Version.ShouldBe(WorkflowConstants.DefaultVersion);
        plan.IsDuplicate.ShouldBeFalse();
        plan.Content.Json.ShouldBe(Canonical("""{"a":{"c":3,"d":2},"b":1}"""));
    }

    [Fact]
    public void ANewResult_IncrementsTheHeadVersion_ByTheStrategy()
    {
        var head = Head("1.0.3", """{"code":"A1"}""");

        var plan = InstanceDataWriteService.PlanPatch(
            head, new JsonData("""{"code":"B2"}"""), VersionStrategy.IncreaseMinor, JsonNumberPolicy.Legacy);

        plan.Version.ShouldBe(InstanceData.IncrementVersion("1.0.3", VersionStrategy.IncreaseMinor));
        plan.IsDuplicate.ShouldBeFalse();
    }

    [Fact]
    public void AResultEqualToTheHead_IsADuplicate_WhateverTheKeyOrder()
    {
        var head = Head("1.0.3", """{"code":"A1","documents":[{"title":"a"}]}""");

        var plan = InstanceDataWriteService.PlanPatch(
            head, new JsonData("""{"documents":[{"title":"a"}],"code":"A1"}"""), VersionStrategy.IncreasePatch,
            JsonNumberPolicy.Legacy);

        plan.IsDuplicate.ShouldBeTrue();
    }

    [Fact]
    public void ARemovedKey_IsNotADuplicate_TheResultReplacesTheHead()
    {
        // A merge cannot remove a key; a patch result is the whole document, never merged onto the head.
        var head = Head("1.0.3", """{"code":"A1","name":"x"}""");

        var plan = InstanceDataWriteService.PlanPatch(
            head, new JsonData("""{"code":"A1"}"""), VersionStrategy.IncreasePatch, JsonNumberPolicy.Legacy);

        plan.IsDuplicate.ShouldBeFalse();
        plan.Content.JsonElement.TryGetProperty("name", out _).ShouldBeFalse();
    }

    [Fact]
    public void ANullValue_IsKept_UnlikeAMergeBody()
    {
        // A merge leaves a stored key in place on null; a patch result is the document itself.
        var plan = InstanceDataWriteService.PlanPatch(
            Head("1.0.3", """{"code":"A1","profile":{"phone":"5"}}"""),
            new JsonData("""{"code":null,"profile":{"phone":null}}"""), VersionStrategy.IncreasePatch, JsonNumberPolicy.Legacy);

        plan.Content.JsonElement.GetProperty("code").ValueKind.ShouldBe(JsonValueKind.Null);
        plan.Content.JsonElement.GetProperty("profile").GetProperty("phone").ValueKind.ShouldBe(JsonValueKind.Null);
        plan.IsDuplicate.ShouldBeFalse();
    }

    [Fact]
    public void WithoutAStrategy_TheVersionStaysOnItsLine()
    {
        var head = Head("1.0.3", """{"code":"A1"}""");

        var plan = InstanceDataWriteService.PlanPatch(
            head, new JsonData("""{"code":"B2"}"""), versionStrategy: null, JsonNumberPolicy.Legacy);

        plan.Version.ShouldBe(InstanceData.IncrementVersion("1.0.3", VersionStrategy.None));
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private InstanceDataWriteService CreateService() => new(
        _dbContextProvider,
        _serviceProvider,
        new JsonSchemaValidator(),
        Options.Create(_options),
        NullLogger<InstanceDataWriteService>.Instance);

    private static InstanceDataPatch Patch(string operations, Func<JsonElement, Result>? verify = null)
    {
        var document = JsonPatchDocument.Parse(JsonSerializer.Deserialize<JsonElement>(operations));
        document.IsSuccess.ShouldBeTrue();
        return new InstanceDataPatch(document.Value!) { VerifyResult = verify };
    }

    private static string Canonical(string json)
        => InstanceDataWriteService.PlanPatch(null, new JsonData(json), null, JsonNumberPolicy.Legacy).Content.Json;

    private static InstanceDataHeadRow Head(string version, string json)
    {
        var canonical = JsonCanonicalizer.MergeAndCanonicalize(
            JsonDocument.Parse("{}").RootElement, JsonDocument.Parse(json).RootElement, JsonNumberPolicy.Legacy);
        return new InstanceDataHeadRow
        {
            Id = Guid.NewGuid(), Version = version, DataHash = canonical.DataHash, Data = canonical.NormalizedJson, LineMax = 3
        };
    }

    /// <summary>An instance whose in-memory latest data is <paramref name="json"/>, seeded through the buffered append.</summary>
    private async Task<Instance> InstanceWithDataAsync(string json)
    {
        var instance = InstanceFactory.CreateDefault();
        instance.EnableDataBuffering();
        await CreateService().AppendAsync(instance, new JsonData(json), VersionStrategy.IncreaseMinor);
        return instance;
    }

    private void UseSchema(string schemaJson)
    {
        var schema = JsonSerializer.Deserialize<SchemaDefinition>(
            $$"""{ "type": "JSON", "schema": {{schemaJson}} }""",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        schema.SetReference(new Reference("master", "test-domain", "sys-schemas", "1.0.0"));
        _componentCache.GetSchemaAsync("test-domain", "master", "1.0.0", Arg.Any<CancellationToken>())
            .Returns(Result<SchemaDefinition>.Ok(schema));
    }

    private static BBT.Workflow.Definitions.Workflow CreateWorkflow(bool withSchema = true)
    {
        var json = """
                   {
                       "type": "F",
                       "timeout": null,
                       "labels": [],
                       "functions": [],
                       "features": [],
                       "states": [
                           {"key": "state1", "stateType": "Intermediate", "transitions": []}
                       ],
                       "sharedTransitions": [],
                       "extensions": [],
                       "startTransition": {"key": "start", "from": null, "target": "state1", "triggerType": "Manual", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [], "view": null}
                   }
                   """;
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };
        var workflow = JsonSerializer.Deserialize<BBT.Workflow.Definitions.Workflow>(json, options)!;
        workflow.SetReference(new Reference("test-workflow", "test-domain", "sys-flows", "1.0.0"));
        if (withSchema)
            workflow.SetSchema(new Reference("master", "test-domain", "sys-schemas", "1.0.0"));
        return workflow;
    }
}
