using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using BBT.Workflow.Definitions.GraphQL;
using BBT.Workflow.ExceptionHandling;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Definitions.Schemas;

/// <summary>
/// List queries over <c>x-roles</c> / <c>x-masking</c> paths the caller may not read (council
/// 2026-11-30-query-leak-protected-fields). Group keys and aggregates come back unfiltered and a filter or sort is an
/// oracle on the raw value, so every query part naming such a path — or an ancestor whose value or JSON text carries
/// it, or a path under it — is refused, whatever <c>EnforceMasterSchemaFiltering</c> says. Before the fix only
/// <c>encrypt</c> paths were refused: every assertion below that expects a refusal passed through on master.
/// </summary>
public sealed class ProtectedPathQueryRefusalTests
{
    private static readonly JsonElement Schema = JsonDocument.Parse("""
        { "type": "object", "properties": {
            "status":   { "type": "string", "x-filterOperators": ["eq"], "x-sortable": true },
            "iban":     { "type": "string", "x-masking": { "operator": "mask", "params": { "keepLast": 4 } } },
            "ibanCode": { "type": "string" },
            "addedBy":  { "type": "object", "x-roles": [ { "role": "auditor", "grant": "allow" } ],
                          "x-filterOperators": ["eq", "startsWith"], "x-sortable": true,
                          "properties": { "name": { "type": "string" } } },
            "customer": { "type": "object", "x-filterOperators": ["contains", "includes", "isNull"],
                          "properties": { "iban": { "type": "string", "x-masking": { "operator": "mask" } },
                                          "name": { "type": "string", "x-filterOperators": ["eq"] } } },
            "ref":      { "type": "string", "x-encryption": { "type": "hash" } }
        } }
        """).RootElement;

    /// <summary>What the Application layer decides for a caller who can read none of the protected paths.</summary>
    private static readonly string[] Refused = ["iban", "addedBy", "customer.iban"];

    private static SchemaFilterContext Context(bool enforce, params string[] refused) =>
        new(SchemaFilterMetadataResolver.Resolve(Schema).Fields)
        {
            EnforceFiltering = enforce,
            EncryptedPaths = SchemaRolesParser.ParseExposure(Schema).EncryptPaths,
            QueryRefusedPaths = new HashSet<string>(refused.Length == 0 ? Refused : refused),
        };

    private static void Group(SchemaFilterContext context, string field, AggregationRequest? aggregations = null) =>
        GraphQLAggregationService.BuildGroupBySelectClause([field], aggregations ?? new AggregationRequest { Count = true }, "Data", context);

    // ── groupBy keys and aggregates ───────────────────────────────────────────

    [Theory]
    [InlineData(true, "attributes.iban")]
    [InlineData(false, "attributes.iban")]
    [InlineData(false, "attributes.addedBy")]
    [InlineData(false, "attributes.addedBy.name")]   // under a hidden object
    [InlineData(false, "attributes.customer")]       // an ancestor: its key would be the object's JSON, iban included
    [InlineData(false, "attributes.customer.iban")]
    public void AGroupKeyOnAProtectedPath_IsRefused_NamingTheFieldOnly(bool enforce, string field)
    {
        var refused = Should.Throw<SchemaFilterValidationException>(() => Group(Context(enforce), field));

        refused.Code.ShouldBe(WorkflowErrorCodes.SchemaFilterValidation);
        refused.Message.ShouldNotContain("x-");
        refused.Message.ShouldNotContain("auditor");
    }

    [Theory]
    [InlineData("iban")]
    [InlineData("addedBy.name")]
    [InlineData("customer")]
    public void EveryAggregateOnAProtectedPath_IsRefused_EvenGroupedByAnInstanceColumn(string field)
    {
        // Grouped by "id", every aggregate is one row's raw value: no aggregate is safe because it aggregates.
        foreach (var aggregate in new[]
                 {
                     new AggregationRequest { Max = field }, new AggregationRequest { Min = field },
                     new AggregationRequest { Sum = field }, new AggregationRequest { Avg = field },
                     new AggregationRequest { Count = field },
                 })
        {
            Should.Throw<SchemaFilterValidationException>(() => Group(Context(enforce: false), "id", aggregate));
        }
    }

    [Theory]
    [InlineData("attributes.status")]
    [InlineData("attributes.ibanCode")]       // a prefix lookalike
    [InlineData("attributes.customer.name")]  // a sibling under the same parent
    [InlineData("attributes.ref")]            // hash: every caller reads the digest anyway
    [InlineData("createdAt")]                 // an instance column
    public void UnrelatedPaths_StillGroup(string field)
        => Should.NotThrow(() => Group(Context(enforce: false), field, new AggregationRequest { Count = true, Max = "status" }));

    [Fact]
    public void ACallerWhoCanReadEverything_LosesNothing()
    {
        var context = new SchemaFilterContext(SchemaFilterMetadataResolver.Resolve(Schema).Fields) { EnforceFiltering = false };

        Should.NotThrow(() => Group(context, "attributes.iban", new AggregationRequest { Max = "addedBy.name" }));
        context.IsOperatorAllowed("iban", "startswith").ShouldBeTrue();
        context.IsFieldSortable("customer").ShouldBeTrue();
    }

    // ── filter and sort ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryFilterOperatorOnAProtectedPath_IsRefused(bool enforce)
    {
        var context = Context(enforce);

        foreach (var path in new[] { "iban", "addedBy", "addedBy.name", "customer.iban" })
        {
            context.IsFieldFilterable(path).ShouldBeFalse(path);
            foreach (var op in new[] { "eq", "ne", "startswith", "endswith", "like", "gt", "lt", "between", "in", "nin", "isnull", "includes" })
                context.IsOperatorAllowed(path, op).ShouldBeFalse($"{path} {op}");
            context.IsFieldSortable(path).ShouldBeFalse(path);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnAncestor_AnswersOnlyIsNull(bool enforce)
    {
        // "customer like '%TR12%'" would match the object's whole JSON text, iban included; its presence is served anyway.
        var context = Context(enforce);

        context.IsFieldFilterable("customer").ShouldBeTrue();
        context.IsOperatorAllowed("customer", "isnull").ShouldBeTrue();
        foreach (var op in new[] { "like", "includes", "eq", "startswith" })
            context.IsOperatorAllowed("customer", op).ShouldBeFalse(op);
        context.IsFieldSortable("customer").ShouldBeFalse();
    }

    [Fact]
    public void TheWholeDocument_IsAnAncestorOfEveryPath()
        => Context(enforce: false).IsQueryRefused(string.Empty).ShouldBeTrue();

    [Fact]
    public void TheCompiledFilter_RefusesAProtectedPath_AndItsAncestorText()
    {
        static GraphQLFilterNode Leaf(string field, FieldCondition condition) => new() { Attributes = new() { [field] = condition } };
        var context = Context(enforce: false);

        Should.Throw<SchemaFilterValidationException>(() => GraphQLJsonFilterService.BuildInstanceQuery(
            Leaf("iban", new FieldCondition { StartsWith = "TR" }), "Data", "Instances", "s", null, schemaContext: context));
        Should.Throw<SchemaFilterValidationException>(() => GraphQLJsonFilterService.BuildInstanceQuery(
            Leaf("customer", new FieldCondition { Like = "TR12" }), "Data", "Instances", "s", null, schemaContext: context));
        Should.NotThrow(() => GraphQLJsonFilterService.BuildInstanceQuery(
            Leaf("customer", new FieldCondition { IsNull = false }), "Data", "Instances", "s", null, schemaContext: context));
    }

    [Fact]
    public void TheCompiledSort_RefusesAProtectedPath()
    {
        var context = Context(enforce: false);
        static OrderByRequest By(string field) => new() { Fields = [new OrderByField { Field = $"attributes.{field}", Direction = "asc" }] };

        Should.Throw<SchemaFilterValidationException>(() => GraphQLJsonFilterService.BuildOrderByClause(By("iban"), "public", schemaContext: context));
        Should.NotThrow(() => GraphQLJsonFilterService.BuildOrderByClause(By("status"), "public", schemaContext: context));
    }

    /// <summary>
    /// The legacy <c>attributes=field=op:value</c> filter (<c>PostgreSqlJsonFilterService</c>) and every GraphQL leaf share
    /// this condition builder; its schema check is the same one.
    /// </summary>
    [Theory]
    [InlineData("iban", "startswith", "TR")]
    [InlineData("addedBy.name", "eq", "alice")]
    [InlineData("customer", "like", "TR12")]
    public void TheSharedConditionBuilder_RefusesAProtectedPath(string field, string op, string value)
    {
        var parameters = new List<Npgsql.NpgsqlParameter>();
        var index = 0;

        Should.Throw<SchemaFilterValidationException>(() =>
            AttributeConditionBuilder.BuildOperatorCondition(field, op, value, "Data", parameters, ref index, Context(enforce: false)));
    }

    [Fact]
    public void TheSharedConditionBuilder_StillAnswersIsNullOnAnAncestor()
    {
        var parameters = new List<Npgsql.NpgsqlParameter>();
        var index = 0;

        Should.NotThrow(() =>
            AttributeConditionBuilder.BuildOperatorCondition("customer", "isnull", false, "Data", parameters, ref index, Context(enforce: false)));
    }

    /// <summary>Row security compiles its own predicates (trusted, policy-exempt): a refused path stays usable there.</summary>
    [Fact]
    public void ARowSecurityPredicate_OnARefusedPath_StillCompiles()
    {
        var predicate = new GraphQLFilterNode
        {
            PolicyExempt = true,
            Attributes = new() { ["addedBy.name"] = new FieldCondition { Eq = "alice" } },
        };

        Should.NotThrow(() => GraphQLJsonFilterService.BuildInstanceQuery(
            predicate, "Data", "Instances", "s", null, schemaContext: Context(enforce: true)));
    }
}
