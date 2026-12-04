using System.Text.Json;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Shared.Patching;

/// <summary>
/// vnext#1233 field security for JSON Patch: which operations a caller may send is decided from the operations and the
/// schema's rule keys alone, before any data is read — hidden keys are unreachable in every direction, a masked field may
/// be overwritten but not replaced through an ancestor, files and computed fields are never written, and a write that
/// touches a protected value is never deduplicated.
/// </summary>
public sealed class JsonPatchAddressabilityTests
{
    private static readonly JsonPatchProtectedPaths Paths = new(
        Hidden: ["documents.addedBy", "audit"],
        Masked: ["customer.pan"],
        Unwritable: ["files.scan", "customer.fullName"],
        Sealed: ["customer.pan", "customer.ssn"]);

    private static JsonPatchDocument Parse(string json)
        => JsonPatchDocument.Parse(JsonDocument.Parse(json).RootElement).Value!;

    private static JsonPatchError? Refused(string operations, JsonPatchProtectedPaths? paths = null)
        => JsonPatchAddressability.FindRefused(Parse(operations), paths ?? Paths);

    // ── Hidden (x-roles) ────────────────────────────────────────────────────

    [Theory]
    [InlineData("""[ { "op": "replace", "path": "/documents/0/addedBy", "value": "x" } ]""")] // the hidden field, by position
    [InlineData("""[ { "op": "remove", "path": "/documents/3" } ]""")] // an element that holds it
    [InlineData("""[ { "op": "replace", "path": "/documents", "value": [] } ]""")] // the array that holds it
    [InlineData("""[ { "op": "add", "path": "/documents/-", "value": { "title": "t" } } ]""")] // append: fail closed
    [InlineData("""[ { "op": "add", "path": "/audit", "value": 1 } ]""")] // the hidden key itself
    [InlineData("""[ { "op": "add", "path": "/audit/by", "value": "x" } ]""")] // under it
    public void AnOperationRelatedToAHiddenKey_IsRefused(string operations)
    {
        var refused = Refused(operations);

        refused.ShouldNotBeNull();
        refused.Code.ShouldBe(JsonPatchErrorCode.ProtectedField);
    }

    [Fact]
    public void ASiblingOfAHiddenField_IsAddressable()
        => Refused("""[ { "op": "replace", "path": "/documents/0/title", "value": "t" } ]""").ShouldBeNull();

    [Fact]
    public void TheRefusalNamesTheOperation_NeverTheValue()
    {
        var refused = Refused("""
            [ { "op": "replace", "path": "/caseRef", "value": "ok" },
              { "op": "replace", "path": "/audit", "value": "secret-42" } ]
            """);

        refused.ShouldNotBeNull();
        refused.OperationIndex.ShouldBe(1);
        refused.Path.ShouldBe("/audit");
        refused.ToString().ShouldNotContain("secret-42");
    }

    [Fact]
    public void ARefusal_DoesNotDependOnTheData()
    {
        // The same answer whether or not element 99 exists: nothing about the stored data is read.
        Refused("""[ { "op": "remove", "path": "/documents/99/addedBy" } ]""").ShouldNotBeNull();
        Refused("""[ { "op": "remove", "path": "/documents/0/addedBy" } ]""").ShouldNotBeNull();
    }

    [Fact]
    public void AnAllDigitObjectKey_CanOnlyWidenARefusal()
    {
        // "/years/2024/secret" is read both as given and with "2024" dropped as a position.
        var paths = new JsonPatchProtectedPaths(Hidden: ["years.2024.secret"], [], [], []);

        Refused("""[ { "op": "replace", "path": "/years/2024/secret", "value": 1 } ]""", paths).ShouldNotBeNull();
        Refused("""[ { "op": "replace", "path": "/years/2024/open", "value": 1 } ]""", paths).ShouldBeNull();
    }

    // ── Masked (x-masking) ──────────────────────────────────────────────────

    [Theory]
    [InlineData("""[ { "op": "replace", "path": "/customer/pan", "value": "4111" } ]""")]
    [InlineData("""[ { "op": "remove", "path": "/customer/pan" } ]""")]
    [InlineData("""[ { "op": "add", "path": "/customer/name", "value": "Ada" } ]""")]
    public void TheMaskedFieldItself_OrASibling_IsWritable(string operations)
        => Refused(operations).ShouldBeNull();

    [Theory]
    [InlineData("""[ { "op": "replace", "path": "/customer", "value": { "pan": "4111" } } ]""")]
    [InlineData("""[ { "op": "remove", "path": "/customer" } ]""")]
    public void AStrictAncestorOfAMaskedField_IsRefused(string operations)
        => Refused(operations)!.Code.ShouldBe(JsonPatchErrorCode.ProtectedField);

    // ── Unwritable (x-storage, x-computed) ──────────────────────────────────

    [Theory]
    [InlineData("""[ { "op": "replace", "path": "/files/0/scan", "value": {} } ]""")]
    [InlineData("""[ { "op": "remove", "path": "/files/0" } ]""")]
    [InlineData("""[ { "op": "add", "path": "/files/-", "value": {} } ]""")]
    [InlineData("""[ { "op": "replace", "path": "/customer/fullName", "value": "x" } ]""")]
    [InlineData("""[ { "op": "replace", "path": "/customer", "value": {} } ]""")]
    public void AFileOrAComputedField_IsNeverWritten_InAnyDirection(string operations)
        => Refused(operations)!.Code.ShouldBe(JsonPatchErrorCode.ProtectedField);

    // ── Encrypted fields and deduplication ──────────────────────────────────

    [Fact]
    public void AnEncryptedField_IsWritable_ButItsWriteIsNeverDeduplicated()
    {
        var document = Parse("""[ { "op": "replace", "path": "/customer/ssn", "value": "123" } ]""");

        JsonPatchAddressability.FindRefused(document, Paths).ShouldBeNull();
        JsonPatchAddressability.WritesProtectedValue(document, Paths).ShouldBeTrue();
    }

    [Theory]
    [InlineData("""[ { "op": "replace", "path": "/customer/pan", "value": "4111" } ]""", true)]
    [InlineData("""[ { "op": "remove", "path": "/customer/ssn" } ]""", true)]
    [InlineData("""[ { "op": "replace", "path": "/customer/name", "value": "Ada" } ]""", false)]
    [InlineData("""[ { "op": "replace", "path": "/caseRef", "value": "x" } ]""", false)]
    public void OnlyAWriteRelatedToAProtectedValue_IsNeverDeduplicated(string operations, bool expected)
        => JsonPatchAddressability.WritesProtectedValue(Parse(operations), Paths).ShouldBe(expected);

    [Fact]
    public void WithoutRules_EveryOperationIsAddressable_AndMayBeDeduplicated()
    {
        var document = Parse("""
            [ { "op": "remove", "path": "/documents/0/addedBy" },
              { "op": "replace", "path": "/customer", "value": {} } ]
            """);

        JsonPatchAddressability.FindRefused(document, JsonPatchProtectedPaths.None).ShouldBeNull();
        JsonPatchAddressability.WritesProtectedValue(document, JsonPatchProtectedPaths.None).ShouldBeFalse();
    }
}
