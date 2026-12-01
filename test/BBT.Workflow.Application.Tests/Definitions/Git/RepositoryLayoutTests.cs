using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using BBT.Workflow.Definitions.Git;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Definitions.Git;

/// <summary>
/// Pins how a loaded component becomes a repository file and back: the version is the line, a reference
/// inside the domain names its line, and equality of bodies ignores formatting.
/// </summary>
public sealed class RepositoryLayoutTests
{
    private const string Domain = "core";

    private static LoadedComponent Component(string flow, string key, string version, string attributes) =>
        new(flow, key, version, "1.0.0", ["a"], attributes, [version]);

    [Fact]
    public void A_rendered_file_names_the_line_and_round_trips()
    {
        var bytes = RepositoryLayout.RenderFile(Domain, Component("sys-tasks", "send-sms", "1.4.12", """{"type":"6","config":{"url":"x"}}"""));

        var (parsed, error) = RepositoryLayout.ParseFile("Tasks/send-sms/send-sms.json", bytes);

        error.ShouldBeNull();
        parsed.ShouldNotBeNull();
        parsed!.Key.ShouldBe("send-sms");
        parsed.Flow.ShouldBe("sys-tasks");
        parsed.Domain.ShouldBe(Domain);
        parsed.Line.ShouldBe("1.4");
        parsed.Identity.ShouldBe("sys-tasks/send-sms@1");
        parsed.Tags.ShouldBe(["a"]);
        Encoding.UTF8.GetString(bytes).ShouldContain("\"version\": \"1.4\"");
        // Only "version" is a line; the sys-* flow's version is kept as stored.
        Encoding.UTF8.GetString(bytes).ShouldContain("\"flowVersion\": \"1.0.0\"");
        parsed.FlowVersion.ShouldBe("1.0.0");
        // The discriminator must stay the first member: the runtime reads tasks polymorphically.
        parsed.Attributes.AsObject().First().Key.ShouldBe("type");
    }

    [Theory]
    [InlineData("1.0", "1.0")]
    [InlineData("1.0.7", "1.0")]   // an authored patch is dropped
    [InlineData("2.3.0-rc.1", "2.3")]
    public void An_authored_version_is_read_as_its_line(string authored, string line)
    {
        var json = "{\"key\":\"k\",\"version\":\"" + authored + "\",\"domain\":\"core\",\"flow\":\"sys-views\",\"attributes\":{}}";

        RepositoryLayout.ParseFile("Views/k/k.json", Encoding.UTF8.GetBytes(json)).Component!.Line.ShouldBe(line);
    }

    [Theory]
    [InlineData("""{"key":"k","version":"1","domain":"core","flow":"sys-views","attributes":{}}""", "MAJOR.MINOR")]
    [InlineData("""{"key":"k","version":"latest","domain":"core","flow":"sys-views","attributes":{}}""", "MAJOR.MINOR")]
    [InlineData("""{"key":"","version":"1.0","domain":"core","flow":"sys-views","attributes":{}}""", "key")]
    [InlineData("""{"key":"k","version":"1.0","flow":"sys-views","attributes":{}}""", "domain")]
    [InlineData("""{"key":"k","version":"1.0","domain":"core","flow":"sys-views","attributes":[]}""", "attributes")]
    [InlineData("""{"key":"k","version":"1.0",""", "not valid JSON")]
    public void A_malformed_component_file_is_reported(string json, string expected)
    {
        var (component, error) = RepositoryLayout.ParseFile("Views/k/k.json", Encoding.UTF8.GetBytes(json));

        component.ShouldBeNull();
        error.ShouldNotBeNull();
        error!.ShouldContain(expected);
    }

    [Theory]
    [InlineData("""{"name":"not-a-component"}""")]
    [InlineData("""{"key":"k","flow":"something-else","attributes":{}}""")]
    [InlineData("""[1,2,3]""")]
    public void Json_that_is_not_a_component_document_is_ignored(string json)
    {
        var (component, error) = RepositoryLayout.ParseFile("docs/x.json", Encoding.UTF8.GetBytes(json));

        component.ShouldBeNull();
        error.ShouldBeNull();
    }

    [Theory]
    [InlineData("Tasks/a/a.json", true)]
    [InlineData("Workflows/.meta/a.diagram.json", false)]
    [InlineData("Workflows/a/a.diagram.json", false)]
    [InlineData("vnext.config.json", false)]
    [InlineData("package.json", false)]
    [InlineData("Workflows/a/src/Mapping.csx", false)]
    public void Only_component_json_files_are_candidates(string path, bool expected)
    {
        RepositoryLayout.IsCandidate(path).ShouldBe(expected);
    }

    [Fact]
    public void A_rendered_file_keeps_references_as_stored()
    {
        var stored = """{"task":{"key":"t","domain":"core","flow":"sys-tasks","version":"1.0.3"},"view":{"key":"v","flow":"sys-views","version":"1.0"}}""";

        var text = Encoding.UTF8.GetString(RepositoryLayout.RenderFile(Domain, Component("sys-flows", "w", "1.0.0", stored)));

        text.ShouldContain("\"version\": \"1.0.3\"");   // a pin stays a pin
        text.ShouldContain("\"version\": \"1.0\"");     // a line stays a line
    }

    [Fact]
    public void A_pin_moves_to_the_new_patch_of_its_line_and_nothing_else_does()
    {
        var node = JsonNode.Parse("""
            {
              "pinned": {"key":"t","domain":"core","flow":"sys-tasks","version":"1.0.0"},
              "noDomain": {"key":"t","flow":"sys-tasks","version":"1.0.0"},
              "line": {"key":"t","domain":"core","flow":"sys-tasks","version":"1.0"},
              "major": {"key":"t","domain":"core","flow":"sys-tasks","version":"1"},
              "otherLine": {"key":"t","domain":"core","flow":"sys-tasks","version":"1.1.0"},
              "otherKey": {"key":"u","domain":"core","flow":"sys-tasks","version":"1.0.0"},
              "otherDomain": {"key":"t","domain":"partner","flow":"sys-tasks","version":"1.0.0"},
              "already": {"key":"t","domain":"core","flow":"sys-tasks","version":"1.0.1"},
              "list": [{"key":"s","domain":"core","flow":"sys-schemas","version":"2.3.4"}]
            }
            """)!;
        var published = new Dictionary<(string, string, string), string>
        {
            [("sys-tasks", "t", "1.0")] = "1.0.1",
            [("sys-schemas", "s", "2.3")] = "2.3.5"
        };

        var moved = RepositoryLayout.BumpPinnedReferences(node, Domain, published);

        moved.ShouldBe(["sys-tasks/t: 1.0.0 → 1.0.1", "sys-schemas/s: 2.3.4 → 2.3.5"]);
        node["pinned"]!["version"]!.GetValue<string>().ShouldBe("1.0.1");
        node["noDomain"]!["version"]!.GetValue<string>().ShouldBe("1.0.1");
        node["line"]!["version"]!.GetValue<string>().ShouldBe("1.0");
        node["major"]!["version"]!.GetValue<string>().ShouldBe("1");
        node["otherLine"]!["version"]!.GetValue<string>().ShouldBe("1.1.0");
        node["otherKey"]!["version"]!.GetValue<string>().ShouldBe("1.0.0");
        node["otherDomain"]!["version"]!.GetValue<string>().ShouldBe("1.0.0");
        node["already"]!["version"]!.GetValue<string>().ShouldBe("1.0.1");
        node["list"]![0]!["version"]!.GetValue<string>().ShouldBe("2.3.5");

        RepositoryLayout.BumpPinnedReferences(node, Domain, published).ShouldBeEmpty();
    }

    [Fact]
    public void A_tag_change_changes_the_component_hash_and_tag_order_does_not()
    {
        var body = JsonNode.Parse("""{"type":"7"}""");

        RepositoryLayout.HashOf(body, ["a", "b"]).ShouldBe(RepositoryLayout.HashOf(body, ["b", "a", "a"]));
        RepositoryLayout.HashOf(body, ["a", "b"]).ShouldNotBe(RepositoryLayout.HashOf(body, ["a", "b", "c"]));
        RepositoryLayout.HashOf(body, ["a", "b"]).ShouldNotBe(RepositoryLayout.HashOf(body, ["a"]));
        RepositoryLayout.HashOf(body, ["a"]).ShouldNotBe(RepositoryLayout.HashOf(JsonNode.Parse("""{"type":"8"}"""), ["a"]));

        RepositoryLayout.DescribeTagChanges(["a", "b"], ["b", "c"])
            .ShouldBe(["tags: \"c\" added", "tags: \"a\" removed"]);
        RepositoryLayout.DescribeTagChanges(["a", "b"], ["b", "a"]).ShouldBeEmpty();
    }

    [Fact]
    public void The_hash_ignores_formatting_and_member_order_but_not_values_or_array_order()
    {
        var a = JsonNode.Parse("""{"x":1,"y":{"b":[1,2],"a":"ş"}}""");
        var reordered = JsonNode.Parse("""
            { "y": { "a": "ş", "b": [1, 2] },
              "x": 1 }
            """);
        var changed = JsonNode.Parse("""{"x":2,"y":{"b":[1,2],"a":"ş"}}""");
        var swapped = JsonNode.Parse("""{"x":1,"y":{"b":[2,1],"a":"ş"}}""");

        RepositoryLayout.Hash(a).ShouldBe(RepositoryLayout.Hash(reordered));
        RepositoryLayout.Hash(a).ShouldNotBe(RepositoryLayout.Hash(changed));
        RepositoryLayout.Hash(a).ShouldNotBe(RepositoryLayout.Hash(swapped));
    }

    [Fact]
    public void Changes_are_described_by_path_and_capped()
    {
        var before = JsonNode.Parse("""{"content":{"title":"Para transferi"},"gone":1,"list":[1,2]}""");
        var after = JsonNode.Parse("""{"content":{"title":"Para transferi (EFT)"},"added":true,"list":[1,3]}""");

        RepositoryLayout.DescribeChanges(before, after).ShouldBe(
        [
            "attributes.added: added",
            "attributes.content.title: \"Para transferi\" → \"Para transferi (EFT)\"",
            "attributes.gone: removed",
            "attributes.list[1]: 2 → 3"
        ]);

        var many = new JsonObject();
        for (var i = 0; i < 12; i++) many[$"k{i:00}"] = i;
        var capped = RepositoryLayout.DescribeChanges(new JsonObject(), many, limit: 3);
        capped.Count.ShouldBe(4);
        capped[^1].ShouldBe("... and 9 more");
    }

    [Fact]
    public void A_key_with_one_major_gets_one_folder_and_several_majors_get_a_folder_each()
    {
        var files = RepositoryLayout.BuildFiles(Domain, new List<LoadedComponent>
        {
            Component("sys-flows", "hesap-acilis", "1.0.3", "{}"),
            Component("sys-flows", "hesap-acilis", "2.0.2", "{}"),
            Component("sys-flows", "para-transfer", "1.2.3", "{}"),
            Component("sys-schemas", "musteri", "2.1.1", "{}")
        });

        files.Keys.ShouldBe(
        [
            "Schemas/musteri/musteri.json",
            "Workflows/hesap-acilis/v1/hesap-acilis.json",
            "Workflows/hesap-acilis/v2/hesap-acilis.json",
            "Workflows/para-transfer/para-transfer.json"
        ]);
    }

    // ── scripts ──────────────────────────────────────────────────────────────

    private static string B64(string text) => System.Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void Scripts_are_written_out_as_csx_files_and_read_back_into_the_same_body()
    {
        var stored = $$"""
            {
              "type": "7",
              "onEntry": { "mapping": { "location": "./src/EntryMapping.csx", "code": "{{B64("// entry\nreturn 1;")}}" } },
              "rule": { "location": "./src/Rule.csx", "encoding": "NAT", "code": "return true; // ş" },
              "shared": [
                { "location": "./src/EntryMapping.csx", "code": "{{B64("// entry\nreturn 1;")}}" }
              ]
            }
            """;
        var component = Component("sys-flows", "transfer", "1.0.2", stored);

        var files = RepositoryLayout.RenderFiles(Domain, component, "Workflows/transfer/transfer.json");

        files.Select(f => f.Path).ShouldBe(
        [
            "Workflows/transfer/transfer.json",
            "Workflows/transfer/src/EntryMapping.csx",
            "Workflows/transfer/src/Rule.csx"
        ]);
        Encoding.UTF8.GetString(files[1].Content).ShouldBe("// entry\nreturn 1;");
        Encoding.UTF8.GetString(files[2].Content).ShouldBe("return true; // ş");
        Encoding.UTF8.GetString(files[0].Content).ShouldNotContain("\"code\"");

        var onDisk = files.ToDictionary(f => f.Path, f => f.Content);
        var (parsed, error) = RepositoryLayout.ParseFile(files[0].Path, files[0].Content, onDisk.GetValueOrDefault);

        error.ShouldBeNull();
        var expected = JsonNode.Parse(stored);
        RepositoryLayout.Hash(parsed!.Attributes).ShouldBe(RepositoryLayout.Hash(expected));
    }

    [Fact]
    public void An_edited_script_file_changes_the_body_that_is_published()
    {
        var component = Component("sys-tasks", "t", "1.0.0",
            """{"type":"7","config":{"script":{"location":"./src/T.csx","code":"CODE"}}}""".Replace("CODE", B64("return 1;")));
        var files = RepositoryLayout.RenderFiles(Domain, component, "Tasks/t/t.json").ToDictionary(f => f.Path, f => f.Content);
        var before = RepositoryLayout.ParseFile("Tasks/t/t.json", files["Tasks/t/t.json"], files.GetValueOrDefault).Component!;

        files["Tasks/t/src/T.csx"] = Encoding.UTF8.GetBytes("return 2;");
        var after = RepositoryLayout.ParseFile("Tasks/t/t.json", files["Tasks/t/t.json"], files.GetValueOrDefault).Component!;

        RepositoryLayout.Hash(after.Attributes).ShouldNotBe(RepositoryLayout.Hash(before.Attributes));
        after.Attributes["config"]!["script"]!["code"]!.GetValue<string>().ShouldBe(B64("return 2;"));
    }

    [Fact]
    public void A_changed_script_is_described_by_its_file_not_by_its_encoded_source()
    {
        var before = JsonNode.Parse("""{"mapping":{"location":"./src/M.csx","code":"CODE"}}""".Replace("CODE", B64("return 1;")));
        var after = JsonNode.Parse("""{"mapping":{"location":"./src/M.csx","code":"CODE"}}""".Replace("CODE", B64("return 2;")));

        RepositoryLayout.DescribeChanges(before, after).ShouldBe(["attributes.mapping: script ./src/M.csx changed"]);
    }

    [Fact]
    public void A_script_file_that_is_missing_is_reported()
    {
        var json = """{"key":"t","version":"1.0","domain":"core","flow":"sys-tasks","attributes":{"script":{"location":"./src/Gone.csx"}}}""";

        var (component, error) = RepositoryLayout.ParseFile("Tasks/t/t.json", Encoding.UTF8.GetBytes(json), _ => null);

        component.ShouldBeNull();
        error.ShouldBe("script file not found: Tasks/t/src/Gone.csx");
    }

    [Fact]
    public void Scripts_that_cannot_leave_the_document_safely_stay_embedded()
    {
        var stored = $$"""
            {
              "ref": { "location": "./src/Ref.csx", "encoding": "REF", "code": { "key": "helper", "flow": "sys-mappings", "version": "1.0.0" } },
              "url": { "location": "./src/Url.csx", "encoding": "base64url", "code": "cmV0dXJuIDE7" },
              "outside": { "location": "../other/Up.csx", "code": "{{B64("x")}}" },
              "broken": { "location": "./src/Broken.csx", "code": "not base64!" },
              "a": { "location": "./src/Same.csx", "code": "{{B64("one")}}" },
              "b": { "location": "./src/Same.csx", "code": "{{B64("two")}}" }
            }
            """;
        var node = JsonNode.Parse(stored)!;

        RepositoryLayout.ExtractScripts(node, "Tasks/t").ShouldBeEmpty();

        RepositoryLayout.Hash(node).ShouldBe(RepositoryLayout.Hash(JsonNode.Parse(stored)));
    }

    [Fact]
    public void A_document_that_keeps_its_code_inline_is_left_alone()
    {
        var json = """{"key":"t","version":"1.0","domain":"core","flow":"sys-tasks","attributes":{"script":{"location":"./src/T.csx","code":"CODE"}}}"""
            .Replace("CODE", B64("inline"));

        var (component, error) = RepositoryLayout.ParseFile("Tasks/t/t.json", Encoding.UTF8.GetBytes(json), _ => null);

        error.ShouldBeNull();
        component!.Attributes["script"]!["code"]!.GetValue<string>().ShouldBe(B64("inline"));
    }
}
