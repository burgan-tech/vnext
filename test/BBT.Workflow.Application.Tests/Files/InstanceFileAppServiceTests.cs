using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Results;
using BBT.Workflow.Authorization;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.Schemas;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using BBT.Workflow.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Files;

/// <summary>
/// Covers <see cref="InstanceFileAppService"/>: the handle is looked up only in the instance's latest data at the
/// schema's x-storage paths; <c>If-None-Match</c> short-circuits the store; with an authorization context the state
/// queryRoles (403) and the path's x-roles (hidden → 404) apply; without one neither runs.
/// </summary>
public sealed class InstanceFileAppServiceTests
{
    private const string Domain = "core";
    private const string Flow = "kyc";
    private const string Binding = "vnext-blob-local";
    private const string ETag = "039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81";

    private const string MasterSchema = """
        { "type": "object", "properties": {
            "passport": { "type": "object", "x-storage": { "binding": "vnext-blob-local" } },
            "docs": { "type": "object", "properties": {
                "tax": { "type": "object", "x-storage": { "binding": "vnext-blob-local" } } } },
            "files": { "type": "array", "items": { "type": "object", "x-storage": { "binding": "vnext-blob-local" } } } } }
        """;

    private readonly IInstanceRepository _repository = Substitute.For<IInstanceRepository>();
    private readonly IComponentCacheStore _cache = Substitute.For<IComponentCacheStore>();
    private readonly IFileOffloadService _offload = Substitute.For<IFileOffloadService>();
    private readonly IFileBlobStore _store = Substitute.For<IFileBlobStore>();
    private readonly ICallerRoleResolver _roles = Substitute.For<ICallerRoleResolver>();
    private readonly ITransitionAuthorizationManager _authz = Substitute.For<ITransitionAuthorizationManager>();
    private readonly IRoleGrantEvaluator _evaluator = Substitute.For<IRoleGrantEvaluator>();
    private readonly Definitions.Workflow _workflow;
    private readonly Instance _instance;
    private readonly InstanceFileAppService _sut;

    private static readonly byte[] Bytes = [1, 2, 3];

    private const string F1 = "0b9f6f3e-1c1a-4a7e-9c55-3f1d2a6b7c80";
    private const string FA = "1a1a1a1a-0000-4000-8000-00000000000a";
    private const string FB = "1b1b1b1b-0000-4000-8000-00000000000b";
    private const string FAbc = "abcabcab-0000-4000-8000-000000000abc";
    private const string FOld = "01d01d01-0000-4000-8000-000000000001";
    private const string FNew = "0e00e00e-0000-4000-8000-000000000002";

    private readonly IRuntimeInfoProvider _runtime = Substitute.For<IRuntimeInfoProvider>();
    private FileStorageOptions _options = new();

    public InstanceFileAppServiceTests() : this(MasterSchema) { }

    private InstanceFileAppServiceTests(string masterSchema)
    {
        _workflow = Definitions.Workflow.Create();
        _workflow.SetReference(new Reference(Flow, Domain, "sys-flows", "1.0.0"));
        _workflow.SetType("F");
        _workflow.SetSchema(new Reference("master", Domain, "sys-schemas", "1.0.0"));
        _cache.GetFlowAsync(Domain, Flow, "1.0.0", Arg.Any<CancellationToken>())
            .Returns(Result<Definitions.Workflow>.Ok(_workflow));
        UseSchema(masterSchema);

        _instance = Instance.Create(Guid.NewGuid(), Flow, "1.0.0", key: "customer-1");
        _repository.FindByIdentifierAsReadOnlyAsync(_instance.Id.ToString(), Arg.Any<CancellationToken>())
            .Returns(_instance);

        _store.GetAsync(Binding, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Result<byte[]>.Ok(Bytes));
        _roles.ResolveRolesAsync(Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<CancellationToken>())
            .Returns(Result<string[]?>.Ok(["customer"]));
        _authz.IsQueryAllowedAsync(default!, default!, default, default, default).ReturnsForAnyArgs(true);
        _authz.CreateEvaluatorAsync(default, default, default, default!, default).ReturnsForAnyArgs(_evaluator);
        _evaluator.IsAnyRoleAllowed(default, default!, default).ReturnsForAnyArgs(true);

        _sut = CreateSut();
    }

    private InstanceFileAppService CreateSut(Microsoft.Extensions.Logging.ILogger<InstanceFileAppService>? logger = null)
    {
        _runtime.When(r => r.Check(Arg.Is<string>(d => d != Domain)))
            .Do(ci => throw new BBT.Workflow.ExceptionHandling.NotFoundDomainException(ci.Arg<string>(), Domain));
        return new InstanceFileAppService(
            _repository, _cache, _offload, _store, _roles, _authz, _runtime,
            Microsoft.Extensions.Options.Options.Create(_options), logger ?? NullLogger<InstanceFileAppService>.Instance);
    }

    private void UseSchema(string masterSchema)
    {
        var schema = JsonSerializer.Deserialize<SchemaDefinition>(
            $$"""{ "type": "JSON", "schema": {{masterSchema}} }""",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        schema.SetReference(new Reference("master", Domain, "sys-schemas", "1.0.0"));
        _cache.GetSchemaAsync(Domain, "master", "1.0.0", Arg.Any<CancellationToken>())
            .Returns(Result<SchemaDefinition>.Ok(schema));
        _offload.GetFieldsAsync(Arg.Any<Definitions.Workflow>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<FileStorageField>>.Ok(FileStorageSchemaParser.Parse(schema.Schema)));
    }

    private string Handle(string file) =>
        $$"""{ "component": "{{Binding}}", "file": "{{file}}", "name": "p.pdf", "mimeType": "application/pdf", "size": 3, "eTag": "{{ETag}}", "owner": { "domain": "{{Domain}}", "flow": "{{Flow}}", "instance": "{{_instance.Id}}" } }""";

    private InstanceFileRequest Request(string file, string? ifNoneMatch = null, AuthorizationRequestContext? auth = null)
        => new(Domain, Flow, _instance.Id.ToString(), file, ifNoneMatch, auth);

    private static readonly AuthorizationRequestContext Caller =
        new(new Dictionary<string, string?> { ["role"] = "customer" });

    [Fact]
    public async Task FileInLatestData_ReturnsBytesFromTheStoreAndTheHandle()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}}, "other": 1 }""");

        var result = await _sut.ReadAsync(Request(F1), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.NotModified.ShouldBeFalse();
        result.Value.Bytes.ShouldBe(Bytes);
        result.Value.Path.ShouldBe("passport");
        result.Value.Handle.File.ShouldBe(F1);
        result.Value.Handle.MimeType.ShouldBe("application/pdf");
        result.Value.Handle.ETag.ShouldBe(ETag);
        await _store.Received(1).GetAsync(Binding, F1, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FileInArrayItem_IsFoundByItsId()
    {
        Seed("1.0.0", $$"""{ "files": [ {{Handle(FA)}}, {{Handle(FB)}} ] }""");

        var result = await _sut.ReadAsync(Request(FB), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.Path.ShouldBe("files[1]");
        await _store.Received(1).GetAsync(Binding, FB, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FileIdComparison_IsOrdinal()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(FAbc)}} }""");

        var result = await _sut.ReadAsync(Request(FAbc.ToUpperInvariant()), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileNotFound);
    }

    [Fact]
    public async Task FileOnlyInAnOlderVersion_IsNotFound()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(FOld)}} }""");
        Seed("1.0.1", $$"""{ "passport": {{Handle(FNew)}} }""");

        var result = await _sut.ReadAsync(Request(FOld), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileNotFound);
        await _store.DidNotReceiveWithAnyArgs().GetAsync(default!, default!, default);
    }

    [Fact]
    public async Task HandleOutsideAnXStoragePath_IsNotFound()
    {
        Seed("1.0.0", $$"""{ "elsewhere": {{Handle(F1)}} }""");

        var result = await _sut.ReadAsync(Request(F1), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileNotFound);
    }

    [Fact]
    public async Task UnknownInstance_IsNotFound()
    {
        var result = await _sut.ReadAsync(
            new InstanceFileRequest(Domain, Flow, Guid.NewGuid().ToString(), F1, null, null), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileNotFound);
    }

    [Fact]
    public async Task InstanceOfAnotherFlow_IsNotFound()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");

        var result = await _sut.ReadAsync(
            new InstanceFileRequest(Domain, "other-flow", _instance.Id.ToString(), F1, null, null), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileNotFound);
    }

    [Theory]
    [InlineData("\"039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81\"")]
    [InlineData("W/\"039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81\"")]
    [InlineData("\"zzz\", \"039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81\"")]
    [InlineData("*")]
    public async Task IfNoneMatchOnTheETag_IsNotModified_WithoutAStoreRead(string ifNoneMatch)
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");

        var result = await _sut.ReadAsync(Request(F1, ifNoneMatch), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.NotModified.ShouldBeTrue();
        result.Value.Bytes.ShouldBeNull();
        await _store.DidNotReceiveWithAnyArgs().GetAsync(default!, default!, default);
    }

    [Theory]
    [InlineData("039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81")]
    [InlineData("\"other\"")]
    public async Task IfNoneMatchOnAnotherTagOrUnquoted_ReadsTheStore(string ifNoneMatch)
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");

        var result = await _sut.ReadAsync(Request(F1, ifNoneMatch), CancellationToken.None);

        result.Value!.NotModified.ShouldBeFalse();
        result.Value.Bytes.ShouldBe(Bytes);
    }

    [Fact]
    public async Task StoreFailure_IsPropagated()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        _store.GetAsync(Binding, F1, Arg.Any<CancellationToken>())
            .Returns(Result<byte[]>.Fail(WorkflowErrors.FileStoreUnavailable(Binding)));

        var result = await _sut.ReadAsync(Request(F1), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileStoreUnavailable);
    }

    [Fact]
    public async Task WithAuthorization_QueryRolesDeny_IsForbidden()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        _authz.IsQueryAllowedAsync(default!, default!, default, default, default).ReturnsForAnyArgs(false);

        var result = await _sut.ReadAsync(Request(F1, auth: Caller), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.AuthorizationRoleDenied);
        await _store.DidNotReceiveWithAnyArgs().GetAsync(default!, default!, default);
        await _authz.Received(1).IsQueryAllowedAsync(
            _workflow, _instance, Arg.Is<IReadOnlyCollection<string>?>(r => r != null && r.Contains("customer")),
            Caller, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithAuthorization_XRolesOnTheArrayDenied_HidesTheFile()
    {
        var sut = WithRoles("""
            { "type": "object", "properties": {
            "files": { "type": "array", "x-roles": [ { "role": "officer", "grant": "allow" } ],
                       "items": { "type": "object", "x-storage": { "binding": "vnext-blob-local" } } } } }
            """);
        Seed("1.0.0", $$"""{ "files": [ {{Handle(F1)}} ] }""");
        _evaluator.IsAnyRoleAllowed(default, default!, default).ReturnsForAnyArgs(false);

        var result = await sut.ReadAsync(Request(F1, auth: Caller), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileNotFound);
        await _store.DidNotReceiveWithAnyArgs().GetAsync(default!, default!, default);
        _evaluator.Received(1).IsAnyRoleAllowed(
            Arg.Any<IReadOnlyCollection<string>?>(),
            Arg.Is<IReadOnlyCollection<RoleGrant>>(g => g.Count == 1),
            Arg.Any<Transition?>());
    }

    [Fact]
    public async Task WithAuthorization_XRolesOnAnAncestorDenied_HidesTheFile()
    {
        var sut = WithRoles("""
            { "type": "object", "properties": {
            "docs": { "type": "object", "x-roles": [ { "role": "officer", "grant": "allow" } ], "properties": {
                "tax": { "type": "object", "x-roles": [ { "role": "customer", "grant": "allow" } ],
                         "x-storage": { "binding": "vnext-blob-local" } } } } } }
            """);
        Seed("1.0.0", $$"""{ "docs": { "tax": {{Handle(F1)}} } }""");
        // The leaf allows the caller, the ancestor does not: every guarded prefix must allow.
        _evaluator.IsAnyRoleAllowed(Arg.Any<IReadOnlyCollection<string>?>(),
                Arg.Is<IReadOnlyCollection<RoleGrant>>(g => GrantRole(g) == "officer"), Arg.Any<Transition?>())
            .Returns(false);

        var result = await sut.ReadAsync(Request(F1, auth: Caller), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileNotFound);
    }

    [Fact]
    public async Task WithAuthorization_XRolesAllowed_ReadsTheFile()
    {
        var sut = WithRoles("""
            { "type": "object", "properties": {
            "files": { "type": "array", "x-roles": [ { "role": "customer", "grant": "allow" } ],
                       "items": { "type": "object", "x-storage": { "binding": "vnext-blob-local" } } } } }
            """);
        Seed("1.0.0", $$"""{ "files": [ {{Handle(F1)}} ] }""");

        var result = await sut.ReadAsync(Request(F1, auth: Caller), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.Bytes.ShouldBe(Bytes);
    }

    [Fact]
    public async Task WithAuthorization_RoleResolutionFailure_IsADenial()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        _roles.ResolveRolesAsync(Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<CancellationToken>())
            .Returns(Result<string[]?>.Fail(Error.Failure("roles:down", "provider down")));

        var result = await _sut.ReadAsync(Request(F1, auth: Caller), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        await _store.DidNotReceiveWithAnyArgs().GetAsync(default!, default!, default);
    }

    [Fact]
    public async Task WithoutAuthorization_NeitherCheckRuns()
    {
        var sut = WithRoles("""
            { "type": "object", "properties": {
            "files": { "type": "array", "x-roles": [ { "role": "officer", "grant": "allow" } ],
                       "items": { "type": "object", "x-storage": { "binding": "vnext-blob-local" } } } } }
            """);
        Seed("1.0.0", $$"""{ "files": [ {{Handle(F1)}} ] }""");
        _authz.IsQueryAllowedAsync(default!, default!, default, default, default).ReturnsForAnyArgs(false);
        _evaluator.IsAnyRoleAllowed(default, default!, default).ReturnsForAnyArgs(false);

        var result = await sut.ReadAsync(Request(F1), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.Bytes.ShouldBe(Bytes);
        await _roles.DidNotReceiveWithAnyArgs().ResolveRolesAsync(default, default);
        await _authz.DidNotReceiveWithAnyArgs().IsQueryAllowedAsync(default!, default!, default, default, default);
        await _authz.DidNotReceiveWithAnyArgs().CreateEvaluatorAsync(default, default, default, default!, default);
    }

    // ── I1: the stored record alone is not trusted ──────────────────────────────────────────────────────────

    private string RawHandle(string component, string file) =>
        $$"""{ "component": "{{component}}", "file": "{{file}}", "size": 3, "eTag": "{{ETag}}", "owner": { "domain": "{{Domain}}", "flow": "{{Flow}}", "instance": "{{_instance.Id}}" } }""";

    [Fact]
    public async Task StoredHandleWithAForeignComponent_IsNotFound_AndTheStoreIsNeverCalled()
    {
        Seed("1.0.0", $$"""{ "passport": {{RawHandle("other-bucket", F1)}} }""");

        var result = await _sut.ReadAsync(Request(F1), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileNotFound);
        await _store.DidNotReceiveWithAnyArgs().GetAsync(default!, default!, default);
    }

    [Theory]
    [InlineData("../secrets/key")]
    [InlineData("not-a-guid")]
    [InlineData("0b9f6f3e1c1a4a7e9c553f1d2a6b7c80")]
    public async Task RequestedOrStoredFileThatIsNotAGuid_IsNotFound_AndTheStoreIsNeverCalled(string file)
    {
        Seed("1.0.0", $$"""{ "passport": {{RawHandle(Binding, file)}} }""");

        var result = await _sut.ReadAsync(Request(file), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileNotFound);
        await _store.DidNotReceiveWithAnyArgs().GetAsync(default!, default!, default);
    }

    [Fact]
    public async Task StoredHandleOfAnAllowedBinding_IsRead()
    {
        _options = new FileStorageOptions { AllowedBindings = ["vnext-blob-parent"] };
        var sut = CreateSut();
        _store.GetAsync("vnext-blob-parent", F1, Arg.Any<CancellationToken>()).Returns(Result<byte[]>.Ok(Bytes));
        Seed("1.0.0", $$"""{ "passport": {{RawHandle("vnext-blob-parent", F1)}} }""");

        var result = await sut.ReadAsync(Request(F1), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _store.Received(1).GetAsync("vnext-blob-parent", F1, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task StoredHandleWithAnEmptyETag_IsNotFound()
    {
        Seed("1.0.0", $$"""{ "passport": { "component": "{{Binding}}", "file": "{{F1}}", "size": 3, "eTag": "", "owner": { "domain": "d", "flow": "f", "instance": "i" } } }""");

        var result = await _sut.ReadAsync(Request(F1), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileNotFound);
    }

    // ── I3 / M3 / M4 ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task SchemaUnavailable_Is503()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        _offload.GetFieldsAsync(Arg.Any<Definitions.Workflow>(), Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<FileStorageField>>.Fail(WorkflowErrors.FileSchemaUnavailable("master")));

        var result = await _sut.ReadAsync(Request(F1), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileSchemaUnavailable);
        await _store.DidNotReceiveWithAnyArgs().GetAsync(default!, default!, default);
    }

    /// <summary>queryRoles are decided before the file is located: a denied caller gets 403 for a file that does not exist too.</summary>
    [Fact]
    public async Task WithAuthorization_QueryRolesDeny_IsForbidden_EvenForAMissingFile()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        _authz.IsQueryAllowedAsync(default!, default!, default, default, default).ReturnsForAnyArgs(false);

        var missing = await _sut.ReadAsync(Request(FB, auth: Caller), CancellationToken.None);
        var present = await _sut.ReadAsync(Request(F1, auth: Caller), CancellationToken.None);

        missing.Error.Code.ShouldBe(WorkflowErrorCodes.AuthorizationRoleDenied);
        present.Error.Code.ShouldBe(WorkflowErrorCodes.AuthorizationRoleDenied);
        await _offload.DidNotReceiveWithAnyArgs().GetFieldsAsync(default!, default);
    }

    [Fact]
    public async Task ForeignRouteDomain_IsNotFoundDomain_LikeTheDataFunction()
    {
        await Should.ThrowAsync<BBT.Workflow.ExceptionHandling.NotFoundDomainException>(
            () => _sut.ReadAsync(new InstanceFileRequest("other-domain", Flow, _instance.Id.ToString(), F1, null, null), CancellationToken.None));
        await _repository.DidNotReceiveWithAnyArgs().FindByIdentifierAsReadOnlyAsync(default!, default);
    }

    private InstanceFileAppService WithRoles(string masterSchema)
    {
        UseSchema(masterSchema);
        return _sut;
    }

    private static string? GrantRole(IReadOnlyCollection<RoleGrant> grants)
    {
        foreach (var g in grants)
            return g.Role;
        return null;
    }

    /// <summary>The aggregate's persisted-row hook is internal to Domain; same reflection the benchmarks use.</summary>
    private void Seed(string version, string json)
    {
        var ctor = typeof(InstanceData).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(Guid), typeof(Guid), typeof(string), typeof(JsonData), typeof(bool)])!;
        var row = (InstanceData)ctor.Invoke([Guid.NewGuid(), _instance.Id, version, new JsonData(json), true]);
        typeof(Instance).GetMethod("AcceptPersistedData", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(_instance, [row]);
    }

    // vnext-client-sdk-core#145 — the read path verifies the stored bytes against the handle.
    [Fact]
    public async Task StoredBytesThatAreAChunkedFrameOfTheFile_AreRecovered()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        var frame = System.Text.Encoding.ASCII.GetBytes("3\r\n").Concat(Bytes)
            .Concat(System.Text.Encoding.ASCII.GetBytes("\r\n0\r\nchecksum-crc32:AbCd1234\r\n\r\n")).ToArray();
        _store.GetAsync(Binding, F1, Arg.Any<CancellationToken>()).Returns(Result<byte[]>.Ok(frame));

        var result = await _sut.ReadAsync(Request(F1), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.Bytes.ShouldBe(Bytes);
    }

    [Theory]
    [InlineData(new byte[] { 1, 2 })]            // shorter than the handle
    [InlineData(new byte[] { 1, 2, 4 })]         // same length, other bytes
    [InlineData(new byte[] { 1, 2, 3, 4 })]      // longer, not a frame
    public async Task StoredBytesThatDoNotMatchTheHandle_AreRefusedWith503(byte[] stored)
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        _store.GetAsync(Binding, F1, Arg.Any<CancellationToken>()).Returns(Result<byte[]>.Ok(stored));

        var result = await _sut.ReadAsync(Request(F1), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileStoreUnavailable);
    }

    // Streamed reads (functions/file, internal/file): the binding answers the whole object, verified before serving.
    [Fact]
    public async Task Open_IntactObject_IsServedAsAStream()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        _store.GetAsync(Binding, F1, Arg.Any<CancellationToken>()).Returns(Result<byte[]>.Ok(Bytes));

        var result = await _sut.OpenAsync(Request(F1), CancellationToken.None);

        var served = new System.IO.MemoryStream();
        await result.Value!.Content!.CopyToAsync(served);
        served.ToArray().ShouldBe(Bytes);
    }

    [Fact]
    public async Task Open_ChunkedFramedObject_IsRecovered()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        var frame = System.Text.Encoding.ASCII.GetBytes("3\r\n").Concat(Bytes)
            .Concat(System.Text.Encoding.ASCII.GetBytes("\r\n0\r\nchecksum-crc32:AbCd1234\r\n\r\n")).ToArray();
        _store.GetAsync(Binding, F1, Arg.Any<CancellationToken>()).Returns(Result<byte[]>.Ok(frame));

        var result = await _sut.OpenAsync(Request(F1), CancellationToken.None);

        var served = new System.IO.MemoryStream();
        await result.Value!.Content!.CopyToAsync(served);
        served.ToArray().ShouldBe(Bytes);
    }

    [Fact]
    public async Task Open_ChangedBytes_Is503()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        _store.GetAsync(Binding, F1, Arg.Any<CancellationToken>()).Returns(Result<byte[]>.Ok(new byte[] { 9, 9, 9 }));

        (await _sut.OpenAsync(Request(F1), CancellationToken.None)).Error.Code.ShouldBe(WorkflowErrorCodes.FileStoreUnavailable);
    }

    [Fact]
    public async Task Open_IfNoneMatch_DoesNotOpenTheStore()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");

        var result = await _sut.OpenAsync(Request(F1, ifNoneMatch: $"\"{ETag}\""), CancellationToken.None);

        result.Value!.NotModified.ShouldBeTrue();
        await _store.DidNotReceiveWithAnyArgs().GetAsync(default!, default!, default);
    }

    // ── vnext#1264: a missing object is not an outage; revalidation re-authorizes; HEAD never reads the store ────

    [Fact]
    public async Task Open_ObjectGoneFromTheStore_IsFileObjectMissing_NotAnOutage()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        _store.GetAsync(Binding, F1, Arg.Any<CancellationToken>())
            .Returns(Result<byte[]>.Fail(WorkflowErrors.FileObjectMissing(Binding, F1)));

        var result = await _sut.OpenAsync(Request(F1), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileObjectMissing);
        result.Error.Code.ShouldNotBe(WorkflowErrorCodes.FileNotFound);
    }

    [Fact]
    public async Task Open_RevokedQueryRoleWithACurrentETag_IsForbidden_NotA304()
    {
        // The browser kept a copy and revalidates it with the file's ETag. The role was revoked since: the answer is
        // the denial, never "not modified" (which would let the browser open its copy).
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        _authz.IsQueryAllowedAsync(default!, default!, default, default, default).ReturnsForAnyArgs(false);

        var result = await _sut.OpenAsync(Request(F1, ifNoneMatch: $"\"{ETag}\"", auth: Caller), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.AuthorizationRoleDenied);
        await _store.DidNotReceiveWithAnyArgs().GetAsync(default!, default!, default);
    }

    [Fact]
    public async Task Open_RevokedXRoleWithACurrentETag_HidesTheFile_NotA304()
    {
        var sut = WithRoles("""
            { "type": "object", "properties": {
            "passport": { "type": "object", "x-roles": [ { "role": "officer", "grant": "allow" } ],
                          "x-storage": { "binding": "vnext-blob-local" } } } }
            """);
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        _evaluator.IsAnyRoleAllowed(default, default!, default).ReturnsForAnyArgs(false);

        var result = await sut.OpenAsync(Request(F1, ifNoneMatch: $"\"{ETag}\"", auth: Caller), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileNotFound);
        await _store.DidNotReceiveWithAnyArgs().GetAsync(default!, default!, default);
    }

    [Fact]
    public async Task Stat_ReturnsTheHandle_WithoutReadingTheStore()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");

        var result = await _sut.StatAsync(Request(F1), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.Handle.Size.ShouldBe(3);
        result.Value.Handle.ETag.ShouldBe(ETag);
        result.Value.Path.ShouldBe("passport");
        result.Value.Content.ShouldBeNull();
        result.Value.NotModified.ShouldBeFalse();
        await _store.DidNotReceiveWithAnyArgs().GetAsync(default!, default!, default);
    }

    [Fact]
    public async Task Stat_IfNoneMatchOnTheETag_IsNotModified()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");

        var result = await _sut.StatAsync(Request(F1, ifNoneMatch: $"\"{ETag}\""), CancellationToken.None);

        result.Value!.NotModified.ShouldBeTrue();
        await _store.DidNotReceiveWithAnyArgs().GetAsync(default!, default!, default);
    }

    [Fact]
    public async Task Stat_AppliesTheSameLookupAndAuthorizationAsARead()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");

        (await _sut.StatAsync(Request(FA), CancellationToken.None)).Error.Code.ShouldBe(WorkflowErrorCodes.FileNotFound);

        _authz.IsQueryAllowedAsync(default!, default!, default, default, default).ReturnsForAnyArgs(false);
        (await _sut.StatAsync(Request(F1, auth: Caller), CancellationToken.None))
            .Error.Code.ShouldBe(WorkflowErrorCodes.AuthorizationRoleDenied);
    }

    [Fact]
    public async Task LastModified_IsWhenTheVersionCarryingTheHandleWasWritten()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        var written = new DateTimeOffset(DateTime.SpecifyKind(_instance.LatestData!.EnteredAt, DateTimeKind.Utc));

        (await _sut.OpenAsync(Request(F1), CancellationToken.None)).Value!.LastModified.ShouldBe(written);
        (await _sut.StatAsync(Request(F1), CancellationToken.None)).Value!.LastModified.ShouldBe(written);
        (await _sut.OpenAsync(Request(F1, ifNoneMatch: $"\"{ETag}\""), CancellationToken.None)).Value!.LastModified.ShouldBe(written);
    }

    private DateTimeOffset Written() =>
        new(DateTime.SpecifyKind(_instance.LatestData!.EnteredAt, DateTimeKind.Utc));

    [Theory]
    [InlineData(0)]
    [InlineData(60)]
    public async Task Open_IfModifiedSinceAtOrAfterTheVersion_IsNotModified_WithoutReadingTheStore(int secondsAfter)
    {
        // A date-only revalidation used to download and verify the whole object before the framework answered 304.
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        // An HTTP date has whole seconds: the request carries the truncated time the response gave.
        var since = DateTimeOffset.FromUnixTimeSeconds(Written().ToUnixTimeSeconds() + secondsAfter);

        var result = await _sut.OpenAsync(Request(F1) with { IfModifiedSince = since }, CancellationToken.None);

        result.Value!.NotModified.ShouldBeTrue();
        result.Value.Content.ShouldBeNull();
        await _store.DidNotReceiveWithAnyArgs().GetAsync(default!, default!, default);
    }

    [Fact]
    public async Task Open_IfModifiedSinceBeforeTheVersion_ReadsTheFile()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");

        var result = await _sut.OpenAsync(
            Request(F1) with { IfModifiedSince = Written().AddSeconds(-2) }, CancellationToken.None);

        result.Value!.NotModified.ShouldBeFalse();
        result.Value.Content.ShouldNotBeNull();
    }

    [Fact]
    public async Task Open_IfNoneMatchThatDoesNotMatch_DecidesAlone_AndTheDateIsIgnored()
    {
        // RFC 9110 §13.1.3: a recipient ignores If-Modified-Since when the request has If-None-Match.
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");

        var result = await _sut.OpenAsync(
            Request(F1, ifNoneMatch: "\"another\"") with { IfModifiedSince = Written().AddDays(1) }, CancellationToken.None);

        result.Value!.NotModified.ShouldBeFalse();
        result.Value.Content.ShouldNotBeNull();
    }

    [Fact]
    public async Task Stat_IfModifiedSinceAtTheVersion_IsNotModified()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");

        var result = await _sut.StatAsync(Request(F1) with { IfModifiedSince = Written() }, CancellationToken.None);

        result.Value!.NotModified.ShouldBeTrue();
    }

    [Fact]
    public async Task IfModifiedSince_DoesNotBypassAuthorization()
    {
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        _authz.IsQueryAllowedAsync(default!, default!, default, default, default).ReturnsForAnyArgs(false);

        var result = await _sut.OpenAsync(
            Request(F1, auth: Caller) with { IfModifiedSince = Written() }, CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.AuthorizationRoleDenied);
    }

    [Fact]
    public async Task AccessLog_SaysWhatTheCallerWasGiven_OnlyAReadMeansBytes()
    {
        // The line used to say "File read" for a HEAD and a 304 too, so a count of it overstated the downloads.
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        var logger = new RecordingLogger();
        var sut = CreateSut(logger);

        await sut.OpenAsync(Request(F1), CancellationToken.None);
        await sut.ReadAsync(Request(F1), CancellationToken.None);
        await sut.StatAsync(Request(F1), CancellationToken.None);
        await sut.OpenAsync(Request(F1, ifNoneMatch: $"\"{ETag}\""), CancellationToken.None);
        await sut.StatAsync(Request(F1, ifNoneMatch: $"\"{ETag}\""), CancellationToken.None);

        logger.FileAccesses.ShouldBe(["read", "read", "stat", "not-modified", "not-modified"]);
    }

    [Fact]
    public async Task AccessLog_KeepsAFailedAuthorizedRead_SoTheStoreFailureCanBeTiedToItsInstance()
    {
        // The store's own failure line carries no instance; without this one a lost document could not be traced
        // to whose it was. Master logged every authorized attempt.
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        var logger = new RecordingLogger();
        var sut = CreateSut(logger);

        _store.GetAsync(Binding, F1, Arg.Any<CancellationToken>())
            .Returns(Result<byte[]>.Fail(WorkflowErrors.FileObjectMissing(Binding, F1)));
        await sut.OpenAsync(Request(F1), CancellationToken.None);
        await sut.ReadAsync(Request(F1), CancellationToken.None);

        _store.GetAsync(Binding, F1, Arg.Any<CancellationToken>())
            .Returns(Result<byte[]>.Fail(WorkflowErrors.FileStoreUnavailable(Binding)));
        await sut.OpenAsync(Request(F1), CancellationToken.None);

        // Bytes that do not match the handle are a failed read too, never a "read".
        _store.GetAsync(Binding, F1, Arg.Any<CancellationToken>()).Returns(Result<byte[]>.Ok([9, 9, 9, 9]));
        await sut.OpenAsync(Request(F1), CancellationToken.None);

        logger.FileAccesses.ShouldBe(["missing", "missing", "failed", "failed"]);
    }

    [Fact]
    public async Task AccessLog_IsNotWritten_WhenTheCallerWasNotGivenTheFile()
    {
        // Not referenced, or denied: there was no authorized access to log.
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        var logger = new RecordingLogger();
        var sut = CreateSut(logger);

        await sut.OpenAsync(Request(FA), CancellationToken.None);
        _authz.IsQueryAllowedAsync(default!, default!, default, default, default).ReturnsForAnyArgs(false);
        await sut.OpenAsync(Request(F1, auth: Caller), CancellationToken.None);

        logger.FileAccesses.ShouldBeEmpty();
    }

    [Fact]
    public async Task LastModified_MovesForward_WhenANewerVersionCarriesTheSameFile()
    {
        // The handle has no time of its own: Last-Modified is the version's, so it is not the file's modification time.
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        var first = Written();
        SetEnteredAt(_instance.LatestData!, first.UtcDateTime.AddMinutes(-10));
        var firstVersion = Written();

        Seed("1.0.1", $$"""{ "passport": {{Handle(F1)}}, "other": 2 }""");
        var secondVersion = Written();

        secondVersion.ShouldBeGreaterThan(firstVersion);
        var opened = await _sut.OpenAsync(Request(F1), CancellationToken.None);
        opened.Value!.LastModified.ShouldBe(secondVersion);
        opened.Value.Handle.ETag.ShouldBe(ETag);
    }

    [Fact]
    public async Task IfModifiedSince_FromBeforeTheNewerVersion_ReadsTheUnchangedFileAgain_WhileTheETagStillAnswers304()
    {
        // The documented cost of a date validator on this endpoint: an unchanged file is served again once a newer
        // version carries it. The ETag is the validator that identifies the bytes.
        Seed("1.0.0", $$"""{ "passport": {{Handle(F1)}} }""");
        SetEnteredAt(_instance.LatestData!, Written().UtcDateTime.AddMinutes(-10));
        var dateTheClientHolds = Written();
        Seed("1.0.1", $$"""{ "passport": {{Handle(F1)}}, "other": 2 }""");

        var byDate = await _sut.OpenAsync(Request(F1) with { IfModifiedSince = dateTheClientHolds }, CancellationToken.None);
        var byETag = await _sut.OpenAsync(Request(F1, ifNoneMatch: $"\"{ETag}\""), CancellationToken.None);

        byDate.Value!.NotModified.ShouldBeFalse();
        byETag.Value!.NotModified.ShouldBeTrue();
    }

    private static void SetEnteredAt(InstanceData data, DateTime value) =>
        typeof(InstanceData).GetProperty(nameof(InstanceData.EnteredAt))!
            .GetSetMethod(nonPublic: true)!.Invoke(data, [value]);

    /// <summary>Keeps the <c>Operation</c> of every <c>FileRead</c> (20493) line.</summary>
    private sealed class RecordingLogger : Microsoft.Extensions.Logging.ILogger<InstanceFileAppService>
    {
        public List<string> FileAccesses { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id != 20493 || state is not IEnumerable<KeyValuePair<string, object?>> values)
                return;
            FileAccesses.Add((string)values.Single(v => v.Key == "Operation").Value!);
        }
    }
}
