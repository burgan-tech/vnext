using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using BBT.Workflow.Instances;
using BBT.Workflow.Runtime;

namespace BBT.Workflow.Definitions.Git;

/// <summary>A component file read from a commit.</summary>
/// <param name="Path">Path of the file in the repository.</param>
/// <param name="Flow">The <c>sys-*</c> flow.</param>
/// <param name="Key">Component key.</param>
/// <param name="Domain">The domain the file names.</param>
/// <param name="Line">The authored version line (<c>MAJOR.MINOR</c>); an authored patch is dropped.</param>
/// <param name="FlowVersion">Version of the <c>sys-*</c> flow.</param>
/// <param name="Tags">Tags of the component.</param>
/// <param name="Attributes">The component body.</param>
public sealed record RepositoryComponent(
    string Path,
    string Flow,
    string Key,
    string Domain,
    string Line,
    string FlowVersion,
    IReadOnlyList<string> Tags,
    JsonNode Attributes)
{
    /// <summary>Major of <see cref="Line"/>; with flow and key it identifies the file's component.</summary>
    public string Major => Line.Split('.')[0];

    /// <summary>Identity of the component line a file edits: flow, key and major.</summary>
    public string Identity => RepositoryLayout.IdentityOf(Flow, Key, Major);
}

/// <summary>
/// How loaded components become repository files and back. Pure: no git, no database.
/// </summary>
/// <remarks>
/// A file is the publish document of a component — <c>key</c>, <c>version</c>, <c>domain</c>, <c>flow</c>,
/// <c>flowVersion</c>, <c>tags</c>, <c>attributes</c> — with two differences from what the runtime stores:
/// <c>version</c> is the line (<c>MAJOR.MINOR</c>, the runtime assigns the patch on push), and a reference
/// to another component of the same domain names its line too, so it follows new patches.
/// </remarks>
public static class RepositoryLayout
{
    private static readonly Dictionary<string, (string Folder, string Type)> Types = new(StringComparer.Ordinal)
    {
        [RuntimeSysSchemaInfo.Flows] = ("Workflows", "workflow"),
        [RuntimeSysSchemaInfo.Tasks] = ("Tasks", "task"),
        [RuntimeSysSchemaInfo.Views] = ("Views", "view"),
        [RuntimeSysSchemaInfo.Functions] = ("Functions", "function"),
        [RuntimeSysSchemaInfo.Extensions] = ("Extensions", "extension"),
        [RuntimeSysSchemaInfo.Schemas] = ("Schemas", "schema"),
        [RuntimeSysSchemaInfo.Mappings] = ("Mappings", "mapping"),
        [RuntimeSysSchemaInfo.Agents] = ("Agents", "agent")
    };

    private static readonly JsonSerializerOptions FileOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Whether <paramref name="flow"/> is a component type a repository holds.</summary>
    public static bool IsComponentFlow(string? flow) => flow is not null && Types.ContainsKey(flow);

    /// <summary>The type token of a component flow (<c>workflow</c>, <c>task</c>, ...).</summary>
    public static string TypeOf(string flow) => Types[flow].Type;

    /// <summary>Identity of a component line: flow, key and major.</summary>
    public static string IdentityOf(string flow, string key, string major) => $"{flow}/{key}@{major}";

    /// <summary>
    /// The files of a repository generated from the loaded components: one per component and major.
    /// A key with one major lives at <c>Type/key/key.json</c>, one with several at <c>Type/key/vN/key.json</c>.
    /// </summary>
    public static IReadOnlyDictionary<string, byte[]> BuildFiles(string domain, IReadOnlyList<LoadedComponent> components)
    {
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (path, component) in PlaceFiles(components))
            files[path] = RenderFile(domain, component);
        return files;
    }

    /// <summary>Decides the repository path of every loaded component (see <see cref="BuildFiles"/>).</summary>
    public static IReadOnlyDictionary<string, LoadedComponent> PlaceFiles(IReadOnlyList<LoadedComponent> components)
    {
        var placed = new SortedDictionary<string, LoadedComponent>(StringComparer.Ordinal);
        foreach (var group in components.GroupBy(c => (c.Flow, c.Key)))
        {
            var several = group.Count() > 1;
            foreach (var component in group)
            {
                var folder = Types[component.Flow].Folder;
                var path = several
                    ? $"{folder}/{component.Key}/v{InstanceDataVersionComparer.GetMajor(component.Version)}/{component.Key}.json"
                    : $"{folder}/{component.Key}/{component.Key}.json";
                placed[path] = component;
            }
        }

        return placed;
    }

    /// <summary>Renders the repository file of a loaded component.</summary>
    public static byte[] RenderFile(string domain, LoadedComponent component)
    {
        var attributes = JsonNode.Parse(component.AttributesJson) ?? new JsonObject();
        NormalizeReferences(attributes, domain);

        var file = new JsonObject
        {
            ["key"] = component.Key,
            ["version"] = InstanceDataVersionComparer.GetMajorMinor(component.Version) ?? component.Version,
            ["domain"] = domain,
            ["flow"] = component.Flow,
            ["flowVersion"] = component.FlowVersion,
            ["tags"] = new JsonArray(component.Tags.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray()),
            ["attributes"] = attributes
        };
        return Encoding.UTF8.GetBytes(file.ToJsonString(FileOptions) + "\n");
    }

    /// <summary>
    /// Whether <paramref name="path"/> can be a component file: a <c>.json</c> file that is not editor
    /// metadata or package configuration. Whether it IS one is decided by its content.
    /// </summary>
    public static bool IsCandidate(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        return name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
               && !name.EndsWith(".diagram.json", StringComparison.OrdinalIgnoreCase)
               && !name.StartsWith("package", StringComparison.OrdinalIgnoreCase)
               && !name.Contains("config", StringComparison.OrdinalIgnoreCase)
               && !path.Split('/').Contains(".meta");
    }

    /// <summary>
    /// Reads a component file.
    /// </summary>
    /// <returns>
    /// The component; or null with no error when the JSON is not a component document at all (no
    /// <c>key</c>/<c>flow</c>/<c>attributes</c>); or null with an error when it is one but is malformed.
    /// </returns>
    public static (RepositoryComponent? Component, string? Error) ParseFile(string path, ReadOnlySpan<byte> content)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(content);
        }
        catch (JsonException ex)
        {
            return (null, $"not valid JSON ({ex.Message})");
        }

        if (root is not JsonObject file
            || !TryString(file, "flow", out var flow) || !IsComponentFlow(flow)
            || !file.ContainsKey("key") || !file.ContainsKey("attributes"))
        {
            return (null, null);
        }

        if (!TryString(file, "key", out var key) || key.Length == 0)
            return (null, "\"key\" must be a non-empty string");
        if (!TryString(file, "domain", out var domain) || domain.Length == 0)
            return (null, "\"domain\" must be a non-empty string");
        if (!TryString(file, "version", out var version))
            return (null, "\"version\" must be a string");

        var line = InstanceDataVersionComparer.IsPartialVersion(version)
            ? version
            : InstanceDataVersionComparer.IsExactVersion(version)
                ? InstanceDataVersionComparer.GetMajorMinor(version)
                : null;
        if (line is null)
            return (null, $"\"version\" must be MAJOR.MINOR (for example 1.0); found \"{version}\"");

        if (file["attributes"] is not JsonObject attributes)
            return (null, "\"attributes\" must be an object");

        var flowVersion = TryString(file, "flowVersion", out var declared) && declared.Length > 0 ? declared : "1.0.0";
        var tags = file["tags"] is JsonArray array
            ? array.Where(t => t is JsonValue v && v.TryGetValue<string>(out _)).Select(t => t!.GetValue<string>()).ToList()
            : [];

        return (new RepositoryComponent(path, flow, key, domain, line, flowVersion, tags, attributes), null);
    }

    /// <summary>
    /// Rewrites every reference to a component of <paramref name="domain"/> that pins an exact version so
    /// that it names the line instead (<c>1.0.3</c> → <c>1.0</c>).
    /// </summary>
    public static void NormalizeReferences(JsonNode? node, string domain)
    {
        foreach (var reference in References(node, domain))
        {
            var version = reference["version"]!.GetValue<string>();
            if (InstanceDataVersionComparer.IsExactVersion(version))
                reference["version"] = InstanceDataVersionComparer.GetMajorMinor(version);
        }
    }

    /// <summary>
    /// The references to a component of <paramref name="domain"/> that pin an exact version, as
    /// <c>flow/key@version</c>. A pushed file must have none: a pinned reference would not follow the
    /// patch the runtime assigns.
    /// </summary>
    public static IReadOnlyList<string> FindPinnedReferences(JsonNode? node, string domain) =>
        References(node, domain)
            .Where(r => InstanceDataVersionComparer.IsExactVersion(r["version"]!.GetValue<string>()))
            .Select(r => $"{r["flow"]!.GetValue<string>()}/{r["key"]!.GetValue<string>()}@{r["version"]!.GetValue<string>()}")
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>SHA-256 (hex) of <paramref name="node"/> in canonical form: sorted keys, no whitespace.</summary>
    public static string Hash(JsonNode? node)
    {
        var builder = new StringBuilder();
        WriteCanonical(node, builder);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    /// <summary>
    /// Describes what differs between two bodies as <c>path: old → new</c> lines, at most
    /// <paramref name="limit"/> of them followed by a count of the rest.
    /// </summary>
    public static List<string> DescribeChanges(JsonNode? before, JsonNode? after, int limit = 8)
    {
        var all = new List<string>();
        Diff("attributes", before, after, all);
        if (all.Count <= limit)
            return all;

        var shown = all.Take(limit).ToList();
        shown.Add($"... and {all.Count - limit} more");
        return shown;
    }

    private static IEnumerable<JsonObject> References(JsonNode? node, string domain)
    {
        switch (node)
        {
            case JsonObject obj:
                if (TryString(obj, "key", out _) && TryString(obj, "flow", out var flow) && IsComponentFlow(flow)
                    && TryString(obj, "version", out _)
                    && (!TryString(obj, "domain", out var referenced) || string.Equals(referenced, domain, StringComparison.Ordinal)))
                {
                    yield return obj;
                }

                foreach (var child in obj.Select(p => p.Value).ToList())
                    foreach (var found in References(child, domain))
                        yield return found;
                break;

            case JsonArray array:
                foreach (var child in array.ToList())
                    foreach (var found in References(child, domain))
                        yield return found;
                break;
        }
    }

    private static bool TryString(JsonObject obj, string name, out string value)
    {
        value = string.Empty;
        return obj.TryGetPropertyValue(name, out var node)
               && node is JsonValue scalar
               && scalar.TryGetValue(out value!)
               && value is not null;
    }

    private static void WriteCanonical(JsonNode? node, StringBuilder builder)
    {
        switch (node)
        {
            case null:
                builder.Append("null");
                break;
            case JsonObject obj:
                builder.Append('{');
                var first = true;
                foreach (var property in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    if (!first) builder.Append(',');
                    first = false;
                    builder.Append(JsonSerializer.Serialize(property.Key)).Append(':');
                    WriteCanonical(property.Value, builder);
                }

                builder.Append('}');
                break;
            case JsonArray array:
                builder.Append('[');
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0) builder.Append(',');
                    WriteCanonical(array[i], builder);
                }

                builder.Append(']');
                break;
            default:
                builder.Append(node.ToJsonString());
                break;
        }
    }

    private static void Diff(string path, JsonNode? before, JsonNode? after, List<string> changes)
    {
        if (before is JsonObject left && after is JsonObject right)
        {
            foreach (var name in left.Select(p => p.Key).Union(right.Select(p => p.Key)).Order(StringComparer.Ordinal))
            {
                var hasLeft = left.TryGetPropertyValue(name, out var l);
                var hasRight = right.TryGetPropertyValue(name, out var r);
                if (!hasLeft)
                    changes.Add($"{path}.{name}: added");
                else if (!hasRight)
                    changes.Add($"{path}.{name}: removed");
                else
                    Diff($"{path}.{name}", l, r, changes);
            }

            return;
        }

        if (before is JsonArray leftArray && after is JsonArray rightArray && leftArray.Count == rightArray.Count)
        {
            for (var i = 0; i < leftArray.Count; i++)
                Diff($"{path}[{i}]", leftArray[i], rightArray[i], changes);
            return;
        }

        if (Hash(before) != Hash(after))
            changes.Add($"{path}: {Short(before)} → {Short(after)}");
    }

    private static string Short(JsonNode? node)
    {
        var text = node switch
        {
            null => "null",
            JsonObject => "{...}",
            JsonArray array => $"[{array.Count} items]",
            _ => node.ToJsonString(FileOptions)
        };
        return text.Length > 60 ? text[..57] + "..." : text;
    }
}
