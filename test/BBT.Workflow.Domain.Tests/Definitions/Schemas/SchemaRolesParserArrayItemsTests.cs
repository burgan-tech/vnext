using System.Linq;
using System.Text.Json;
using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.Schemas;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Definitions.Schemas;

/// <summary>
/// vnext#1261: <c>x-roles</c>, <c>x-masking</c> and <c>x-encryption</c> declared inside an array's <c>items</c> are read,
/// at any depth, under the array's own path — the path the read filter gives every element.
/// </summary>
public sealed class SchemaRolesParserArrayItemsTests
{
    private const string Schema = """
        { "properties": {
            "documents": { "type": "array", "items": { "type": "object", "properties": {
                "title": { "type": "string" },
                "addedBy": { "type": "string", "x-roles": [ { "role": "auditor", "grant": "allow" } ] },
                "iban": { "type": "string", "x-masking": { "operator": "mask", "params": { "keepLast": 4 } } },
                "pages": { "type": "array", "items": { "type": "object", "properties": {
                    "reviewer": { "type": "string", "x-roles": [ { "role": "auditor", "grant": "allow" } ] } } } } } } },
            "grid": { "type": "array", "items": { "type": "array", "items": { "type": "object", "properties": {
                "secret": { "type": "string", "x-roles": [ { "role": "auditor", "grant": "allow" } ] } } } } },
            "phones": { "type": "array", "items": { "type": "string", "x-masking": { "operator": "mask" } } },
            "ssns": { "type": "array", "items": { "type": "object", "properties": {
                "ssn": { "type": "string", "x-encryption": { "type": "encrypt" } } } } },
            "rootNote": { "type": "string", "x-roles": [ { "role": "auditor", "grant": "allow" } ] }
        } }
        """;

    private static SchemaExposureMetadata Parse(string json) => SchemaRolesParser.ParseExposure(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void ItemProperties_AreKeyedUnderTheArraysOwnPath_AtAnyDepth()
    {
        var exposure = Parse(Schema);

        exposure.PathRoleGrants.Keys.ShouldBe(
            ["documents.addedBy", "documents.pages.reviewer", "grid.secret", "rootNote"], ignoreOrder: true);
        exposure.PathMaskRules.Keys.ShouldBe(["documents.iban", "phones", "ssns.ssn"], ignoreOrder: true);
    }

    [Fact]
    public void ScalarItems_CarryTheirTransformUnderTheArraysPath()
    {
        var rule = Parse(Schema).PathMaskRules["phones"];

        rule.Operator.ShouldBe(FieldMaskRule.MaskOperator);
    }

    [Fact]
    public void ItemPaths_ListOnlyTheKeysDeclaredInsideItems()
    {
        var exposure = Parse(Schema);

        exposure.ItemPaths.ShouldBe(
            ["documents.addedBy", "documents.iban", "documents.pages.reviewer", "grid.secret", "phones", "ssns.ssn"],
            ignoreOrder: true);
        exposure.ItemTransformPaths.ShouldBe(["documents.iban", "phones", "ssns.ssn"], ignoreOrder: true);
        exposure.EncryptPaths.ShouldBe(["ssns.ssn"]);
    }

    [Theory]
    [InlineData("""{ "grant": "allow" }""")]
    [InlineData("""{ "role": "auditor", "grant": "maybe" }""")]
    [InlineData("""{ "role": "auditor", "grant": "allow", "anyOf": [ { "role": "x" } ] }""")]
    public void AnItemGrantThatDoesNotParse_HidesTheFieldFromEveryone(string badEntry)
    {
        // Dropping only the bad entry would leave the deny below on its own: a blacklist that shows the field to everyone else.
        var exposure = Parse($$"""
            { "properties": { "documents": { "type": "array", "items": { "type": "object", "properties": {
                "addedBy": { "type": "string", "x-roles": [ {{badEntry}}, { "role": "viewer", "grant": "deny" } ] } } } } } }
            """);

        var grant = exposure.PathRoleGrants["documents.addedBy"].ShouldHaveSingleItem();
        grant.Role.ShouldBe(PredefinedInstanceRoles.Everyone);
        grant.IsDeny.ShouldBeTrue();
    }

    [Fact]
    public void AnItemRolesValueThatIsNotAnArray_HidesTheFieldFromEveryone()
    {
        var exposure = Parse("""
            { "properties": { "documents": { "type": "array", "items": { "type": "object", "properties": {
                "addedBy": { "type": "string", "x-roles": "auditor" } } } } } }
            """);

        exposure.PathRoleGrants["documents.addedBy"].ShouldHaveSingleItem().IsDeny.ShouldBeTrue();
    }

    [Fact]
    public void ARootGrantThatDoesNotParse_KeepsTheLenientRead()
    {
        // Root and nested-object grants keep today's behaviour (validated at publish since publish-rejects-malformed-role-grants).
        var exposure = Parse("""
            { "properties": { "note": { "type": "string",
                "x-roles": [ { "grant": "allow" }, { "role": "auditor", "grant": "allow" } ] } } }
            """);

        exposure.PathRoleGrants["note"].ShouldHaveSingleItem().Role.ShouldBe("auditor");
    }

    [Fact]
    public void XRolesOnTheItemsSchemaItself_GuardsTheArray_WhenTheArrayDeclaresNone()
    {
        // Refused at publish; one stored before that names the only path it can: the array's.
        var exposure = Parse("""
            { "properties": {
                "tags": { "type": "array", "items": { "type": "string", "x-roles": [ { "role": "auditor", "grant": "allow" } ] } },
                "codes": { "type": "array", "x-roles": [ { "role": "approver", "grant": "allow" } ],
                           "items": { "type": "string", "x-roles": [ { "role": "auditor", "grant": "allow" } ] } } } }
            """);

        exposure.PathRoleGrants["tags"].ShouldHaveSingleItem().Role.ShouldBe("auditor");
        exposure.PathRoleGrants["codes"].ShouldHaveSingleItem().Role.ShouldBe("approver");
    }

    [Fact]
    public void TupleItemsPrefixItemsAndCombinators_AreNotWalked()
    {
        var exposure = Parse("""
            { "properties": {
                "tuple": { "type": "array", "items": [ { "type": "object", "properties": {
                    "a": { "type": "string", "x-masking": { "operator": "mask" } } } } ] },
                "prefixed": { "type": "array", "prefixItems": [ { "type": "object", "properties": {
                    "b": { "type": "string", "x-masking": { "operator": "mask" } } } } ] },
                "either": { "type": "array", "items": { "anyOf": [ { "type": "object", "properties": {
                    "c": { "type": "string", "x-roles": [ { "role": "auditor", "grant": "allow" } ] } } } ] } },
                "dictionary": { "type": "object", "additionalProperties": { "type": "object", "properties": {
                    "d": { "type": "string", "x-roles": [ { "role": "auditor", "grant": "allow" } ] } } } } } }
            """);

        exposure.IsEmpty.ShouldBeTrue();
    }

    private static SchemaDefinition Definition(string schema)
    {
        var definition = JsonSerializer.Deserialize<SchemaDefinition>(
            $$"""{ "type": "master", "schema": {{schema}} }""",
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        definition.SetReference(new Reference("master", "bank", "sys-schemas", "1.0.0"));
        return definition;
    }

    [Fact]
    public void ExposureOf_ParsesASchemaObjectOnce_AndEveryOtherObjectOnItsOwn()
    {
        // The write guard, the read plan and the list query share this memo; it keys on the object, never the version,
        // so a republished schema (a new object) can never be served an older plan.
        var first = Definition(Schema);
        var other = Definition("""
            { "properties": { "documents": { "type": "array", "items": { "type": "object", "properties": {
                "owner": { "type": "string", "x-roles": [ { "role": "auditor", "grant": "allow" } ] } } } } } }
            """);

        SchemaRolesParser.ExposureOf(first).ShouldBeSameAs(SchemaRolesParser.ExposureOf(first));
        SchemaRolesParser.ExposureOf(first).PathRoleGrants.Keys.ShouldContain("documents.addedBy");
        SchemaRolesParser.ExposureOf(other).PathRoleGrants.Keys.ShouldBe(["documents.owner"]);
        SchemaRolesParser.ExposureOf(Definition("""{ "properties": { "a": { "type": "string" } } }"""))
            .ShouldBeSameAs(SchemaExposureMetadata.Empty);
    }

    [Fact]
    public void EnumerateRoleArrays_ReachesItemGrantsAndExemptions_NamingArrayLevelsWithBrackets()
    {
        var arrays = SchemaRolesParser.EnumerateRoleArrays(JsonDocument.Parse("""
            { "properties": { "documents": { "type": "array", "items": { "type": "object", "properties": {
                "addedBy": { "type": "string", "x-roles": [ { "role": "auditor", "grant": "allow" } ] },
                "pages": { "type": "array", "items": { "type": "object", "properties": {
                    "pan": { "type": "string", "x-masking": { "operator": "mask",
                        "roles": [ { "role": "auditor", "grant": "allow" } ] } } } } } } } } } }
            """).RootElement).ToList();

        arrays.Select(a => (a.Path, a.Member, a.Exemption)).ShouldBe(
        [
            ("documents[].addedBy", "schema.x-roles", false),
            ("documents[].pages[].pan", "schema.x-masking.roles", true)
        ], ignoreOrder: true);
    }
}
