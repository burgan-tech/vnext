using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Results;
using BBT.Aether.Users;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.Schemas;
using BBT.Workflow.Instances;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Authorization;

/// <summary>
/// Which <c>x-roles</c> / <c>x-masking</c> paths a caller may name in a list query (council
/// 2026-11-30-query-leak-protected-fields): only paths it can read on EVERY instance, decided without one. Grants made
/// of static roles or <c>$Everyone</c> decide exactly; any predefined or dynamic leaf closes the path for every caller.
/// </summary>
public sealed class SchemaQueryExposureTests
{
    private const string Auditor = "morph-idm.auditor";
    private const string Approver = "morph-idm.approver";
    private const string Maker = "morph-idm.maker";
    private const string DynamicRole = "$role.$.context.Instance.Data.reviewerRole";

    private const string SchemaProperties = $$"""
        "plain":         { "type": "string" },
        "staticRole":    { "type": "string", "x-roles": [ { "role": "{{Auditor}}", "grant": "allow" } ] },
        "blacklist":     { "type": "string", "x-roles": [ { "role": "{{Maker}}", "grant": "deny" } ] },
        "everyone":      { "type": "string", "x-roles": [ { "role": "$Everyone", "grant": "allow" } ] },
        "bothRoles":     { "type": "string", "x-roles": [ { "allOf": [ { "role": "{{Auditor}}" }, { "role": "{{Approver}}" } ], "grant": "allow" } ] },
        "starterOnly":   { "type": "string", "x-roles": [ { "role": "$InstanceStarter", "grant": "allow" } ] },
        "mixedAllow":    { "type": "string", "x-roles": [ { "role": "{{Auditor}}", "grant": "allow" }, { "role": "$InstanceStarter", "grant": "allow" } ] },
        "denyPrevious":  { "type": "string", "x-roles": [ { "role": "$PreviousUser", "grant": "deny" } ] },
        "dynamic":       { "type": "string", "x-roles": [ { "role": "{{DynamicRole}}", "grant": "allow" } ] },
        "maskedAll":     { "type": "string", "x-masking": { "operator": "mask", "params": { "keepLast": 2 } } },
        "maskedExempt":  { "type": "string", "x-masking": { "operator": "mask", "roles": [ { "role": "{{Auditor}}", "grant": "allow" } ] } },
        "maskedMixed":   { "type": "string", "x-masking": { "operator": "mask", "roles": [ { "role": "{{Auditor}}", "grant": "allow" }, { "role": "$InstanceStarter", "grant": "allow" } ] } },
        "maskedStarter": { "type": "string", "x-masking": { "operator": "mask", "roles": [ { "role": "$InstanceStarter", "grant": "allow" } ] } },
        "maskedDynamic": { "type": "string", "x-masking": { "operator": "mask", "roles": [ { "role": "{{DynamicRole}}", "grant": "allow" } ] } },
        "hashed":        { "type": "string", "x-encryption": { "type": "hash" } }
        """;

    private static readonly string[] InstanceBound =
        ["starterOnly", "mixedAllow", "denyPrevious", "dynamic", "maskedAll", "maskedStarter", "maskedDynamic"];

    private readonly IComponentCacheStore _cache = Substitute.For<IComponentCacheStore>();
    private readonly ICallerRoleResolver _roles = Substitute.For<ICallerRoleResolver>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();

    private static readonly SchemaExposureMetadata Exposure = SchemaRolesParser.ParseExposure(
        JsonDocument.Parse("{\"type\":\"object\",\"properties\":{" + SchemaProperties + "}}").RootElement);

    private SchemaFieldFilterService Service(bool maskingEnabled = true) => new(_cache,
        new TransitionAuthorizationManager(_user, Substitute.For<IInstanceTransitionRepository>()), _roles,
        new FakeFieldMaskingEngine(), Options.Create(new SchemaMaskingOptions { Enabled = maskingEnabled }));

    private async Task<IReadOnlySet<string>> RefusedFor(Result<string[]?> roles, bool maskingEnabled = true)
    {
        _roles.ResolveRolesAsync(Arg.Any<IReadOnlyDictionary<string, string?>?>(), Arg.Any<CancellationToken>()).Returns(roles);
        return await Service(maskingEnabled).ResolveUnqueryablePathsAsync(
            Exposure, new AuthorizationRequestContext(new Dictionary<string, string?>(), null));
    }

    [Fact]
    public async Task AnAuditor_QueriesWhatItReadsEverywhere_AndNothingThatDependsOnTheInstance()
    {
        var refused = await RefusedFor(Result<string[]?>.Ok([Auditor]));

        refused.ShouldBe(InstanceBound.Append("bothRoles"), ignoreOrder: true);
    }

    [Fact]
    public async Task AMaker_IsRefusedTheGuardedPaths_ItCannotRead()
    {
        var refused = await RefusedFor(Result<string[]?>.Ok([Maker]));

        refused.ShouldBe(InstanceBound.Concat(["staticRole", "blacklist", "bothRoles", "maskedExempt", "maskedMixed"]), ignoreOrder: true);
    }

    [Fact]
    public async Task ACallerHoldingBothRoles_SatisfiesTheCombinator()
        => (await RefusedFor(Result<string[]?>.Ok([Auditor, Approver]))).ShouldNotContain("bothRoles");

    [Fact]
    public async Task ARolelessCaller_GetsOnlyEveryoneAndTheBlacklistIsUnknown()
    {
        // Role-bound leaves are Unknown for a caller without roles: an allow does not admit, a deny fires (Kleene).
        var refused = await RefusedFor(Result<string[]?>.Ok([]));

        refused.ShouldNotContain("everyone");
        refused.ShouldContain("staticRole");
        refused.ShouldContain("blacklist");
        refused.ShouldContain("maskedExempt");
    }

    [Fact]
    public async Task AResolvedEmptyRoleSet_IsRoleless_NotAFailure()
    {
        // Ok(null) is "no roles" (Unknown on role-bound leaves), not a failed resolution: $Everyone still opens a path.
        var refused = await RefusedFor(Result<string[]?>.Ok(null));

        refused.ShouldNotContain("everyone");
        refused.ShouldContain("staticRole");
    }

    [Fact]
    public async Task ARoleResolutionFailure_RefusesEveryGuardedAndMaskedPath()
    {
        var refused = await RefusedFor(Result<string[]?>.Fail(Error.Failure("roles:down", "provider down")));

        refused.Count.ShouldBe(Exposure.PathRoleGrants.Count + Exposure.PathMaskRules.Count(r => !r.Value.IsEncryption));
        refused.ShouldContain("everyone");
    }

    [Fact]
    public async Task ARoleNamedLikeADynamicLeaf_OpensNothing()
    {
        // Without an instance a $role. leaf is compared as a literal string: a caller claiming that string must not pass.
        var refused = await RefusedFor(Result<string[]?>.Ok([DynamicRole]));

        refused.ShouldContain("dynamic");
        refused.ShouldContain("maskedDynamic");
    }

    [Fact]
    public async Task WithMaskingDisabled_MaskedPathsAreServedRaw_SoTheyStayQueryable()
    {
        var refused = await RefusedFor(Result<string[]?>.Ok([Maker]), maskingEnabled: false);

        refused.ShouldNotContain("maskedAll");
        refused.ShouldContain("staticRole");
    }

    [Fact]
    public async Task HashPathsAndUnguardedPaths_AreNeverRefused()
    {
        var refused = await RefusedFor(Result<string[]?>.Fail(Error.Failure("roles:down", "provider down")));

        refused.ShouldNotContain("hashed");
        refused.ShouldNotContain("plain");
    }

    [Fact]
    public async Task ASchemaWithoutRules_DoesNotResolveRoles()
    {
        var bare = SchemaRolesParser.ParseExposure(JsonDocument.Parse("""{"type":"object","properties":{"a":{"type":"string"}}}""").RootElement);

        (await Service().ResolveUnqueryablePathsAsync(bare, null)).ShouldBeEmpty();
        await _roles.DidNotReceiveWithAnyArgs().ResolveRolesAsync(default, default);
    }

    [Theory]
    [InlineData("morph-idm.maker", true)]
    [InlineData("$Everyone", true)]
    [InlineData(" $Everyone ", true)]          // $Everyone is trim-tolerant on the read side too
    [InlineData(null, false)]
    [InlineData("$InstanceStarter", false)]
    [InlineData(" $InstanceStarter", false)]   // a padded spelling is no static role either
    [InlineData("$PreviousUser", false)]
    [InlineData("$user.$.context.Instance.Data.owner", false)]
    [InlineData("$role.$.context.Instance.Data.r", false)]
    [InlineData("$user.customer", false)]      // malformed dynamic: compared differently with and without an instance
    [InlineData("", false)]
    public void OnlyStaticRolesAndEveryone_AreStaticLeaves(string? leaf, bool isStatic)
        => SchemaQueryExposure.IsStaticLeaf(leaf).ShouldBe(isStatic);

    /// <summary>
    /// T4 parity: on a static-only path, the query verdict is the per-instance read verdict — the caller queries exactly
    /// the paths it reads raw on an instance (its starter or not).
    /// </summary>
    [Theory]
    [InlineData(Auditor)]
    [InlineData(Maker)]
    [InlineData(Approver)]
    [InlineData("")]
    public async Task OnStaticPaths_TheQueryVerdictIsTheReadVerdict(string role)
    {
        string[] staticPaths = ["staticRole", "blacklist", "everyone", "bothRoles", "maskedExempt"];
        var roles = role.Length == 0 ? Result<string[]?>.Ok([]) : Result<string[]?>.Ok([role]);
        var refused = await RefusedFor(roles);
        var workflow = ConfigureWorkflow();
        var data = "{" + string.Join(",", staticPaths.Select(p => $"\"{p}\":\"raw-{p}\"")) + "}";
        using var json = JsonDocument.Parse(data);

        foreach (var starter in new[] { "someone", "caller" })
        {
            var instance = InstanceFactory.CreateDefault("query-parity-" + starter);
            instance.CreatedBy = starter;
            var read = (await Service().ApplyAsync(workflow, json.RootElement.Clone(), instance,
                new AuthorizationRequestContext(new Dictionary<string, string?>(), null)))!.Value;

            foreach (var path in staticPaths)
            {
                var readRaw = read.TryGetProperty(path, out var value) && value.GetString() == $"raw-{path}";
                readRaw.ShouldBe(!refused.Contains(path), $"{role} {path} starter={starter}");
            }
        }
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
        _cache.GetSchemaAsync("bank", "schema", "1.0.0", Arg.Any<CancellationToken>()).Returns(Result<SchemaDefinition>.Ok(schema));
        return workflow;
    }
}
