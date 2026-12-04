using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Shared.Patching;

/// <summary>
/// The platform's rules on top of RFC 6902: a patch addresses instance data in its stored (camelCase) key form, its values
/// are put in that form, and a declared scope bounds where it may write.
/// </summary>
public sealed class JsonPatchConventionsTests
{
    private static JsonPatchDocument Parse(string json)
        => JsonPatchDocument.Parse(JsonDocument.Parse(json).RootElement).Value!;

    private static JsonPointer Pointer(string text) => JsonPointer.Parse(text, JsonPatchLimits.Default).Pointer!;

    [Theory]
    [InlineData("name", true)]
    [InlineData("firstName", true)]
    [InlineData("a/b", true)]
    [InlineData("0", true)]
    [InlineData("12", true)]
    [InlineData("-", true)]
    [InlineData("", true)]
    [InlineData("Name", false)]
    [InlineData("FirstName", false)]
    [InlineData("URL", false)]
    public void ASegment_IsCanonical_WhenItIsItsOwnCamelCaseForm(string segment, bool expected)
        => JsonPatchConventions.IsCanonicalSegment(segment).ShouldBe(expected);

    [Fact]
    public void ANonCanonicalPathSegment_IsRefused_WithTheOperation()
    {
        var document = Parse("""
            [ { "op": "add", "path": "/documents/-", "value": 1 },
              { "op": "replace", "path": "/profile/FirstName", "value": "Ada" } ]
            """);

        var error = JsonPatchConventions.Canonicalize(document).Error!;

        error.Code.ShouldBe(JsonPatchErrorCode.NonCanonicalSegment);
        error.OperationIndex.ShouldBe(1);
        error.Op.ShouldBe("replace");
        error.Path.ShouldBe("/profile/FirstName");
    }

    [Fact]
    public void ValueKeys_AreCamelCased_AtEveryDepth_AndTheInputIsNotChanged()
    {
        var document = Parse("""
            [ { "op": "add", "path": "/documents/-",
                "value": { "Name": "passport", "Meta": { "IssuedBy": "TR", "Tags": [ { "Kind": "id" } ] } } } ]
            """);

        var result = JsonPatchConventions.Canonicalize(document);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.Operations[0].Value!.ToJsonString().ShouldBe(
            """{"name":"passport","meta":{"issuedBy":"TR","tags":[{"kind":"id"}]}}""");
        document.Operations[0].Value!.ToJsonString().ShouldContain("\"Name\"");
    }

    [Fact]
    public void ScalarAndNullValues_PassThrough()
    {
        var document = Parse("""
            [ { "op": "replace", "path": "/a", "value": "Text" },
              { "op": "replace", "path": "/b", "value": null },
              { "op": "replace", "path": "/c", "value": [ 1, null, "X" ] },
              { "op": "remove", "path": "/d" } ]
            """);

        var operations = JsonPatchConventions.Canonicalize(document).Value!.Operations;

        operations[0].Value!.GetValue<string>().ShouldBe("Text");
        operations[1].Value.ShouldBeNull();
        operations[2].Value!.ToJsonString().ShouldBe("""[1,null,"X"]""");
        operations[3].Value.ShouldBeNull();
        operations[3].Op.ShouldBe(JsonPatchOperationType.Remove);
    }

    [Theory]
    [InlineData("""{ "Name": 1, "name": 2 }""")]
    [InlineData("""{ "outer": { "IsActive": true, "isActive": false } }""")]
    [InlineData("""[ { "x": [ { "Id": 1, "id": 2 } ] } ]""")]
    public void KeysThatCollideOnceCamelCased_AreRefused(string value)
    {
        var document = Parse($$"""[ { "op": "remove", "path": "/x" }, { "op": "add", "path": "/a", "value": {{value}} } ]""");

        var error = JsonPatchConventions.Canonicalize(document).Error!;

        error.Code.ShouldBe(JsonPatchErrorCode.CollidingKeys);
        error.OperationIndex.ShouldBe(1);
    }

    [Theory]
    [InlineData("/documents/0")]
    [InlineData("/documents/-")]
    [InlineData("/documents/0/name")]
    public void APathInsideTheScope_IsAccepted(string path)
    {
        var document = Parse($$"""[ { "op": "add", "path": "{{path}}", "value": 1 } ]""");

        JsonPatchConventions.CheckScope(document, Pointer("/documents")).ShouldBeNull();
    }

    [Theory]
    [InlineData("/documents")]
    [InlineData("/documentsArchive/0")]
    [InlineData("/profile")]
    [InlineData("/a/documents/0")]
    public void APathOutsideTheScope_OrTheScopeItself_IsRefused(string path)
    {
        var document = Parse($$"""[ { "op": "replace", "path": "{{path}}", "value": [] } ]""");

        var error = JsonPatchConventions.CheckScope(document, Pointer("/documents"))!;

        error.Code.ShouldBe(JsonPatchErrorCode.OutOfScope);
        error.Path.ShouldBe(path);
    }

    [Fact]
    public void ScopeSegments_AreComparedUnescaped()
    {
        var document = Parse("""[ { "op": "add", "path": "/a~1b/c", "value": 1 } ]""");

        JsonPatchConventions.CheckScope(document, Pointer("/a~1b")).ShouldBeNull();
    }

    [Fact]
    public void ACanonicalizedDocument_AppliesLikeTheOriginal()
    {
        var data = JsonNode.Parse("""{ "documents": [] }""")!;
        var document = JsonPatchConventions.Canonicalize(Parse("""
            [ { "op": "add", "path": "/documents/-", "value": { "Name": "passport" } } ]
            """)).Value!;

        JsonPatchApplier.Apply(data, document).Value!.ToJsonString()
            .ShouldBe("""{"documents":[{"name":"passport"}]}""");
    }
}
