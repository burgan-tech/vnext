using System.Linq;
using System.Text.Json;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Shared.Patching;

/// <summary>
/// Reading a JSON Patch document: everything that does not depend on the data is decided here, so a malformed document
/// is refused before any data is read.
/// </summary>
public sealed class JsonPatchDocumentTests
{
    private static JsonPatchResult<JsonPatchDocument> Parse(string json, JsonPatchLimits? limits = null)
        => JsonPatchDocument.Parse(JsonDocument.Parse(json).RootElement, limits);

    private static void ShouldRefuse(string json, JsonPatchErrorCode code, int index = 0, JsonPatchLimits? limits = null)
    {
        var result = Parse(json, limits);

        result.IsSuccess.ShouldBeFalse();
        result.Error!.Code.ShouldBe(code);
        result.Error.OperationIndex.ShouldBe(index);
        result.Error.IsApplyConflict.ShouldBeFalse();
    }

    [Fact]
    public void TheThreeOperations_AreRead_InOrder()
    {
        var result = Parse("""
            [ { "op": "add", "path": "/documents/-", "value": { "name": "passport" } },
              { "op": "remove", "path": "/documents/0" },
              { "op": "replace", "path": "/city", "value": "Ankara" } ]
            """);

        result.IsSuccess.ShouldBeTrue();
        var operations = result.Value!.Operations;
        operations.Select(o => o.Op).ShouldBe(
            [JsonPatchOperationType.Add, JsonPatchOperationType.Remove, JsonPatchOperationType.Replace]);
        operations.Select(o => o.Index).ShouldBe([0, 1, 2]);
        operations.Select(o => o.OpName).ShouldBe(["add", "remove", "replace"]);
        operations[0].Path.Segments.ShouldBe(["documents", "-"]);
        operations[0].Value!["name"]!.GetValue<string>().ShouldBe("passport");
        operations[1].Value.ShouldBeNull();
        operations[2].Value!.GetValue<string>().ShouldBe("Ankara");
    }

    [Fact]
    public void AnEmptyDocument_IsValid_AndChangesNothing()
        => Parse("[]").Value!.Operations.ShouldBeEmpty();

    [Fact]
    public void ANullValue_IsAValue()
    {
        var result = Parse("""[ { "op": "replace", "path": "/note", "value": null } ]""");

        result.IsSuccess.ShouldBeTrue();
        result.Value!.Operations[0].Value.ShouldBeNull();
    }

    [Fact]
    public void UnknownMembers_AreIgnored_AsRfc6902Section4Says()
    {
        // RFC 6902 Appendix A.11; "from" is not a member of add/remove/replace either.
        var result = Parse("""
            [ { "op": "add", "path": "/baz", "value": "qux", "xyz": 123 },
              { "op": "remove", "path": "/baz", "value": "ignored", "from": "/x" } ]
            """);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.Operations[1].Value.ShouldBeNull();
    }

    [Theory]
    [InlineData("""{ "op": "add", "path": "/a", "value": 1 }""")]
    [InlineData("\"add\"")]
    [InlineData("null")]
    public void ABodyThatIsNotAnArray_IsRefused(string json)
        => ShouldRefuse(json, JsonPatchErrorCode.NotAnArray, index: -1);

    [Fact]
    public void MoreOperationsThanTheLimit_AreRefused_BeforeAnyIsRead()
    {
        var limits = new JsonPatchLimits(MaxOperations: 2);

        Parse("""[ {"op":"remove","path":"/a"}, {"op":"remove","path":"/b"} ]""", limits).IsSuccess.ShouldBeTrue();
        ShouldRefuse("""[ {"op":"remove","path":"/a"}, {"op":"remove","path":"/b"}, 42 ]""",
            JsonPatchErrorCode.TooManyOperations, index: -1, limits);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(5000, JsonPatchLimits.HardMaxOperations)]
    [InlineData(100, 100)]
    public void TheOperationLimit_IsClamped(int configured, int effective)
        => new JsonPatchLimits(MaxOperations: configured).EffectiveMaxOperations.ShouldBe(effective);

    [Fact]
    public void AnOperationThatIsNotAnObject_IsRefused_WithItsIndex()
        => ShouldRefuse("""[ { "op": "remove", "path": "/a" }, [] ]""", JsonPatchErrorCode.OperationNotAnObject, index: 1);

    [Theory]
    [InlineData("""[ { "op": "remove", "op": "add", "path": "/a", "value": 1 } ]""")]
    [InlineData("""[ { "op": "remove", "path": "/a", "path": "/b" } ]""")]
    [InlineData("""[ { "op": "add", "path": "/a", "value": 1, "value": 2 } ]""")]
    [InlineData("""[ { "op": "remove", "path": "/a", "x": 1, "x": 2 } ]""")]
    [InlineData("""[ { "op": "add", "path": "/a", "value": { "k": 1, "k": 2 } } ]""")]
    [InlineData("""[ { "op": "add", "path": "/a", "value": [ { "deep": { "k": 1, "k": 2 } } ] } ]""")]
    public void ARepeatedMember_InTheOperationOrInsideItsValue_IsRefused(string json)
        => ShouldRefuse(json, JsonPatchErrorCode.DuplicateMember);

    [Fact]
    public void AMissingOp_IsRefused()
        => ShouldRefuse("""[ { "path": "/a" } ]""", JsonPatchErrorCode.MissingOp);

    [Theory]
    [InlineData("""[ { "op": 1, "path": "/a" } ]""")]
    [InlineData("""[ { "op": "remove", "path": 1 } ]""")]
    [InlineData("""[ { "op": "remove", "path": null } ]""")]
    public void AnOpOrPathThatIsNotAString_IsRefused(string json)
        => ShouldRefuse(json, JsonPatchErrorCode.InvalidMemberType);

    [Theory]
    [InlineData("test")]
    [InlineData("move")]
    [InlineData("copy")]
    public void TestMoveAndCopy_AreRefused_AsUnsupported(string op)
    {
        var result = Parse($$"""[ { "op": "{{op}}", "path": "/a", "from": "/b", "value": 1 } ]""");

        result.Error!.Code.ShouldBe(JsonPatchErrorCode.UnsupportedOperation);
        result.Error.Op.ShouldBe(op);
        result.Error.Path.ShouldBe("/a");
    }

    [Theory]
    [InlineData("Add")]
    [InlineData("ADD")]
    [InlineData("delete")]
    [InlineData("")]
    public void AnOpThatIsNotAnRfcOperation_IsUnknown(string op)
        => ShouldRefuse($$"""[ { "op": "{{op}}", "path": "/a", "value": 1 } ]""", JsonPatchErrorCode.UnknownOperation);

    [Fact]
    public void AMissingPath_IsRefused()
        => ShouldRefuse("""[ { "op": "remove" } ]""", JsonPatchErrorCode.MissingPath);

    [Theory]
    [InlineData("add")]
    [InlineData("replace")]
    public void AddAndReplace_WithoutAValue_AreRefused(string op)
        => ShouldRefuse($$"""[ { "op": "{{op}}", "path": "/a" } ]""", JsonPatchErrorCode.MissingValue);

    [Fact]
    public void AMalformedPointer_IsRefused_WithThePathAsSent()
    {
        var result = Parse("""[ { "op": "remove", "path": "a/b" } ]""");

        result.Error!.Code.ShouldBe(JsonPatchErrorCode.InvalidPointer);
        result.Error.Path.ShouldBe("a/b");
        result.Error.Op.ShouldBe("remove");
    }

    [Theory]
    [InlineData("add")]
    [InlineData("remove")]
    [InlineData("replace")]
    public void TheWholeDocument_CannotBeTargeted(string op)
        => ShouldRefuse($$"""[ { "op": "{{op}}", "path": "", "value": {} } ]""", JsonPatchErrorCode.RootPointer);

    [Fact]
    public void TheFirstBadOperation_IsReported()
    {
        var result = Parse("""
            [ { "op": "remove", "path": "/a" },
              { "op": "test", "path": "/b", "value": 1 },
              { "op": "add", "path": "/c" } ]
            """);

        result.Error!.OperationIndex.ShouldBe(1);
        result.Error.Code.ShouldBe(JsonPatchErrorCode.UnsupportedOperation);
    }
}
