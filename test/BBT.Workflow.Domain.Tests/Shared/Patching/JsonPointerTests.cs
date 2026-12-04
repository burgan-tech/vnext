using System.Linq;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Shared.Patching;

/// <summary>RFC 6901: how a <c>path</c> is read into segments, and which segments name an array position.</summary>
public sealed class JsonPointerTests
{
    [Theory]
    [InlineData("/documents", new[] { "documents" })]
    [InlineData("/documents/0/name", new[] { "documents", "0", "name" })]
    [InlineData("/a~1b", new[] { "a/b" })]
    [InlineData("/m~0n", new[] { "m~n" })]
    [InlineData("/~01", new[] { "~1" })]
    [InlineData("/~10", new[] { "/0" })]
    [InlineData("/", new[] { "" })]
    [InlineData("/a//b", new[] { "a", "", "b" })]
    [InlineData("/ ", new[] { " " })]
    public void AValidPointer_IsReadIntoUnescapedSegments(string text, string[] expected)
    {
        var (pointer, error) = JsonPointer.Parse(text, JsonPatchLimits.Default);

        error.ShouldBeNull();
        pointer!.Text.ShouldBe(text);
        pointer.Segments.ToArray().ShouldBe(expected);
        pointer.IsRoot.ShouldBeFalse();
    }

    [Fact]
    public void TheEmptyPointer_IsTheWholeDocument()
    {
        var (pointer, error) = JsonPointer.Parse("", JsonPatchLimits.Default);

        error.ShouldBeNull();
        pointer!.IsRoot.ShouldBeTrue();
        pointer.Segments.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("documents")]
    [InlineData("#/documents")]
    [InlineData("/a~")]
    [InlineData("/a~2")]
    [InlineData("/a~b")]
    public void AMalformedPointer_IsRefused(string text)
        => JsonPointer.Parse(text, JsonPatchLimits.Default).Error.ShouldBe(JsonPatchErrorCode.InvalidPointer);

    [Fact]
    public void APointerLongerThanTheLimit_IsRefused()
    {
        var limits = new JsonPatchLimits(MaxPointerBytes: 8);

        JsonPointer.Parse("/abcdefg", limits).Error.ShouldBeNull();
        JsonPointer.Parse("/abcdefgh", limits).Error.ShouldBe(JsonPatchErrorCode.PointerTooLong);
        // Measured in UTF-8 bytes, not characters: "/abcdefğ" is 8 characters but 9 bytes ("ğ" is two).
        JsonPointer.Parse("/abcdefğ", limits).Error.ShouldBe(JsonPatchErrorCode.PointerTooLong);
    }

    [Fact]
    public void APointerDeeperThanTheLimit_IsRefused()
    {
        var limits = new JsonPatchLimits(MaxPointerSegments: 3);

        JsonPointer.Parse("/a/b/c", limits).Error.ShouldBeNull();
        JsonPointer.Parse("/a/b/c/d", limits).Error.ShouldBe(JsonPatchErrorCode.PointerTooDeep);
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("7", 7)]
    [InlineData("10", 10)]
    [InlineData("2147483647", int.MaxValue)]
    public void AnArrayPosition_HasNoLeadingZeroAndNoSign(string segment, int expected)
    {
        JsonPointer.TryGetArrayIndex(segment, out var index).ShouldBeTrue();
        index.ShouldBe(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-")]
    [InlineData("01")]
    [InlineData("00")]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData("1a")]
    [InlineData(" 1")]
    [InlineData("1.0")]
    [InlineData("2147483648")]
    public void AnythingElse_IsNotAnArrayPosition(string segment)
        => JsonPointer.TryGetArrayIndex(segment, out _).ShouldBeFalse();
}
