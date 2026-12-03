using System;
using System.Collections.Generic;
using System.Text.Json;
using BBT.Workflow.Execution;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Domain.Tests.Execution.TransientInput;

/// <summary>
/// vnext#1237: the declared <c>transientInput</c> fields are taken out of a request payload, and every shape that would
/// leave a copy behind (non-string, other spelling, repeated member, array on the path) is refused before anything is
/// stored. Messages name paths and member names, never values.
/// </summary>
public class TransientInputExtractorTests
{
    private const string Key = "login";
    private const string Secret = "s3cr3t-Value-1234";

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static TransientInputExtraction Extract(string json, params string[] paths)
    {
        var result = TransientInputExtractor.Extract(Json(json), Key, paths);
        result.IsSuccess.ShouldBeTrue(result.IsSuccess ? null : result.Error.Message);
        return result.Value;
    }

    [Fact]
    public void TopLevelString_IsTakenOut_AndTheRestIsKept()
    {
        var extraction = Extract($$"""{"userName":"ali","password":"{{Secret}}","remember":true}""", "password");

        extraction.Changed.ShouldBeTrue();
        extraction.Payload!.Value.GetRawText().ShouldNotContain(Secret);
        extraction.Payload.Value.TryGetProperty("password", out _).ShouldBeFalse();
        extraction.Payload.Value.GetProperty("userName").GetString().ShouldBe("ali");
        extraction.Payload.Value.GetProperty("remember").GetBoolean().ShouldBeTrue();
        extraction.Values.GetString("password").ShouldBe(Secret);
        extraction.Values.Count.ShouldBe(1);
    }

    [Fact]
    public void NestedString_IsTakenOut_SiblingsStay()
    {
        var extraction = Extract($$"""{"card":{"pan":"4111","cvv":"{{Secret}}","exp":"12/30"},"amount":10}""", "card.cvv");

        var card = extraction.Payload!.Value.GetProperty("card");
        card.TryGetProperty("cvv", out _).ShouldBeFalse();
        card.GetProperty("pan").GetString().ShouldBe("4111");
        card.GetProperty("exp").GetString().ShouldBe("12/30");
        extraction.Payload.Value.GetProperty("amount").GetInt32().ShouldBe(10);
        extraction.Values.GetString("card.cvv").ShouldBe(Secret);
    }

    [Fact]
    public void SeveralPaths_AllTakenOut()
    {
        var extraction = Extract($$$"""{"password":"a{{{Secret}}}","otp":"123456","card":{"cvv":"999"}}""",
            "password", "otp", "card.cvv");

        extraction.Payload!.Value.GetRawText().ShouldBe("""{"card":{}}""");
        extraction.Values.Paths.ShouldBe(new[] { "password", "otp", "card.cvv" }, ignoreOrder: true);
    }

    [Fact]
    public void NullValue_IsDropped_AndNotAValue()
    {
        var extraction = Extract("""{"password":null,"userName":"ali"}""", "password");

        extraction.Payload!.Value.TryGetProperty("password", out _).ShouldBeFalse();
        extraction.Values.Has("password").ShouldBeFalse();
        extraction.Values.Count.ShouldBe(0);
    }

    [Fact]
    public void AbsentField_LeavesThePayloadUntouched()
    {
        var payload = Json("""{"userName":"ali"}""");
        var result = TransientInputExtractor.Extract(payload, Key, new[] { "password", "card.cvv" });

        result.IsSuccess.ShouldBeTrue();
        result.Value.Changed.ShouldBeFalse();
        result.Value.Payload!.Value.GetRawText().ShouldBe(payload.GetRawText());
        result.Value.Values.Count.ShouldBe(0);
    }

    [Fact]
    public void ScalarWhereAnObjectIsExpected_IsKeptAsIs()
    {
        var extraction = Extract("""{"card":"none"}""", "card.cvv");

        extraction.Payload!.Value.GetProperty("card").GetString().ShouldBe("none");
        extraction.Values.Count.ShouldBe(0);
    }

    [Theory]
    [InlineData("""{"password":1234}""")]
    [InlineData("""{"password":true}""")]
    [InlineData("""{"password":{"value":"x"}}""")]
    [InlineData("""{"password":["x"]}""")]
    public void NonStringValue_IsRefused_WithoutQuotingIt(string json)
    {
        var result = TransientInputExtractor.Extract(Json(json), Key, new[] { "password" });

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.TransientInputNotString);
        result.Error.Message.ShouldNotBeNull().ShouldContain("'password'");
        result.Error.Message.ShouldNotContain("1234");
        result.Error.Message.ShouldNotContain("\"x\"");
    }

    [Theory]
    [InlineData("""{"Password":"VALUE"}""", "Password")]
    [InlineData("""{"PASSWORD":"VALUE"}""", "PASSWORD")]
    public void CaseVariantOfALeaf_IsRefused(string json, string found)
    {
        var result = TransientInputExtractor.Extract(Json(json), Key, new[] { "password" });

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.TransientInputNameConflict);
        result.Error.Message.ShouldNotBeNull().ShouldContain(found);
        result.Error.Message.ShouldNotContain("VALUE");
    }

    [Fact]
    public void CaseVariantOfAnIntermediateSegment_IsRefused()
    {
        var result = TransientInputExtractor.Extract(Json("""{"Card":{"cvv":"VALUE"}}"""), Key, new[] { "card.cvv" });

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.TransientInputNameConflict);
        result.Error.Message.ShouldNotBeNull().ShouldNotContain("VALUE");
    }

    [Fact]
    public void RepeatedMember_IsRefused()
    {
        var result = TransientInputExtractor.Extract(Json("""{"password":"one","password":"two"}"""), Key, new[] { "password" });

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.TransientInputNameConflict);
        result.Error.Message.ShouldNotBeNull().ShouldNotContain("one");
        result.Error.Message.ShouldNotContain("two");
    }

    [Fact]
    public void ArrayOnTheDeclaredPath_IsRefused()
    {
        var result = TransientInputExtractor.Extract(Json("""{"card":[{"cvv":"VALUE"}]}"""), Key, new[] { "card.cvv" });

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.TransientInputNameConflict);
        result.Error.Message.ShouldNotBeNull().ShouldNotContain("VALUE");
    }

    [Fact]
    public void UndeclaredMemberThatOnlyResemblesAPath_IsNotTouched()
    {
        var extraction = Extract("""{"passwordHint":"blue","card_cvv":"1"}""", "password", "card.cvv");

        extraction.Changed.ShouldBeFalse();
        extraction.Values.Count.ShouldBe(0);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""["password"]""")]
    [InlineData("\"password\"")]
    public void NonObjectPayload_IsLeftAlone(string json)
    {
        var result = TransientInputExtractor.Extract(Json(json), Key, new[] { "password" });

        result.IsSuccess.ShouldBeTrue();
        result.Value.Changed.ShouldBeFalse();
        result.Value.Values.Count.ShouldBe(0);
    }

    [Fact]
    public void NoPayload_IsLeftAlone()
    {
        var result = TransientInputExtractor.Extract(null, Key, new[] { "password" });

        result.IsSuccess.ShouldBeTrue();
        result.Value.Payload.ShouldBeNull();
        result.Value.Values.Count.ShouldBe(0);
    }

    [Fact]
    public void NoDeclaredPaths_IsLeftAlone()
    {
        var result = TransientInputExtractor.Extract(Json("""{"password":"x"}"""), Key, Array.Empty<string>());

        result.Value.Changed.ShouldBeFalse();
        result.Value.Payload!.Value.GetProperty("password").GetString().ShouldBe("x");
    }

    [Fact]
    public void InvalidDeclaredPath_FailsClosed()
    {
        Should.Throw<InvalidOperationException>(() =>
            TransientInputExtractor.Extract(Json("""{"items":[{"pin":"1"}]}"""), Key, new[] { "items[].pin" }));
    }

    [Fact]
    public void Check_RefusesWhatExtractRefuses_AndChangesNothing()
    {
        TransientInputExtractor.Check(Json("""{"password":1}"""), Key, new[] { "password" })
            .Error.Code.ShouldBe(WorkflowErrorCodes.TransientInputNotString);
        TransientInputExtractor.Check(Json("""{"Password":"x"}"""), Key, new[] { "password" })
            .Error.Code.ShouldBe(WorkflowErrorCodes.TransientInputNameConflict);
        TransientInputExtractor.Check(Json("""{"password":"x"}"""), Key, new[] { "password" }).IsSuccess.ShouldBeTrue();
        TransientInputExtractor.Check(null, Key, new[] { "password" }).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public void RemovePaths_RemovesDeclaredMembers_CaseVariantsAndArraysToo()
    {
        var stripped = TransientInputExtractor.RemovePaths(
            Json("""{"password":"a","Password":"b","card":{"cvv":"c","pan":"d"},"tokens":{"otp":["e"]},"keep":1}"""),
            new[] { "password", "card.cvv", "tokens.otp" });

        var text = stripped.GetRawText();
        foreach (var gone in new[] { "\"a\"", "\"b\"", "\"c\"", "\"e\"" })
            text.ShouldNotContain(gone);
        stripped.GetProperty("card").GetProperty("pan").GetString().ShouldBe("d");
        stripped.GetProperty("keep").GetInt32().ShouldBe(1);
    }

    [Fact]
    public void RemovePaths_WithNothingToRemove_ReturnsTheSameElement()
    {
        var payload = Json("""{"keep":1}""");
        TransientInputExtractor.RemovePaths(payload, new[] { "password" }).GetRawText().ShouldBe(payload.GetRawText());
        TransientInputExtractor.RemovePaths(Json("[1]"), new[] { "password" }).GetRawText().ShouldBe("[1]");
    }
}

/// <summary>vnext#1237: the declaration's path grammar.</summary>
public class TransientInputPathTests
{
    [Theory]
    [InlineData("password", new[] { "password" })]
    [InlineData("card.cvv", new[] { "card", "cvv" })]
    [InlineData("a.b.c", new[] { "a", "b", "c" })]
    [InlineData("pin-code", new[] { "pin-code" })]
    public void ValidPaths_Parse(string path, string[] expected)
    {
        TransientInputPath.TryParse(path, out var segments, out var error).ShouldBeTrue();
        error.ShouldBeNull();
        segments.ShouldBe(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a..b")]
    [InlineData(".a")]
    [InlineData("a.")]
    [InlineData(" a")]
    [InlineData("a .b")]
    [InlineData("items[].pin")]
    [InlineData("items[0].pin")]
    [InlineData("card.*")]
    public void InvalidPaths_AreRefused_WithAReason(string? path)
    {
        TransientInputPath.TryParse(path, out var segments, out var error).ShouldBeFalse();
        segments.ShouldBeEmpty();
        error.ShouldNotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("card", "card.cvv", true)]
    [InlineData("card", "card.cvv.x", true)]
    [InlineData("card", "cards.cvv", false)]
    [InlineData("card.cvv", "card", false)]
    [InlineData("card", "card", false)]
    public void IsAncestorOf_IsAStrictPathPrefix(string ancestor, string path, bool expected)
        => TransientInputPath.IsAncestorOf(ancestor, path).ShouldBe(expected);
}

/// <summary>vnext#1237: the holder never gives a value away by accident.</summary>
public class TransientInputValuesTests
{
    private static TransientInputValues Holder() =>
        new(new Dictionary<string, string> { ["password"] = "VALUE-1234", ["card.cvv"] = "987" });

    [Fact]
    public void ReadsByDeclaredPath()
    {
        var holder = Holder();
        holder.GetString("password").ShouldBe("VALUE-1234");
        holder.Has("card.cvv").ShouldBeTrue();
        holder.Has("missing").ShouldBeFalse();
        holder.GetString("missing").ShouldBeNull();
        holder.TryGetString("card.cvv", out var cvv).ShouldBeTrue();
        cvv.ShouldBe("987");
        holder.TryGetString("missing", out var none).ShouldBeFalse();
        none.ShouldBeNull();
        holder.Count.ShouldBe(2);
        holder.Paths.ShouldBe(new[] { "password", "card.cvv" }, ignoreOrder: true);
    }

    [Fact]
    public void ToString_ShowsTheCountOnly_NeverAValueOrItsLength()
    {
        var text = Holder().ToString();
        text.ShouldBe("[transient input: 2 field(s)]");
        text.ShouldNotContain("VALUE");
        text.ShouldNotContain("10"); // the value's length
    }

    [Fact]
    public void SystemTextJson_RefusesToSerializeIt_AloneOrNested()
    {
        Should.Throw<NotSupportedException>(() => JsonSerializer.Serialize(Holder()));
        Should.Throw<NotSupportedException>(() => JsonSerializer.Serialize(new { carrier = Holder() }));
        Should.Throw<NotSupportedException>(() => JsonSerializer.Deserialize<TransientInputValues>("{}"));
    }

    [Fact]
    public void Clear_DropsEveryValue()
    {
        var holder = Holder();
        holder.Clear();
        holder.Count.ShouldBe(0);
        holder.GetString("password").ShouldBeNull();
    }

    [Fact]
    public void Empty_IsEmpty_AndStaysEmpty()
    {
        TransientInputValues.Empty.Count.ShouldBe(0);
        TransientInputValues.Empty.Clear();
        TransientInputValues.Empty.GetString("password").ShouldBeNull();
    }

    [Fact]
    public void TheCallersDictionaryIsCopied()
    {
        var source = new Dictionary<string, string> { ["password"] = "x" };
        var holder = new TransientInputValues(source);
        source["password"] = "changed";
        source["other"] = "y";
        holder.GetString("password").ShouldBe("x");
        holder.Has("other").ShouldBeFalse();
    }
}
