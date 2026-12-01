using System.Linq;
using System.Text.Json;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Definitions.Schemas;

/// <summary>
/// vnext#1261 publish rules: field protection inside array <c>items</c> is accepted where the runtime applies it, and
/// rejected wherever it would be silently ignored — now for <c>x-roles</c> too, which used to publish anywhere.
/// </summary>
public sealed class FieldMaskingDefinitionArrayItemsTests
{
    private const string Allow = """[ { "role": "auditor", "grant": "allow" } ]""";

    private static JsonElement Schema(string properties) =>
        JsonDocument.Parse($$"""{ "type": "object", "properties": { {{properties}} } }""").RootElement;

    private static System.Collections.Generic.IReadOnlyList<FieldExposureError> Validate(string properties)
        => FieldMaskingDefinition.Validate(Schema(properties), "master");

    private static FieldExposureError Only(string properties)
    {
        var errors = Validate(properties);
        errors.Count.ShouldBe(1, string.Join(" | ", errors.Select(e => e.Message)));
        return errors[0];
    }

    /// <summary>An x-roles placement finding: reported as a warning, because every such schema published before.</summary>
    private static FieldExposureError OnlyWarning(string properties)
    {
        var finding = Only(properties);
        finding.Keyword.ShouldBe("x-roles");
        finding.IsWarning.ShouldBeTrue();
        return finding;
    }

    // ── accepted ─────────────────────────────────────────────────────────────

    [Fact]
    public void RolesAndMasking_InsideItems_AtAnyDepth_AreAccepted()
        => Validate($$"""
            "documents": { "type": "array", "items": { "type": "object", "properties": {
                "addedBy": { "type": "string", "x-roles": {{Allow}} },
                "iban": { "type": "string", "x-masking": { "operator": "mask", "params": { "keepLast": 4 } } },
                "pages": { "type": "array", "items": { "type": "object", "properties": {
                    "reviewer": { "type": "string", "x-roles": {{Allow}} } } } } } } },
            "grid": { "type": "array", "items": { "type": "array", "items": { "type": "object", "properties": {
                "secret": { "type": ["string", "null"], "x-masking": { "operator": "replace", "params": { "value": "***" } } } } } } }
            """).ShouldBeEmpty();

    [Fact]
    public void MaskingOnScalarStringItems_IsAccepted()
        => Validate("""
            "phones": { "type": "array", "items": { "type": "string", "x-masking": { "operator": "mask", "params": { "keepFirst": 2 } } } }
            """).ShouldBeEmpty();

    [Fact]
    public void RolesOnTheArrayPropertyItself_StaysAccepted()
        => Validate($$"""
            "accounts": { "type": "array", "x-roles": {{Allow}}, "items": { "type": "object", "properties": { "iban": { "type": "string" } } } }
            """).ShouldBeEmpty();

    [Fact]
    public void AFilterKeywordOnASiblingField_DoesNotBlockMaskingInsideItems()
        => Validate("""
            "status": { "type": "string", "x-filterOperators": ["eq"] },
            "cards": { "type": "array", "items": { "type": "object", "properties": {
                "pan": { "type": "string", "x-masking": { "operator": "mask" } } } } }
            """).ShouldBeEmpty();

    // ── x-roles placement ────────────────────────────────────────────────────

    [Fact]
    public void RolesOnTheItemsSchemaItself_IsAWarning_PointingAtTheArrayProperty()
    {
        var error = OnlyWarning($$"""
            "tags": { "type": "array", "items": { "type": "string", "x-roles": {{Allow}} } }
            """);

        error.Message.ShouldContain("'tags[]'");
        error.Message.ShouldContain("Declare it on the array property ('tags')");
    }

    [Theory]
    [InlineData("""
        "rows": { "type": "array", "items": { "anyOf": [ { "type": "object", "properties": {
            "owner": { "type": "string", "x-roles": [ { "role": "auditor", "grant": "allow" } ] } } } ] } }
        """)]
    [InlineData("""
        "byId": { "type": "object", "additionalProperties": { "type": "object", "properties": {
            "owner": { "type": "string", "x-roles": [ { "role": "auditor", "grant": "allow" } ] } } } }
        """)]
    [InlineData("""
        "pair": { "type": "array", "prefixItems": [ { "type": "object", "properties": {
            "owner": { "type": "string", "x-roles": [ { "role": "auditor", "grant": "allow" } ] } } } ] }
        """)]
    [InlineData("""
        "tuple": { "type": "array", "items": [ { "type": "object", "properties": {
            "owner": { "type": "string", "x-roles": [ { "role": "auditor", "grant": "allow" } ] } } } ] }
        """)]
    public void RolesWhereTheRuntimeNeverLooks_IsAWarning(string properties)
        => OnlyWarning(properties).Message.ShouldContain("ignored and the field served to every caller");

    [Fact]
    public void RolesInsideDefsReachedThroughARef_IsAWarning()
    {
        var errors = FieldMaskingDefinition.Validate(JsonDocument.Parse("""
            { "type": "object",
              "properties": { "rows": { "type": "array", "items": { "$ref": "#/$defs/row" } } },
              "$defs": { "row": { "type": "object", "properties": {
                  "owner": { "type": "string", "x-roles": [ { "role": "auditor", "grant": "allow" } ] } } } } }
            """).RootElement, "master");

        var finding = errors.ShouldHaveSingleItem();
        finding.Keyword.ShouldBe("x-roles");
        finding.IsWarning.ShouldBeTrue();
    }

    [Fact]
    public void RolesThatIsNotAnArray_IsAWarning()
        => OnlyWarning("""  "note": { "type": "string", "x-roles": "auditor" }  """).Message.ShouldContain("must be an array");

    [Fact]
    public void TwoRoleDeclarationsOnOneRuntimePath_AreAWarning()
    {
        // A node that is both object and array: properties.x and items.properties.x are the same rule key.
        var error = OnlyWarning($$"""
            "mixed": { "type": ["object", "array"],
                "properties": { "x": { "type": "string", "x-roles": {{Allow}} } },
                "items": { "type": "object", "properties": { "x": { "type": "string", "x-roles": {{Allow}} } } } }
            """);

        error.Message.ShouldContain("same path at runtime");
    }

    // ── transforms inside items ──────────────────────────────────────────────

    [Theory]
    [InlineData("hash")]
    [InlineData("encrypt")]
    public void EncryptionInsideItems_IsAccepted_OnObjectAndScalarItems(string type)
        => Validate($$"""
            "list": { "type": "array", "items": { "type": "object", "properties": {
                "e": { "type": "string", "x-encryption": { "type": "{{type}}" } } } } },
            "ids": { "type": "array", "items": { "type": "string", "x-encryption": { "type": "{{type}}" } } }
            """).ShouldBeEmpty();

    [Fact]
    public void AHashInsideItems_KeepsTheHashRules()
    {
        var error = Only("""
            "list": { "type": "array", "items": { "type": "object", "properties": {
                "e": { "type": "string", "pattern": "^[0-9]+$", "x-encryption": { "type": "hash" } } } } }
            """);

        error.Keyword.ShouldBe("x-encryption");
        error.IsWarning.ShouldBeFalse();
        error.Message.ShouldContain("Field 'list[].e'");
        error.Message.ShouldContain("pattern");
    }

    [Fact]
    public void EncryptionInsideItems_BelowAnArrayWithAFilterKeyword_IsAnError()
    {
        var error = Only("""
            "list": { "type": "array", "x-filterOperators": ["includes"], "items": { "type": "object", "properties": {
                "e": { "type": "string", "x-encryption": { "type": "encrypt" } } } } }
            """);

        error.Keyword.ShouldBe("x-encryption");
        error.IsWarning.ShouldBeFalse();
    }

    [Theory]
    [InlineData("""{ "x-filterOperators": ["includes"] }""", "cards")]
    [InlineData("""{ "x-sortable": true }""", "cards")]
    public void MaskingInsideItems_BelowAnArrayWithAFilterKeyword_IsRejected(string keyword, string ancestor)
    {
        var filter = keyword.Trim('{', '}', ' ');
        var error = Only($$"""
            "cards": { "type": "array", {{filter}}, "items": { "type": "object", "properties": {
                "pan": { "type": "string", "x-masking": { "operator": "mask" } } } } }
            """);

        error.Keyword.ShouldBe("x-masking");
        error.Message.ShouldContain($"cannot sit below '{ancestor}'");
    }

    [Fact]
    public void MaskingInsideItems_BelowAnObjectWithAFilterKeyword_IsRejected()
    {
        var error = Only("""
            "wallet": { "type": "object", "x-filterOperators": ["includes"], "properties": {
                "cards": { "type": "array", "items": { "type": "object", "properties": {
                    "pan": { "type": "string", "x-masking": { "operator": "mask" } } } } } } }
            """);

        error.Message.ShouldContain("cannot sit below 'wallet'");
    }

    [Fact]
    public void MaskingOnScalarItems_ThatAreNotStrings_IsRejected()
        => Only("""
            "counts": { "type": "array", "items": { "type": "integer", "x-masking": { "operator": "mask" } } }
            """).Message.ShouldContain("type \"string\"");
}
