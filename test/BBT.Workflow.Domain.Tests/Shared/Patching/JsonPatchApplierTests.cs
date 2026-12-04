using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Shared.Patching;

/// <summary>
/// RFC 6902 add / remove / replace applied to a document: in order, each on the result of the one before, all or nothing,
/// never touching the input. The "Appendix A" cases are the RFC's own examples for these three operations.
/// </summary>
public sealed class JsonPatchApplierTests
{
    private static JsonPatchResult<JsonNode> Apply(string document, string patch)
    {
        var parsed = JsonPatchDocument.Parse(JsonDocument.Parse(patch).RootElement);
        parsed.IsSuccess.ShouldBeTrue();
        return JsonPatchApplier.Apply(JsonNode.Parse(document)!, parsed.Value!);
    }

    private static void ShouldProduce(string document, string patch, string expected)
    {
        var result = Apply(document, patch);

        result.IsSuccess.ShouldBeTrue($"refused: {result.Error}");
        JsonNode.DeepEquals(result.Value, JsonNode.Parse(expected))
            .ShouldBeTrue($"expected {expected}, got {result.Value!.ToJsonString()}");
    }

    private static JsonPatchError ShouldConflict(string document, string patch, JsonPatchErrorCode code)
    {
        var result = Apply(document, patch);

        result.IsSuccess.ShouldBeFalse();
        result.Value.ShouldBeNull();
        result.Error!.Code.ShouldBe(code);
        result.Error.IsApplyConflict.ShouldBeTrue();
        return result.Error;
    }

    // ---- RFC 6902 Appendix A ----

    [Fact]
    public void A1_AddingAnObjectMember()
        => ShouldProduce("""{ "foo": "bar" }""", """[ { "op": "add", "path": "/baz", "value": "qux" } ]""",
            """{ "baz": "qux", "foo": "bar" }""");

    [Fact]
    public void A2_AddingAnArrayElement_MovesTheItemsFromThatPositionUp()
        => ShouldProduce("""{ "foo": [ "bar", "baz" ] }""", """[ { "op": "add", "path": "/foo/1", "value": "qux" } ]""",
            """{ "foo": [ "bar", "qux", "baz" ] }""");

    [Fact]
    public void A3_RemovingAnObjectMember()
        => ShouldProduce("""{ "baz": "qux", "foo": "bar" }""", """[ { "op": "remove", "path": "/baz" } ]""",
            """{ "foo": "bar" }""");

    [Fact]
    public void A4_RemovingAnArrayElement_MovesTheItemsAfterItDown()
        => ShouldProduce("""{ "foo": [ "bar", "qux", "baz" ] }""", """[ { "op": "remove", "path": "/foo/1" } ]""",
            """{ "foo": [ "bar", "baz" ] }""");

    [Fact]
    public void A5_ReplacingAValue()
        => ShouldProduce("""{ "baz": "qux", "foo": "bar" }""", """[ { "op": "replace", "path": "/baz", "value": "boo" } ]""",
            """{ "baz": "boo", "foo": "bar" }""");

    [Fact]
    public void A10_AddingANestedMemberObject()
        => ShouldProduce("""{ "foo": "bar" }""", """[ { "op": "add", "path": "/child", "value": { "grandchild": {} } } ]""",
            """{ "foo": "bar", "child": { "grandchild": {} } }""");

    [Fact]
    public void A11_IgnoringUnrecognizedElements()
        => ShouldProduce("""{ "foo": "bar" }""", """[ { "op": "add", "path": "/baz", "value": "qux", "xyz": 123 } ]""",
            """{ "foo": "bar", "baz": "qux" }""");

    [Fact]
    public void A12_AddingToANonexistentTarget_IsAnError()
        => ShouldConflict("""{ "foo": "bar" }""", """[ { "op": "add", "path": "/baz/bat", "value": "qux" } ]""",
            JsonPatchErrorCode.PathNotFound);

    [Fact]
    public void A16_AddingAnArrayValue_AddsItAsOneItem()
        => ShouldProduce("""{ "foo": [ "bar" ] }""", """[ { "op": "add", "path": "/foo/-", "value": [ "abc", "def" ] } ]""",
            """{ "foo": [ "bar", [ "abc", "def" ] ] }""");

    // ---- add ----

    [Fact]
    public void Add_WithDash_AppendsAtTheEnd()
        => ShouldProduce("""{ "ids": [ 1, 2 ] }""", """[ { "op": "add", "path": "/ids/-", "value": 3 } ]""",
            """{ "ids": [ 1, 2, 3 ] }""");

    [Fact]
    public void Add_AtTheLength_AlsoAppends()
        => ShouldProduce("""{ "ids": [ 1, 2 ] }""", """[ { "op": "add", "path": "/ids/2", "value": 3 } ]""",
            """{ "ids": [ 1, 2, 3 ] }""");

    [Fact]
    public void Add_AtZero_InsertsFirst()
        => ShouldProduce("""{ "ids": [ 1, 2 ] }""", """[ { "op": "add", "path": "/ids/0", "value": 0 } ]""",
            """{ "ids": [ 0, 1, 2 ] }""");

    [Fact]
    public void Add_ToAnEmptyArray()
        => ShouldProduce("""{ "ids": [] }""", """[ { "op": "add", "path": "/ids/0", "value": 1 } ]""",
            """{ "ids": [ 1 ] }""");

    [Fact]
    public void Add_PastTheLength_IsRefused()
        => ShouldConflict("""{ "ids": [ 1, 2 ] }""", """[ { "op": "add", "path": "/ids/3", "value": 4 } ]""",
            JsonPatchErrorCode.IndexOutOfRange);

    [Theory]
    [InlineData("01")]
    [InlineData("x")]
    [InlineData("-1")]
    public void Add_WithASegmentThatIsNotAPosition_OnAnArray_IsRefused(string segment)
        => ShouldConflict("""{ "ids": [ 1, 2 ] }""", $$"""[ { "op": "add", "path": "/ids/{{segment}}", "value": 4 } ]""",
            JsonPatchErrorCode.InvalidArrayIndex);

    [Fact]
    public void Add_OnAnExistingMember_ReplacesItsValue()
        => ShouldProduce("""{ "city": "Izmir", "name": "Ali" }""", """[ { "op": "add", "path": "/city", "value": "Ankara" } ]""",
            """{ "city": "Ankara", "name": "Ali" }""");

    [Fact]
    public void Add_OnAnObject_TakesAnyKey_IncludingDigitsAndDash()
        => ShouldProduce("""{ "map": {} }""",
            """[ { "op": "add", "path": "/map/01", "value": 1 }, { "op": "add", "path": "/map/-", "value": 2 } ]""",
            """{ "map": { "01": 1, "-": 2 } }""");

    [Fact]
    public void Add_ANullValue()
        => ShouldProduce("""{ "a": 1 }""", """[ { "op": "add", "path": "/b", "value": null } ]""",
            """{ "a": 1, "b": null }""");

    [Fact]
    public void Add_UnderAScalar_IsRefused()
        => ShouldConflict("""{ "name": "Ali" }""", """[ { "op": "add", "path": "/name/first", "value": "A" } ]""",
            JsonPatchErrorCode.NotAContainer);

    [Fact]
    public void Add_UnderANull_IsRefused()
        => ShouldConflict("""{ "address": null }""", """[ { "op": "add", "path": "/address/city", "value": "A" } ]""",
            JsonPatchErrorCode.NotAContainer);

    [Fact]
    public void Add_WithEscapedSegments()
        => ShouldProduce("""{}""", """[ { "op": "add", "path": "/a~1b", "value": 1 }, { "op": "add", "path": "/~01", "value": 2 } ]""",
            """{ "a/b": 1, "~1": 2 }""");

    // ---- remove ----

    [Fact]
    public void Remove_TheLastItem()
        => ShouldProduce("""{ "ids": [ 1, 2, 3 ] }""", """[ { "op": "remove", "path": "/ids/2" } ]""",
            """{ "ids": [ 1, 2 ] }""");

    [Fact]
    public void Remove_OnlyThePositionNamed_WhenTwoItemsAreEqual()
        => ShouldProduce("""{ "ids": [ 7, 7, 8 ] }""", """[ { "op": "remove", "path": "/ids/1" } ]""",
            """{ "ids": [ 7, 8 ] }""");

    [Fact]
    public void Remove_AMemberInsideAnArrayItem()
        => ShouldProduce("""{ "documents": [ { "name": "passport", "note": "x" } ] }""",
            """[ { "op": "remove", "path": "/documents/0/note" } ]""",
            """{ "documents": [ { "name": "passport" } ] }""");

    [Theory]
    [InlineData("/ids/3")]
    [InlineData("/ids/-")]
    public void Remove_PastTheEnd_IsRefused(string path)
        => ShouldConflict("""{ "ids": [ 1, 2, 3 ] }""", $$"""[ { "op": "remove", "path": "{{path}}" } ]""",
            JsonPatchErrorCode.IndexOutOfRange);

    [Fact]
    public void Remove_AMissingMember_IsRefused()
        => ShouldConflict("""{ "a": 1 }""", """[ { "op": "remove", "path": "/b" } ]""", JsonPatchErrorCode.PathNotFound);

    [Fact]
    public void Remove_IsCaseSensitive()
        => ShouldConflict("""{ "city": "Izmir" }""", """[ { "op": "remove", "path": "/City" } ]""", JsonPatchErrorCode.PathNotFound);

    // ---- replace ----

    [Fact]
    public void Replace_AnArrayItem_KeepsTheLength()
        => ShouldProduce("""{ "documents": [ { "name": "a" }, { "name": "b" } ] }""",
            """[ { "op": "replace", "path": "/documents/1", "value": { "name": "c" } } ]""",
            """{ "documents": [ { "name": "a" }, { "name": "c" } ] }""");

    [Fact]
    public void Replace_AFieldInsideAnArrayItem()
        => ShouldProduce("""{ "documents": [ { "name": "a", "status": "new" } ] }""",
            """[ { "op": "replace", "path": "/documents/0/status", "value": "approved" } ]""",
            """{ "documents": [ { "name": "a", "status": "approved" } ] }""");

    [Fact]
    public void Replace_WithAnotherType()
        => ShouldProduce("""{ "a": [ 1 ] }""", """[ { "op": "replace", "path": "/a", "value": { "b": 2 } } ]""",
            """{ "a": { "b": 2 } }""");

    [Fact]
    public void Replace_AMissingMember_IsRefused()
        => ShouldConflict("""{ "a": 1 }""", """[ { "op": "replace", "path": "/b", "value": 2 } ]""", JsonPatchErrorCode.PathNotFound);

    [Theory]
    [InlineData("/ids/2")]
    [InlineData("/ids/-")]
    public void Replace_PastTheEnd_IsRefused(string path)
        => ShouldConflict("""{ "ids": [ 1, 2 ] }""", $$"""[ { "op": "replace", "path": "{{path}}", "value": 0 } ]""",
            JsonPatchErrorCode.IndexOutOfRange);

    // ---- the walk to the target ----

    [Fact]
    public void AMissingParent_IsRefused_AtAnyDepth()
        => ShouldConflict("""{ "a": { "b": {} } }""", """[ { "op": "add", "path": "/a/x/c/d", "value": 1 } ]""",
            JsonPatchErrorCode.PathNotFound);

    [Fact]
    public void AnArrayPositionPastTheEnd_OnTheWay_IsRefused()
        => ShouldConflict("""{ "documents": [ {} ] }""", """[ { "op": "add", "path": "/documents/1/name", "value": "x" } ]""",
            JsonPatchErrorCode.IndexOutOfRange);

    [Fact]
    public void ADash_OnTheWay_IsRefused()
        => ShouldConflict("""{ "documents": [ {} ] }""", """[ { "op": "add", "path": "/documents/-/name", "value": "x" } ]""",
            JsonPatchErrorCode.IndexOutOfRange);

    [Fact]
    public void ANonPosition_OnTheWayThroughAnArray_IsRefused()
        => ShouldConflict("""{ "documents": [ {} ] }""", """[ { "op": "add", "path": "/documents/first/name", "value": "x" } ]""",
            JsonPatchErrorCode.InvalidArrayIndex);

    // ---- order, atomicity, isolation ----

    [Fact]
    public void Operations_RunInOrder_EachOnTheResultOfTheOneBefore()
        => ShouldProduce("""{}""", """
            [ { "op": "add", "path": "/documents", "value": [] },
              { "op": "add", "path": "/documents/-", "value": { "name": "a" } },
              { "op": "add", "path": "/documents/0", "value": { "name": "b" } },
              { "op": "replace", "path": "/documents/1/name", "value": "c" },
              { "op": "remove", "path": "/documents/0" } ]
            """, """{ "documents": [ { "name": "c" } ] }""");

    [Fact]
    public void AFailingOperation_RefusesTheWholePatch_AndNamesIt()
    {
        var document = JsonNode.Parse("""{ "ids": [ 1, 2 ], "name": "Ali" }""")!;
        var before = document.ToJsonString();
        var patch = JsonPatchDocument.Parse(JsonDocument.Parse("""
            [ { "op": "add", "path": "/ids/-", "value": 3 },
              { "op": "remove", "path": "/name" },
              { "op": "remove", "path": "/missing" } ]
            """).RootElement).Value!;

        var result = JsonPatchApplier.Apply(document, patch);

        result.IsSuccess.ShouldBeFalse();
        result.Value.ShouldBeNull();
        result.Error.ShouldBe(new JsonPatchError(2, "remove", "/missing", JsonPatchErrorCode.PathNotFound));
        document.ToJsonString().ShouldBe(before);
    }

    [Fact]
    public void TheInput_IsNeverModified_AndTheResultSharesNoNodeWithIt()
    {
        var document = JsonNode.Parse("""{ "documents": [ { "name": "a" } ] }""")!;
        var before = document.ToJsonString();
        var patch = JsonPatchDocument.Parse(JsonDocument.Parse(
            """[ { "op": "replace", "path": "/documents/0/name", "value": "b" } ]""").RootElement).Value!;

        var result = JsonPatchApplier.Apply(document, patch).Value!;
        result["documents"]![0]!["name"] = "changed-after";

        document.ToJsonString().ShouldBe(before);
    }

    [Fact]
    public void TheSamePatch_CanBeAppliedTwice_ItsValuesAreCopied()
    {
        var patch = JsonPatchDocument.Parse(JsonDocument.Parse(
            """[ { "op": "add", "path": "/tags", "value": [ "x" ] } ]""").RootElement).Value!;

        var first = JsonPatchApplier.Apply(JsonNode.Parse("{}")!, patch).Value!;
        first["tags"]!.AsArray().Add("mutated");
        var second = JsonPatchApplier.Apply(JsonNode.Parse("{}")!, patch).Value!;

        second.ToJsonString().ShouldBe("""{"tags":["x"]}""");
    }

    [Fact]
    public void AnEmptyPatch_ReturnsAnEqualCopy()
        => ShouldProduce("""{ "a": [ 1, { "b": null } ] }""", "[]", """{ "a": [ 1, { "b": null } ] }""");

    [Fact]
    public void ARootThatIsNotAContainer_IsRefused()
    {
        var patch = JsonPatchDocument.Parse(JsonDocument.Parse("""[ { "op": "add", "path": "/a", "value": 1 } ]""").RootElement).Value!;

        JsonPatchApplier.Apply(JsonValue.Create(5), patch).Error!.Code.ShouldBe(JsonPatchErrorCode.NotAContainer);
    }

    [Fact]
    public void NullArguments_Throw()
    {
        var patch = JsonPatchDocument.Parse(JsonDocument.Parse("[]").RootElement).Value!;

        Should.Throw<ArgumentNullException>(() => JsonPatchApplier.Apply(null!, patch));
        Should.Throw<ArgumentNullException>(() => JsonPatchApplier.Apply(JsonNode.Parse("{}")!, null!));
    }
}
