using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Results;
using BBT.Aether.Users;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Authorization;

/// <summary>
/// vnext#1261 end to end through <see cref="SchemaFieldFilterService"/>: <c>x-roles</c> and <c>x-masking</c> declared
/// inside array <c>items</c> act on every element, at any depth, for the one caller the plan was built for; and
/// <see cref="SchemaExposurePlan.ObscuresElementsOf"/> says which arrays that caller may not write back.
/// </summary>
public sealed class SchemaFieldArrayItemsTests
{
    private const string Auditor = "morph-idm.auditor";
    private const string Approver = "morph-idm.approver";
    private const string Viewer = "morph-idm.viewer";

    private readonly IComponentCacheStore _cache = Substitute.For<IComponentCacheStore>();
    private readonly ICallerRoleResolver _roles = Substitute.For<ICallerRoleResolver>();
    private readonly FakeFieldMaskingEngine _engine = new();

    private const string SchemaProperties = """
        "documents": { "type": "array", "items": { "type": "object", "properties": {
            "title":   { "type": "string" },
            "addedBy": { "type": "string", "x-roles": [ { "role": "morph-idm.auditor", "grant": "allow" },
                                                        { "role": "morph-idm.approver", "grant": "allow" } ] },
            "iban":    { "type": "string", "x-masking": { "operator": "mask", "params": { "keepLast": 4 },
                         "roles": [ { "role": "morph-idm.auditor", "grant": "allow" } ] } },
            "pages":   { "type": "array", "items": { "type": "object", "properties": {
                "text":     { "type": "string" },
                "reviewer": { "type": "string", "x-roles": [ { "role": "morph-idm.auditor", "grant": "allow" } ] } } } } } } },
        "grid": { "type": "array", "items": { "type": "array", "items": { "type": "object", "properties": {
            "cell":   { "type": "string" },
            "secret": { "type": "string", "x-roles": [ { "role": "morph-idm.auditor", "grant": "allow" } ] } } } } },
        "phones": { "type": "array", "items": { "type": "string", "x-masking": { "operator": "mask", "params": { "keepFirst": 2 } } } },
        "notes":  { "type": "array", "items": { "type": "object", "properties": {
            "body": { "type": "string", "x-masking": { "operator": "replace", "params": { "value": "***" },
                      "roles": [ { "role": "morph-idm.auditor", "grant": "allow" } ] } } } } },
        "labels": { "type": "array", "items": { "type": "string" } },
        "ssns":   { "type": "array", "items": { "type": "object", "properties": {
            "ssn": { "type": "string", "x-encryption": { "type": "encrypt", "roles": [ { "role": "morph-idm.auditor", "grant": "allow" } ] } } } } }
        """;

    private const string Data = """
        { "documents": [
              { "title": "t1", "addedBy": "u-1", "iban": "TR001122334455", "pages": [ { "text": "p1", "reviewer": "r-1" }, { "text": "p2", "reviewer": "r-2" } ] },
              { "title": "t2", "addedBy": "u-2", "iban": "TR998877665544", "pages": [] },
              "not-an-object" ],
          "grid": [ [ { "cell": "a", "secret": "s-a" }, { "cell": "b", "secret": "s-b" } ], [ { "cell": "c", "secret": "s-c" } ] ],
          "phones": [ "5321234567", "5559876543" ],
          "notes": [ { "body": "first" }, { "body": "second" } ],
          "labels": [ "x", "y" ],
          "ssns": [ { "ssn": "11111111111" }, { "ssn": "ENCRYPTED:AES256:i1:abc" } ] }
        """;

    private SchemaFieldFilterService Service() => new(_cache,
        new TransitionAuthorizationManager(Substitute.For<ICurrentUser>(), Substitute.For<IInstanceTransitionRepository>()),
        _roles, _engine, Options.Create(new SchemaMaskingOptions()), Options.Create(new SchemaEncryptionOptions()));

    private async Task<SchemaExposurePlan> PlanAsync(params string[] roles)
    {
        _roles.ResolveRolesAsync(Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<CancellationToken>())
            .Returns(Result<string[]?>.Ok(roles));
        return await Service().PrepareAsync(ConfigureWorkflow(), InstanceFactory.CreateDefault("items"),
            new AuthorizationRequestContext(new Dictionary<string, string?>()), CancellationToken.None);
    }

    private async Task<JsonElement> ReadAsAsync(params string[] roles)
    {
        var plan = await PlanAsync(roles);
        using var json = JsonDocument.Parse(Data);
        return plan.Apply(json.RootElement.Clone());
    }

    private static IEnumerable<JsonElement> Objects(JsonElement array) => array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object);

    private static System.Func<JsonElement, bool> Has(string name) => element => element.TryGetProperty(name, out _);

    [Fact]
    public async Task AFieldHiddenInsideItems_IsRemovedFromEveryElement_AtEveryDepth()
    {
        var body = await ReadAsAsync(Viewer);

        var documents = body.GetProperty("documents");
        documents.GetArrayLength().ShouldBe(3);
        foreach (var document in Objects(documents))
        {
            document.TryGetProperty("title", out _).ShouldBeTrue();
            document.TryGetProperty("addedBy", out _).ShouldBeFalse();
            foreach (var page in document.GetProperty("pages").EnumerateArray())
            {
                page.TryGetProperty("text", out _).ShouldBeTrue();
                page.TryGetProperty("reviewer", out _).ShouldBeFalse();
            }
        }

        documents[2].GetString().ShouldBe("not-an-object");
    }

    [Fact]
    public async Task AnArrayInsideAnArray_IsFilteredElementByElement_NotCopiedVerbatim()
    {
        var grid = (await ReadAsAsync(Viewer)).GetProperty("grid");

        grid.GetArrayLength().ShouldBe(2);
        foreach (var row in grid.EnumerateArray())
        foreach (var cell in row.EnumerateArray())
        {
            cell.TryGetProperty("cell", out _).ShouldBeTrue();
            cell.TryGetProperty("secret", out _).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task AnAllowedRole_SeesTheItemFieldsItIsGranted_AndNoOthers()
    {
        var body = await ReadAsAsync(Approver);

        Objects(body.GetProperty("documents")).Select(Has("addedBy")).ShouldAllBe(has => has);
        body.GetProperty("documents")[0].GetProperty("pages")[0].TryGetProperty("reviewer", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task ARolelessCaller_SeesNoGuardedItemField()
    {
        var body = await ReadAsAsync();

        Objects(body.GetProperty("documents")).Select(Has("addedBy")).ShouldAllBe(has => !has);
        body.GetProperty("grid")[1][0].TryGetProperty("secret", out _).ShouldBeFalse();
    }

    [Fact]
    public async Task MaskingInsideItems_AppliesToEveryElement_UnlessTheCallerIsExempt()
    {
        var viewer = await ReadAsAsync(Viewer);
        viewer.GetProperty("documents")[0].GetProperty("iban").GetString().ShouldBe("**********4455");
        viewer.GetProperty("documents")[1].GetProperty("iban").GetString().ShouldBe("**********5544");
        viewer.GetProperty("notes").EnumerateArray().Select(n => n.GetProperty("body").GetString()).ShouldAllBe(b => b == "***");

        var auditor = await ReadAsAsync(Auditor);
        auditor.GetProperty("documents")[0].GetProperty("iban").GetString().ShouldBe("TR001122334455");
        auditor.GetProperty("notes")[1].GetProperty("body").GetString().ShouldBe("second");
    }

    [Fact]
    public async Task MaskingOnScalarItems_MasksEveryElement_ForEveryCaller()
    {
        foreach (var roles in new[] { new[] { Viewer }, new[] { Auditor } })
        {
            var phones = (await ReadAsAsync(roles)).GetProperty("phones");
            phones.EnumerateArray().Select(p => p.GetString()).ShouldBe(["53********", "55********"]);
        }
    }

    [Fact]
    public async Task AnEncryptRuleInsideItems_NeverServesALegacyPlaintextElement()
    {
        // A value without its token (written before the field became encrypt) is fully masked; a token this host could
        // not open is served as it is.
        var ssns = (await ReadAsAsync(Viewer)).GetProperty("ssns");

        ssns[0].GetProperty("ssn").GetString().ShouldBe("********");
        ssns[1].GetProperty("ssn").GetString().ShouldBe("ENCRYPTED:AES256:i1:abc");
    }

    [Fact]
    public async Task AnEncryptRuleInsideItems_ServesEachElementItsOwnToken_AndTheExemptCallerThePlaintext()
    {
        // The read path hands the filter the opened row and its tokens keyed by concrete path (vnext#1261).
        var tokens = new Dictionary<string, string>
        {
            ["ssns[0].ssn"] = "ENCRYPTED:AES256:i1:FIRST",
            ["ssns[1].ssn"] = "ENCRYPTED:AES256:i1:SECOND"
        };
        const string opened = """{ "ssns": [ { "ssn": "11111111111" }, { "ssn": "22222222222" } ] }""";

        var viewer = (await PlanAsync(Viewer)).Apply(JsonDocument.Parse(opened).RootElement, tokens).GetProperty("ssns");
        viewer[0].GetProperty("ssn").GetString().ShouldBe("ENCRYPTED:AES256:i1:FIRST");
        viewer[1].GetProperty("ssn").GetString().ShouldBe("ENCRYPTED:AES256:i1:SECOND");

        var auditor = (await PlanAsync(Auditor)).Apply(JsonDocument.Parse(opened).RootElement, tokens).GetProperty("ssns");
        auditor[0].GetProperty("ssn").GetString().ShouldBe("11111111111");
        auditor[1].GetProperty("ssn").GetString().ShouldBe("22222222222");
    }

    [Fact]
    public async Task UnguardedArrays_AreServedVerbatim()
        => (await ReadAsAsync(Viewer)).GetProperty("labels").EnumerateArray().Select(l => l.GetString()).ShouldBe(["x", "y"]);

    // ── which arrays a caller may not write back (the write guard) ───────────

    [Theory]
    [InlineData("documents", true)]   // addedBy and pages[].reviewer hidden, iban masked
    [InlineData("grid", true)]        // secret hidden
    [InlineData("phones", true)]      // masked scalar items
    [InlineData("notes", true)]       // body masked
    [InlineData("labels", false)]     // nothing guarded
    [InlineData("ssns", false)]       // encryption round-trips through the stored token
    public async Task AViewer_ReadsTheseArraysIncompletely(string array, bool obscured)
        => (await PlanAsync(Viewer)).ObscuresElementsOf(array).ShouldBe(obscured);

    [Theory]
    [InlineData("documents", false)]
    [InlineData("grid", false)]
    [InlineData("notes", false)]
    [InlineData("phones", true)]      // no exemption on it: masked for the auditor too
    public async Task AnAuditor_SeesMostArraysWhole(string array, bool obscured)
        => (await PlanAsync(Auditor)).ObscuresElementsOf(array).ShouldBe(obscured);

    [Fact]
    public async Task AFailedRoleResolution_ObscuresEveryGuardedArray()
    {
        _roles.ResolveRolesAsync(Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<CancellationToken>())
            .Returns(Result<string[]?>.Fail(Error.Failure("roles", "down")));
        var plan = await Service().PrepareAsync(ConfigureWorkflow(), InstanceFactory.CreateDefault("items"),
            new AuthorizationRequestContext(new Dictionary<string, string?>()), CancellationToken.None);

        plan.ObscuresElementsOf("documents").ShouldBeTrue();
        plan.ObscuresElementsOf("grid").ShouldBeTrue();
    }

    // ── vnext#1233: the keys a JSON Patch is checked against, and the view its result is checked in ──

    [Fact]
    public async Task AViewer_IsDeniedEveryRoleGuardedKey_InRuleKeyForm()
        => (await PlanAsync(Viewer)).HiddenRuleKeys.ShouldBe(
            ["documents.addedBy", "documents.pages.reviewer", "grid.secret"], ignoreOrder: true);

    [Fact]
    public async Task AnAuditor_IsDeniedNoKey()
        => (await PlanAsync(Auditor)).HiddenRuleKeys.ShouldBeEmpty();

    [Fact]
    public async Task MaskedKeys_AreTheMasksTheCallerIsNotExemptFrom_NeverEncryption()
    {
        (await PlanAsync(Viewer)).MaskedRuleKeys.ShouldBe(["documents.iban", "phones", "notes.body"], ignoreOrder: true);
        (await PlanAsync(Auditor)).MaskedRuleKeys.ShouldBe(["phones"]);
    }

    [Fact]
    public async Task PruneHidden_RemovesOnlyWhatTheCallerMayNotSee_AndMasksNothing()
    {
        var plan = await PlanAsync(Viewer);
        using var json = JsonDocument.Parse(Data);

        var view = plan.PruneHidden(json.RootElement.Clone());

        var first = view.GetProperty("documents")[0];
        first.TryGetProperty("addedBy", out _).ShouldBeFalse();
        first.GetProperty("iban").GetString().ShouldBe("TR001122334455");
        first.GetProperty("pages")[0].TryGetProperty("reviewer", out _).ShouldBeFalse();
        view.GetProperty("grid")[0][0].TryGetProperty("secret", out _).ShouldBeFalse();
        view.GetProperty("phones")[0].GetString().ShouldBe("5321234567");
        view.GetProperty("ssns")[0].GetProperty("ssn").GetString().ShouldBe("11111111111");
    }

    [Fact]
    public void APlanWithoutRules_HidesAndMasksNothing_AndAnUnreadableOneCannotPrune()
    {
        SchemaExposurePlan.WithoutRules.HiddenRuleKeys.ShouldBeEmpty();
        SchemaExposurePlan.WithoutRules.MaskedRuleKeys.ShouldBeEmpty();
        using var json = JsonDocument.Parse("{}");
        Should.Throw<System.InvalidOperationException>(() => SchemaExposurePlan.Unreadable.PruneHidden(json.RootElement));
    }

    private Definitions.Workflow ConfigureWorkflow()
    {
        var reference = new Reference("schema", "bank", "sys-schemas", "1.0.0");
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var workflow = JsonSerializer.Deserialize<Definitions.Workflow>(
            "{\"type\":\"F\",\"states\":[],\"schema\":" + JsonSerializer.Serialize(reference) + "}", options)!;
        workflow.SetReference(new Reference("flow", "bank", "sys-flows", "1.0.0"));
        var schema = JsonSerializer.Deserialize<SchemaDefinition>(
            "{\"type\":\"master\",\"schema\":{\"type\":\"object\",\"properties\":{" + SchemaProperties + "}}}", options)!;
        schema.SetReference(reference);
        _cache.GetSchemaAsync("bank", "schema", "1.0.0", Arg.Any<CancellationToken>())
            .Returns(Result<SchemaDefinition>.Ok(schema));
        return workflow;
    }
}
