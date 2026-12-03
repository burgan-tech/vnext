using System.Buffers;
using System.Text.Json;
using BBT.Aether.Results;
using BBT.Workflow.Logging;

namespace BBT.Workflow.Execution;

/// <summary>
/// Takes a transition's declared <c>transientInput</c> fields out of a request payload (vnext#1237).
/// <para>
/// The payload is rewritten without the declared members; their values go to a <see cref="TransientInputValues"/>.
/// The walk refuses, before anything is stored, every shape that would leave a copy outside the holder:
/// <list type="bullet">
/// <item>a value that is not a string (a number would be quoted by a schema message; an object or array could hide the
/// value one level down) — <c>null</c> counts as absent and is dropped;</item>
/// <item>a member that matches a declared segment only by case (<c>Password</c> for <c>password</c>) or repeats it — JSON
/// member names are case-sensitive, so either would escape the extraction and be stored;</item>
/// <item>an array where a declared path needs an object — elements are never walked, so the value inside would stay.</item>
/// </list>
/// A payload without any declared member is returned unchanged (no copy).
/// </para>
/// </summary>
public static class TransientInputExtractor
{
    /// <summary>
    /// Validates the declared members without extracting (runs before the transition schema, so a non-string value is
    /// refused before a schema message could quote it).
    /// </summary>
    /// <param name="payload">The request attributes.</param>
    /// <param name="transitionKey">The transition key, for error messages.</param>
    /// <param name="paths">The declared paths.</param>
    public static Result Check(JsonElement? payload, string transitionKey, IReadOnlyList<string> paths)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } root || paths.Count == 0)
            return Result.Ok();

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        return Walk(root, BuildTree(paths), writer: null, values, transitionKey) is { } error
            ? Result.Fail(error)
            : Result.Ok();
    }

    /// <summary>
    /// Extracts the declared members: the payload without them, and the holder with their values (empty when the request
    /// carried none).
    /// </summary>
    /// <param name="payload">The request attributes.</param>
    /// <param name="transitionKey">The transition key, for error messages.</param>
    /// <param name="paths">The declared paths.</param>
    public static Result<TransientInputExtraction> Extract(JsonElement? payload, string transitionKey, IReadOnlyList<string> paths)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (payload is not { ValueKind: JsonValueKind.Object } root || paths.Count == 0)
            return Result<TransientInputExtraction>.Ok(new TransientInputExtraction(payload, new TransientInputValues(values), Changed: false));

        var tree = BuildTree(paths);
        if (!Touches(root, tree))
            return Result<TransientInputExtraction>.Ok(new TransientInputExtraction(payload, new TransientInputValues(values), Changed: false));

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            if (Walk(root, tree, writer, values, transitionKey) is { } error)
                return Result<TransientInputExtraction>.Fail(error);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return Result<TransientInputExtraction>.Ok(
            new TransientInputExtraction(document.RootElement.Clone(), new TransientInputValues(values), Changed: true));
    }

    /// <summary>
    /// Removes the declared members without any check — for a second copy of a payload whose members were already
    /// validated (the raw request body). Returns the payload unchanged when it holds none of them.
    /// </summary>
    /// <param name="payload">The payload copy.</param>
    /// <param name="paths">The declared paths.</param>
    public static JsonElement RemovePaths(JsonElement payload, IReadOnlyList<string> paths)
    {
        if (payload.ValueKind != JsonValueKind.Object || paths.Count == 0)
            return payload;

        var tree = BuildTree(paths);
        if (!Touches(payload, tree))
            return payload;

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
            Strip(payload, tree, writer);

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private sealed class Node
    {
        public Dictionary<string, Node> Children { get; } = new(StringComparer.Ordinal);

        /// <summary>The declared path ending here; null for an intermediate segment.</summary>
        public string? LeafPath { get; set; }
    }

    private static Node BuildTree(IReadOnlyList<string> paths)
    {
        var root = new Node();
        foreach (var path in paths)
        {
            // The definition was validated at publish; a path that does not parse can only come from a definition the
            // validator never saw. Fail closed: the request is refused instead of leaving the value in the payload.
            if (!TransientInputPath.TryParse(path, out var segments, out var reason))
                throw new InvalidOperationException($"transientInput declares an invalid path ({reason}); republish the flow.");

            var node = root;
            foreach (var segment in segments)
            {
                if (!node.Children.TryGetValue(segment, out var child))
                {
                    child = new Node();
                    node.Children[segment] = child;
                }

                node = child;
            }

            node.LeafPath = path;
        }

        return root;
    }

    /// <summary>True when any member of <paramref name="element"/> matches a declared segment, ignoring case.</summary>
    private static bool Touches(JsonElement element, Node node)
    {
        foreach (var property in element.EnumerateObject())
        {
            foreach (var (name, child) in node.Children)
            {
                if (!string.Equals(name, property.Name, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (child.LeafPath is not null || property.Value.ValueKind != JsonValueKind.Object || Touches(property.Value, child))
                    return true;
                // A same-named member that is an array still has to be looked at (it is refused).
            }

            if (property.Value.ValueKind == JsonValueKind.Array && MatchesAnyIgnoringCase(node, property.Name))
                return true;
        }

        return false;
    }

    private static bool MatchesAnyIgnoringCase(Node node, string name)
        => node.Children.Keys.Any(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase));

    private static Error? Walk(
        JsonElement element,
        Node node,
        Utf8JsonWriter? writer,
        Dictionary<string, string> values,
        string transitionKey)
    {
        if (FindNameConflict(element, node, transitionKey) is { } conflict)
            return conflict;

        writer?.WriteStartObject();
        foreach (var property in element.EnumerateObject())
        {
            var error = node.Children.TryGetValue(property.Name, out var child)
                ? WalkMember(property, child, writer, values, transitionKey)
                : Copy(property, writer);
            if (error is not null)
                return error;
        }

        writer?.WriteEndObject();
        return null;
    }

    /// <summary>A member on a declared path: a leaf is taken out, an object is walked, an array is refused.</summary>
    private static Error? WalkMember(
        JsonProperty property,
        Node child,
        Utf8JsonWriter? writer,
        Dictionary<string, string> values,
        string transitionKey)
    {
        if (child.LeafPath is not null)
            return TakeLeaf(property, child.LeafPath, values, transitionKey);

        switch (property.Value.ValueKind)
        {
            case JsonValueKind.Object:
                writer?.WritePropertyName(property.Name);
                return Walk(property.Value, child, writer, values, transitionKey);
            case JsonValueKind.Array:
                // Elements are never walked: a declared value inside one would stay in the payload.
                return WorkflowErrors.TransientInputNameConflict(transitionKey, FirstLeaf(child), property.Name + "[]");
            default:
                // A scalar where an object is expected cannot hold the declared member.
                return Copy(property, writer);
        }
    }

    /// <summary>A declared member: a string is taken out, null counts as absent, anything else is refused.</summary>
    private static Error? TakeLeaf(
        JsonProperty property, string leafPath, Dictionary<string, string> values, string transitionKey)
    {
        switch (property.Value.ValueKind)
        {
            case JsonValueKind.String:
                values[leafPath] = property.Value.GetString()!;
                return null;
            case JsonValueKind.Null:
                return null;
            default:
                return WorkflowErrors.TransientInputNotString(transitionKey, leafPath);
        }
    }

    /// <summary>A member off every declared path, copied as it is (nothing to write on a check-only walk).</summary>
    private static Error? Copy(JsonProperty property, Utf8JsonWriter? writer)
    {
        if (writer is not null)
            property.WriteTo(writer);
        return null;
    }

    /// <summary>A member spelled like a declared segment but not exactly, or a declared segment that appears twice.</summary>
    private static Error? FindNameConflict(JsonElement element, Node node, string transitionKey)
    {
        HashSet<string>? seen = null;
        foreach (var property in element.EnumerateObject())
        {
            if (node.Children.TryGetValue(property.Name, out var exact))
            {
                seen ??= new HashSet<string>(StringComparer.Ordinal);
                if (!seen.Add(property.Name))
                    return WorkflowErrors.TransientInputNameConflict(transitionKey, FirstLeaf(exact), property.Name);
                continue;
            }

            foreach (var (name, child) in node.Children)
            {
                if (string.Equals(name, property.Name, StringComparison.OrdinalIgnoreCase))
                    return WorkflowErrors.TransientInputNameConflict(transitionKey, FirstLeaf(child), property.Name);
            }
        }

        return null;
    }

    private static string FirstLeaf(Node node)
    {
        while (node.LeafPath is null && node.Children.Count > 0)
            node = node.Children.Values.First();
        return node.LeafPath ?? string.Empty;
    }

    private static void Strip(JsonElement element, Node node, Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        foreach (var property in element.EnumerateObject())
        {
            var child = node.Children.GetValueOrDefault(property.Name)
                        ?? node.Children.FirstOrDefault(c =>
                            string.Equals(c.Key, property.Name, StringComparison.OrdinalIgnoreCase)).Value;
            if (child is null)
            {
                property.WriteTo(writer);
                continue;
            }

            if (child.LeafPath is not null)
                continue;

            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                writer.WritePropertyName(property.Name);
                Strip(property.Value, child, writer);
            }
            else if (property.Value.ValueKind != JsonValueKind.Array)
            {
                property.WriteTo(writer);
            }
            // An array under a declared segment is dropped from the copy: its elements were never walked.
        }

        writer.WriteEndObject();
    }
}

/// <summary>The outcome of <see cref="TransientInputExtractor.Extract"/>.</summary>
/// <param name="Payload">The payload without the declared members (the original when nothing was removed).</param>
/// <param name="Values">The extracted values; empty when the request carried none.</param>
/// <param name="Changed">True when the payload was rewritten.</param>
public readonly record struct TransientInputExtraction(JsonElement? Payload, TransientInputValues Values, bool Changed);
