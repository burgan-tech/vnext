using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Shared.Patching;

/// <summary>
/// The vendored json-patch-tests suite (Conformance/README.md) run against the engine: every enabled record, by its
/// position in the file. Records using <c>test</c>, <c>move</c> or <c>copy</c>, or targeting the whole document, are
/// asserted refused — the two places this platform narrows RFC 6902 on purpose.
/// </summary>
public sealed class JsonPatchConformanceTests
{
    private static readonly string[] Files = ["tests.json", "spec_tests.json"];
    private static readonly HashSet<string> Unsupported = ["test", "move", "copy"];

    public static IEnumerable<object[]> Records()
        => from file in Files
           let records = Load(file)
           from index in Enumerable.Range(0, records.Count)
           let record = records[index]!.AsObject()
           where record.ContainsKey("patch") && record["disabled"]?.GetValue<bool>() != true
           select new object[] { file, index };

    [Fact]
    public void TheSuite_IsLoaded()
    {
        // 95 + 17 records upstream, 4 of them disabled: a smaller count means the files were not embedded.
        Records().Count().ShouldBe(108);
    }

    [Theory]
    [MemberData(nameof(Records))]
    public void Record(string file, int index)
    {
        var record = Load(file)[index]!.AsObject();
        var comment = record["comment"]?.GetValue<string>() ?? "(no comment)";
        var doc = record["doc"]!.DeepClone();
        var patchJson = record["patch"]!.ToJsonString();

        var parsed = JsonPatchDocument.Parse(JsonDocument.Parse(patchJson).RootElement);

        if (UsesUnsupportedOperation(record) || TargetsTheWholeDocument(record))
        {
            parsed.IsSuccess.ShouldBeFalse($"{file}#{index} '{comment}' must be refused by this platform");
            return;
        }

        if (record.ContainsKey("error"))
        {
            var refused = !parsed.IsSuccess || !JsonPatchApplier.Apply(Document(doc), parsed.Value!).IsSuccess;
            refused.ShouldBeTrue($"{file}#{index} '{comment}' expects an error: {record["error"]}");
            return;
        }

        parsed.IsSuccess.ShouldBeTrue($"{file}#{index} '{comment}': {parsed.Error}");
        var applied = JsonPatchApplier.Apply(Document(doc), parsed.Value!);
        applied.IsSuccess.ShouldBeTrue($"{file}#{index} '{comment}': {applied.Error}");

        if (record.TryGetPropertyValue("expected", out var expected))
        {
            JsonNode.DeepEquals(applied.Value, expected).ShouldBeTrue(
                $"{file}#{index} '{comment}': got {applied.Value?.ToJsonString()}, expected {expected?.ToJsonString()}");
        }
    }

    /// <summary>A fresh copy per apply: every upstream document is an object or an array.</summary>
    private static JsonNode Document(JsonNode doc) => doc.DeepClone();

    private static bool UsesUnsupportedOperation(JsonObject record)
        => record["patch"] is JsonArray patch
           && patch.OfType<JsonObject>().Any(op =>
               op["op"] is JsonValue value && value.TryGetValue<string>(out var name) && Unsupported.Contains(name));

    private static bool TargetsTheWholeDocument(JsonObject record)
        => record["patch"] is JsonArray patch
           && patch.OfType<JsonObject>().Any(op =>
               op["path"] is JsonValue value && value.TryGetValue<string>(out var path) && path.Length == 0);

    private static JsonArray Load(string file)
    {
        using var stream = typeof(JsonPatchConformanceTests).Assembly
            .GetManifestResourceStream($"JsonPatchConformance.{file}")
            ?? throw new FileNotFoundException($"Embedded resource JsonPatchConformance.{file} is missing.");
        return JsonNode.Parse(stream)!.AsArray();
    }
}
