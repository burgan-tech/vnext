using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Results;
using BBT.Aether.Users;
using BBT.Workflow.Authorization;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.Policies;
using BBT.Workflow.Definitions.Specifications;
using BBT.Workflow.Execution.Transitions;
using BBT.Workflow.Instances;
using BBT.Workflow.Validation;
using BBT.Workflow.Versions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Execution.Validation;

/// <summary>
/// vnext#1233: an <c>updateData</c> whose transition takes JSON Patch validates on its own chain — request, policy,
/// addressability, then the operations previewed on the stored data — and none of the merge checks reads the operations
/// as if they were data.
/// </summary>
public class TransitionValidationServiceJsonPatchTests
{
    private const string MasterSchema = """
        { "type": "object", "properties": {
            "documents": { "type": "array", "items": { "type": "object", "properties": {
                "title": { "type": "string" },
                "addedBy": { "type": "string", "x-roles": [ { "role": "morph-idm.auditor", "grant": "allow" } ] } } } },
            "caseRef": { "type": "string" } } }
        """;

    private readonly ITransitionSpecification _policy = Substitute.For<ITransitionSpecification>();
    private readonly IJsonSchemaValidator _schemaValidator = Substitute.For<IJsonSchemaValidator>();
    private readonly IInstanceDataWriteService _dataWriteService = Substitute.For<IInstanceDataWriteService>();
    private readonly WorkflowExecutionOptions _options = new();
    private readonly IComponentCacheStore _cache = Substitute.For<IComponentCacheStore>();
    private readonly TransitionValidationService _service;

    public TransitionValidationServiceJsonPatchTests()
    {
        _policy.IsApplicable(default!).ReturnsForAnyArgs(true);
        _policy.IsSatisfiedBy(default!).ReturnsForAnyArgs(Result.Ok());
        _dataWriteService.PreviewPatchAsync(default!, default!, default!, default, default).ReturnsForAnyArgs(Result.Ok());

        var master = new Reference("master", "test-domain", "sys-schemas", "1.0.0");
        var schema = JsonSerializer.Deserialize<SchemaDefinition>(
            $$"""{ "type": "master", "schema": {{MasterSchema}} }""",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        schema.SetReference(master);
        _cache.GetSchemaAsync(master.Domain, master.Key, master.Version, Arg.Any<CancellationToken>())
            .Returns(Result<SchemaDefinition>.Ok(schema));

        var roles = Substitute.For<ICallerRoleResolver>();
        roles.ResolveRolesAsync(Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<CancellationToken>())
            .Returns(Result<string[]?>.Ok(["morph-idm.viewer"]));
        var filter = new SchemaFieldFilterService(_cache,
            new TransitionAuthorizationManager(Substitute.For<ICurrentUser>(), Substitute.For<IInstanceTransitionRepository>()),
            roles, new FakeFieldMaskingEngine(),
            Options.Create(new SchemaMaskingOptions()), Options.Create(new SchemaEncryptionOptions()));

        var schemaResolver = Substitute.For<ITransitionSchemaResolver>();
        schemaResolver.ResolveAsync(default!, default!, default!, default, default)
            .ReturnsForAnyArgs(Task.FromResult(Result<Reference?>.Ok(null)));

        _service = new TransitionValidationService(
            new TransitionExecutionPolicy(new CompositeTransitionSpecification(
                [_policy], Substitute.For<ILogger<CompositeTransitionSpecification>>())),
            _schemaValidator,
            _cache,
            Substitute.For<IVersionRegistryWriteGuard>(),
            schemaResolver,
            filter,
            _dataWriteService,
            new JsonPatchInputGate(Options.Create(_options), _cache, schemaResolver, filter, new JsonSchemaValidator()));
    }

    private static TransitionExecutionContext Context(string? body, bool preReserved = false)
    {
        var context = JsonPatchInputGateTests.Context(body, preReserved: preReserved, jsonPatchBody: !preReserved);
        return context;
    }

    [Fact]
    public async Task AJsonPatch_IsPreviewedAsAPatch_NeverMergedOrValidatedAsData()
    {
        var result = await _service.ValidateAsync(
            Context("""[ { "op": "replace", "path": "/caseRef", "value": "x" } ]"""), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _dataWriteService.ReceivedWithAnyArgs(1).PreviewPatchAsync(default!, default!, default!, default, default);
        await _dataWriteService.DidNotReceiveWithAnyArgs().PreviewAppendAsync(default!, default!, default!, default, default);
        _schemaValidator.DidNotReceiveWithAnyArgs().Validate(default, default, default!);
    }

    [Fact]
    public async Task ARequestRefusal_ComesBeforeThePolicy()
    {
        _options.InstanceDataWrite.JsonPatchInput = false;
        _policy.IsSatisfiedBy(default!).ReturnsForAnyArgs(Result.Fail(Error.Forbidden("Transition:Denied", "no")));

        var result = await _service.ValidateAsync(
            Context("""[ { "op": "remove", "path": "/caseRef" } ]"""), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchInputDisabled);
        _policy.DidNotReceiveWithAnyArgs().IsSatisfiedBy(default!);
    }

    [Fact]
    public async Task APolicyRefusal_ComesBeforeAddressability_AndTheData()
    {
        var denied = Error.Forbidden("Transition:Denied", "no");
        _policy.IsSatisfiedBy(default!).ReturnsForAnyArgs(Result.Fail(denied));

        var result = await _service.ValidateAsync(
            Context("""[ { "op": "replace", "path": "/documents/0/addedBy", "value": "x" } ]"""), CancellationToken.None);

        result.Error.ShouldBe(denied);
        await _dataWriteService.DidNotReceiveWithAnyArgs().PreviewPatchAsync(default!, default!, default!, default, default);
    }

    [Fact]
    public async Task AnAddressabilityRefusal_NeverReadsTheData()
    {
        var result = await _service.ValidateAsync(
            Context("""[ { "op": "replace", "path": "/documents/0/addedBy", "value": "x" } ]"""), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchProtectedField);
        await _dataWriteService.DidNotReceiveWithAnyArgs().PreviewPatchAsync(default!, default!, default!, default, default);
    }

    [Fact]
    public async Task AMissingTarget_IsTheConflictThePreviewAnswers()
    {
        var conflict = Error.Conflict(WorkflowErrorCodes.JsonPatchConflict, "JSON Patch operation 0 was refused");
        _dataWriteService.PreviewPatchAsync(default!, default!, default!, default, default).ReturnsForAnyArgs(Result.Fail(conflict));

        var result = await _service.ValidateAsync(
            Context("""[ { "op": "remove", "path": "/caseRef" } ]"""), CancellationToken.None);

        result.Error.ShouldBe(conflict);
    }

    [Fact]
    public async Task AMasterSchemaRefusal_IsFilteredToWhatTheCallerMayKnow()
    {
        _dataWriteService.PreviewPatchAsync(default!, default!, default!, default, default).ReturnsForAnyArgs(Result.Fail(
            Error.Validation(WorkflowErrorCodes.ValidationErrors, "JSON schema validation failed",
            [
                new ValidationResult("Value is not a string", ["caseRef"]),
                new ValidationResult("Value is not a string", ["documents.0.addedBy"]),
            ])));

        var result = await _service.ValidateAsync(
            Context("""[ { "op": "replace", "path": "/caseRef", "value": 1 } ]"""), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchInvalid);
        result.Error.ValidationErrors!.Count.ShouldBe(1);
        result.Error.ValidationErrors[0].MemberNames.ShouldBe(["caseRef"]);
        result.Error.Detail.ShouldBeNull();
    }

    [Fact]
    public async Task AJobReEntry_ChecksThePolicyOnly_TheArrayIsNotANonObjectBodyThere()
    {
        var result = await _service.ValidatePolicyAsync(
            Context("""[ { "op": "remove", "path": "/caseRef" } ]""", preReserved: true), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task WithoutAGate_AJsonPatchIsRefused_NeverMerged()
    {
        var service = new TransitionValidationService(
            new TransitionExecutionPolicy(new CompositeTransitionSpecification(
                [_policy], Substitute.For<ILogger<CompositeTransitionSpecification>>())),
            _schemaValidator, _cache, Substitute.For<IVersionRegistryWriteGuard>(),
            Substitute.For<ITransitionSchemaResolver>(), Substitute.For<ISchemaFieldFilterService>(), _dataWriteService);

        var result = await service.ValidateAsync(
            Context("""[ { "op": "remove", "path": "/caseRef" } ]"""), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchInputDisabled);
    }

    [Fact]
    public async Task AnArrayBodyOnAMergeUpdateData_IsStillANonObjectBody()
    {
        var context = Context("""[ { "op": "remove", "path": "/caseRef" } ]""");
        context.Transition!.SetInputFormat(null);

        var result = await _service.ValidateAsync(context, CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.InstanceDataNotAnObject);
    }
}
