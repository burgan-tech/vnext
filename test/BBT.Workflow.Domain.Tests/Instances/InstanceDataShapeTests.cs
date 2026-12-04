using System;
using System.Collections;
using System.Collections.Generic;
using System.Dynamic;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Instances;

/// <summary>
/// The one decision every write path shares (intake, retry, task output, mapping output, the write funnel): a value that
/// is an array, a string, a number or a boolean cannot be merged into instance data; an object or no value can.
/// </summary>
public sealed class InstanceDataShapeTests
{
    [Theory]
    [InlineData(JsonValueKind.Array, JsonValueKind.Array)]
    [InlineData(JsonValueKind.String, JsonValueKind.String)]
    [InlineData(JsonValueKind.Number, JsonValueKind.Number)]
    [InlineData(JsonValueKind.True, JsonValueKind.True)]
    [InlineData(JsonValueKind.False, JsonValueKind.False)]
    [InlineData(JsonValueKind.Object, null)]
    [InlineData(JsonValueKind.Null, null)]
    [InlineData(JsonValueKind.Undefined, null)]
    public void NonObjectKind_NamesOnlyTheKindsThatCannotBeMerged(JsonValueKind kind, JsonValueKind? expected)
        => InstanceDataShape.NonObjectKind(kind).ShouldBe(expected);

    [Theory]
    [InlineData("[1, 2, 3]", JsonValueKind.Array)]
    [InlineData("\"text\"", JsonValueKind.String)]
    [InlineData("42", JsonValueKind.Number)]
    [InlineData("false", JsonValueKind.False)]
    [InlineData("""{ "name": "Ali" }""", null)]
    [InlineData("null", null)]
    public void NonObjectKind_OfAParsedBody(string json, JsonValueKind? expected)
        => InstanceDataShape.NonObjectKind(JsonDocument.Parse(json).RootElement).ShouldBe(expected);

    [Fact]
    public void NonObjectKind_OfAnAbsentBody_IsNull()
        => InstanceDataShape.NonObjectKind((JsonElement?)null).ShouldBeNull();

    // Keyed by name so every theory row is serializable (and shown) by the test runner.
    private static readonly Dictionary<string, Func<object?>> Values = new()
    {
        ["null"] = () => null,
        ["list"] = () => new List<int> { 1, 2 },
        ["array"] = () => new[] { "a" },
        ["hash-set"] = () => new HashSet<string> { "a" },
        ["non-generic-enumerable"] = () => new ArrayList { 1 },
        ["json-element-array"] = () => JsonDocument.Parse("[1]").RootElement.Clone(),
        ["json-node-array"] = () => new JsonArray(1),
        ["json-node-value"] = () => JsonValue.Create("text"),
        ["string"] = () => "text",
        ["guid"] = () => Guid.Empty,
        ["date"] = () => new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        ["int"] = () => 42,
        ["long"] = () => 42L,
        ["double"] = () => 1.5d,
        ["decimal"] = () => 1.5m,
        ["bool"] = () => true,
        ["anonymous"] = () => new { a = 1 },
        ["record"] = () => new Sample("x"),
        ["dictionary"] = () => new Dictionary<string, object?> { ["a"] = 1 },
        ["non-generic-dictionary"] = () => new Hashtable { ["a"] = 1 },
        ["expando"] = () => new ExpandoObject(),
        ["json-element-object"] = () => JsonDocument.Parse("""{"a":1}""").RootElement.Clone(),
        ["json-element-null"] = () => JsonDocument.Parse("null").RootElement.Clone(),
        ["json-node-object"] = () => new JsonObject(),
    };

    [Theory]
    [InlineData("list", JsonValueKind.Array)]
    [InlineData("array", JsonValueKind.Array)]
    [InlineData("hash-set", JsonValueKind.Array)]
    [InlineData("non-generic-enumerable", JsonValueKind.Array)]
    [InlineData("json-element-array", JsonValueKind.Array)]
    [InlineData("json-node-array", JsonValueKind.Array)]
    [InlineData("json-node-value", JsonValueKind.String)]
    [InlineData("string", JsonValueKind.String)]
    [InlineData("guid", JsonValueKind.String)]
    [InlineData("date", JsonValueKind.String)]
    [InlineData("int", JsonValueKind.Number)]
    [InlineData("long", JsonValueKind.Number)]
    [InlineData("double", JsonValueKind.Number)]
    [InlineData("decimal", JsonValueKind.Number)]
    [InlineData("bool", JsonValueKind.True)]
    public void NonObjectKindOf_AnInMemoryValue_IsTheKindItIsWrittenAs(string value, JsonValueKind expected)
        => InstanceDataShape.NonObjectKindOf(Values[value]()).ShouldBe(expected);

    [Theory]
    [InlineData("null")]
    [InlineData("anonymous")]
    [InlineData("record")]
    [InlineData("dictionary")]
    [InlineData("non-generic-dictionary")]
    [InlineData("expando")]
    [InlineData("json-element-object")]
    [InlineData("json-element-null")]
    [InlineData("json-node-object")]
    public void NonObjectKindOf_AnObjectOrNoValue_IsNull(string value)
        => InstanceDataShape.NonObjectKindOf(Values[value]()).ShouldBeNull();

    [Theory]
    [InlineData(null, true)]
    [InlineData("null", true)]
    [InlineData("{}", true)]
    [InlineData("""{ "a": null }""", false)] // a member, even a null one, is data
    [InlineData("[]", false)] // an empty array is an empty JSON Patch, not "no body"
    [InlineData("\"\"", false)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    public void IsEmpty_IsTrueOnlyForNoValueOrAnObjectWithoutMembers(string? json, bool expected)
        => InstanceDataShape.IsEmpty(json is null ? null : JsonSerializer.Deserialize<JsonElement>(json)).ShouldBe(expected);

    [Fact]
    public void IsEmpty_AnUndefinedElement_IsEmpty()
        => InstanceDataShape.IsEmpty(default(JsonElement)).ShouldBeTrue();

    private sealed record Sample(string Name);
}
