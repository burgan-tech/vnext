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
    public void References_inside_the_domain_are_reduced_to_their_line_and_others_are_left()
    {
        var node = JsonNode.Parse("""
            {
              "task": {"key":"t","domain":"core","flow":"sys-tasks","version":"1.0.3"},
              "noDomain": {"key":"s","flow":"sys-schemas","version":"2.1.0"},
              "other": {"key":"x","domain":"partner","flow":"sys-flows","version":"1.0.0"},
              "floating": {"key":"v","domain":"core","flow":"sys-views","version":"1"},
              "notARef": {"key":"k","version":"1.0.0"},
              "list": [{"key":"f","domain":"core","flow":"sys-functions","version":"3.2.1"}]
            }
            """)!;

        RepositoryLayout.FindPinnedReferences(node, Domain)
            .ShouldBe(["sys-tasks/t@1.0.3", "sys-schemas/s@2.1.0", "sys-functions/f@3.2.1"], ignoreOrder: true);

        RepositoryLayout.NormalizeReferences(node, Domain);

        node["task"]!["version"]!.GetValue<string>().ShouldBe("1.0");
        node["noDomain"]!["version"]!.GetValue<string>().ShouldBe("2.1");
        node["other"]!["version"]!.GetValue<string>().ShouldBe("1.0.0");
        node["floating"]!["version"]!.GetValue<string>().ShouldBe("1");
        node["notARef"]!["version"]!.GetValue<string>().ShouldBe("1.0.0");
        node["list"]![0]!["version"]!.GetValue<string>().ShouldBe("3.2");
        RepositoryLayout.FindPinnedReferences(node, Domain).ShouldBeEmpty();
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
}
