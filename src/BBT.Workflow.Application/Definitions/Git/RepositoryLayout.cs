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
/// <c>version</c> is the line (<c>MAJOR.MINOR</c>, the runtime assigns the patch on push), and a script
/// the body refers to by location is a separate file. References are kept as authored: an exact version
/// pins, a line or a major floats.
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
            foreach (var (name, content) in RenderFiles(domain, component, path))
                files[name] = content;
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

    /// <summary>Renders the component document of a loaded component, scripts left inside it.</summary>
    public static byte[] RenderFile(string domain, LoadedComponent component) =>
        Render(domain, component, directory: null)[0].Content;

    /// <summary>
    /// Renders the files of a loaded component placed at <paramref name="path"/>: the component document
    /// first, then one <c>.csx</c> file per script the document refers to by <c>location</c>. A script that
    /// is written out is removed from the document (its <c>code</c> member is dropped) and embedded again
    /// when the file is read back with <see cref="ParseFile"/>.
    /// </summary>
    public static IReadOnlyList<(string Path, byte[] Content)> RenderFiles(string domain, LoadedComponent component, string path)
    {
        var rendered = Render(domain, component, DirectoryOf(path));
        rendered[0] = (path, rendered[0].Content);
        return rendered;
    }

    private static List<(string Path, byte[] Content)> Render(string domain, LoadedComponent component, string? directory)
    {
        var attributes = JsonNode.Parse(component.AttributesJson) ?? new JsonObject();
        var scripts = directory is null ? [] : ExtractScripts(attributes, directory);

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

        var files = new List<(string Path, byte[] Content)>
        {
            (string.Empty, Encoding.UTF8.GetBytes(file.ToJsonString(FileOptions) + "\n"))
        };
        files.AddRange(scripts);
        return files;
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
    /// <param name="path">Path of the file in the repository.</param>
    /// <param name="content">The file's bytes.</param>
    /// <param name="readFile">
    /// Reads another file of the same commit by path, or returns null when it does not exist. When given,
    /// a script the document names by <c>location</c> without carrying its <c>code</c> is embedded from
    /// that file, so the returned body is what the runtime stores.
    /// </param>
    public static (RepositoryComponent? Component, string? Error) ParseFile(
        string path, ReadOnlySpan<byte> content, Func<string, byte[]?>? readFile = null)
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

        if (readFile is not null)
        {
            var missing = EmbedScripts(attributes, DirectoryOf(path), readFile);
            if (missing.Count > 0)
                return (null, $"script file not found: {string.Join(", ", missing)}");
        }

        var flowVersion = TryString(file, "flowVersion", out var declared) && declared.Length > 0 ? declared : "1.0.0";
        var tags = file["tags"] is JsonArray array
            ? array.Where(t => t is JsonValue v && v.TryGetValue<string>(out _)).Select(t => t!.GetValue<string>()).ToList()
            : [];

        return (new RepositoryComponent(path, flow, key, domain, line, flowVersion, tags, attributes), null);
    }

    /// <summary>
    /// Moves the pinned references of a component body to the new versions of what they pin.
    /// </summary>
    /// <remarks>
    /// A reference to another component of the domain may name an exact version (<c>1.0.0</c>): it is
    /// pinned. When that component gets a new patch in the SAME line, the pin is moved to it; a reference
    /// that names a line (<c>1.0</c>) or a major (<c>1</c>) is not pinned and is never touched, because it
    /// follows new patches by itself. A pin to another line (the component went from 1.0 to 1.1) stays.
    /// </remarks>
    /// <param name="node">The body to rewrite in place.</param>
    /// <param name="domain">The repository's domain; references into other domains are left alone.</param>
    /// <param name="published">The version just assigned to each changed component line: (flow, key, line) → version.</param>
    /// <returns>One line per moved reference, <c>flow/key: old → new</c>.</returns>
    public static List<string> BumpPinnedReferences(
        JsonNode? node, string domain, IReadOnlyDictionary<(string Flow, string Key, string Line), string> published)
    {
        var moved = new List<string>();
        foreach (var reference in References(node, domain))
        {
            var version = reference["version"]!.GetValue<string>();
            if (!InstanceDataVersionComparer.IsExactVersion(version))
                continue;

            var flow = reference["flow"]!.GetValue<string>();
            var key = reference["key"]!.GetValue<string>();
            var line = InstanceDataVersionComparer.GetMajorMinor(version)!;
            if (!published.TryGetValue((flow, key, line), out var target) || target == version)
                continue;

            reference["version"] = target;
            var description = $"{flow}/{key}: {version} → {target}";
            if (!moved.Contains(description))
                moved.Add(description);
        }

        return moved;
    }

    /// <summary>Serializes a component document the way the repository stores it.</summary>
    public static byte[] Serialize(JsonNode document) => Encoding.UTF8.GetBytes(document.ToJsonString(FileOptions) + "\n");

    /// <summary>
    /// Writes the scripts of a component body out of it. A script is a member object with a
    /// <c>location</c> ending in <c>.csx</c> and its source in <c>code</c> (base64, or plain text when
    /// <c>encoding</c> is <c>NAT</c>). Left embedded: a <c>REF</c> script (its code is a reference), an
    /// encoding this method does not know, a location outside the component's folder, source that does
    /// not decode, and a location two scripts share with different source.
    /// </summary>
    /// <returns>The script files, by repository path; each extracted script lost its <c>code</c> member.</returns>
    public static List<(string Path, byte[] Content)> ExtractScripts(JsonNode? attributes, string directory)
    {
        var byLocation = new Dictionary<string, List<(JsonObject Script, byte[] Source)>>(StringComparer.Ordinal);
        foreach (var script in Scripts(attributes))
        {
            if (RelativeScriptPath(script) is not { } relative
                || script["code"] is not JsonValue value || !value.TryGetValue<string>(out var code)
                || Decode(code, script) is not { } source)
            {
                continue;
            }

            (byLocation.TryGetValue(relative, out var list) ? list : byLocation[relative] = []).Add((script, source));
        }

        var files = new List<(string Path, byte[] Content)>();
        foreach (var (relative, scripts) in byLocation.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (scripts.Any(x => !x.Source.AsSpan().SequenceEqual(scripts[0].Source)))
                continue;

            foreach (var (script, _) in scripts)
                script.Remove("code");
            files.Add((Combine(directory, relative), scripts[0].Source));
        }

        return files;
    }

    /// <summary>
    /// Embeds, into every script of a component body that names a <c>location</c> but carries no
    /// <c>code</c>, the content of that file: base64, or plain text when <c>encoding</c> is <c>NAT</c>.
    /// </summary>
    /// <returns>The paths of the script files that do not exist.</returns>
    public static List<string> EmbedScripts(JsonNode? attributes, string directory, Func<string, byte[]?> readFile)
    {
        var missing = new List<string>();
        foreach (var script in Scripts(attributes))
        {
            if (script.ContainsKey("code") && script["code"] is not null)
                continue;
            if (RelativeScriptPath(script) is not { } relative)
                continue;

            var path = Combine(directory, relative);
            var source = readFile(path);
            if (source is null)
            {
                if (!missing.Contains(path))
                    missing.Add(path);
                continue;
            }

            script["code"] = IsNative(script) ? Encoding.UTF8.GetString(source) : Convert.ToBase64String(source);
        }

        return missing;
    }

    /// <summary>
    /// Hash of what a push publishes for an existing component: its body and its tags (as a set).
    /// Two files with the same hash publish nothing new. <c>flowVersion</c> is left out: it is fixed
    /// when the component is first published.
    /// </summary>
    public static string HashOf(JsonNode? attributes, IEnumerable<string> tags) =>
        Hash(new JsonObject
        {
            ["attributes"] = attributes?.DeepClone(),
            ["tags"] = new JsonArray(tags.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Select(t => (JsonNode?)JsonValue.Create(t)).ToArray())
        });

    /// <summary>Describes a change of tags the way <see cref="DescribeChanges"/> does for a body.</summary>
    public static List<string> DescribeTagChanges(IEnumerable<string> beforeTags, IEnumerable<string> afterTags)
    {
        var (before, after) = (beforeTags.ToHashSet(StringComparer.Ordinal), afterTags.ToHashSet(StringComparer.Ordinal));
        return
        [
            .. after.Except(before).Order(StringComparer.Ordinal).Select(t => $"tags: \"{t}\" added"),
            .. before.Except(after).Order(StringComparer.Ordinal).Select(t => $"tags: \"{t}\" removed")
        ];
    }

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

    private static IEnumerable<JsonObject> Scripts(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                if (TryString(obj, "location", out var location)
                    && location.EndsWith(".csx", StringComparison.OrdinalIgnoreCase))
                {
                    yield return obj;
                }

                foreach (var child in obj.Select(p => p.Value).ToList())
                    foreach (var found in Scripts(child))
                        yield return found;
                break;

            case JsonArray array:
                foreach (var child in array.ToList())
                    foreach (var found in Scripts(child))
                        yield return found;
                break;
        }
    }

    /// <summary>
    /// The script's file path relative to its component's folder, or null when the script must stay
    /// embedded: an encoding other than base64/NAT, or a location that leaves the folder.
    /// </summary>
    private static string? RelativeScriptPath(JsonObject script)
    {
        if (TryString(script, "encoding", out var encoding)
            && !encoding.Equals("B64", StringComparison.OrdinalIgnoreCase)
            && !encoding.Equals("NAT", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var location = script["location"]!.GetValue<string>().Replace('\\', '/');
        while (location.StartsWith("./", StringComparison.Ordinal))
            location = location[2..];

        var segments = location.Split('/');
        return location.Length == 0 || location.StartsWith('/') || segments.Any(x => x is "" or "." or "..")
            ? null
            : location;
    }

    private static bool IsNative(JsonObject script) =>
        TryString(script, "encoding", out var encoding) && encoding.Equals("NAT", StringComparison.OrdinalIgnoreCase);

    private static byte[]? Decode(string code, JsonObject script)
    {
        if (IsNative(script))
            return Encoding.UTF8.GetBytes(code);

        try
        {
            var bytes = Convert.FromBase64String(code);
            // Only a source that re-encodes to the same text can leave the document without changing it.
            return Convert.ToBase64String(bytes) == code ? bytes : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string DirectoryOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? string.Empty : path[..slash];
    }

    private static string Combine(string directory, string relative) =>
        directory.Length == 0 ? relative : $"{directory}/{relative}";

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
            // A script's source is base64 in the body: name the file instead of showing two blobs.
            var script = TryString(right, "location", out var location) && location.EndsWith(".csx", StringComparison.OrdinalIgnoreCase)
                         && left.ContainsKey("code") && right.ContainsKey("code") && Hash(left["code"]) != Hash(right["code"]);
            if (script)
                changes.Add($"{path}: script {location} changed");

            foreach (var name in left.Select(p => p.Key).Union(right.Select(p => p.Key)).Order(StringComparer.Ordinal))
            {
                if (script && name == "code")
                    continue;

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
