using System.Text.Json;
using System.Text.Json.Nodes;

namespace BBT.Workflow.Shared.Patching;

/// <summary>
/// This platform's rules on top of RFC 6902, checked after <see cref="JsonPatchDocument.Parse"/> and before any instance
/// data is read. Instance data is stored with camelCase keys (the merge writer camelCases every key), so a patch must
/// address it in that form, and the values it writes are put in that form before anything else looks at them.
/// </summary>
public static class JsonPatchConventions
{
    /// <summary>
    /// True when <paramref name="segment"/> is its own camelCase form, i.e. a key the instance data can hold. Array
    /// positions and <c>-</c> always are.
    /// </summary>
    public static bool IsCanonicalSegment(string segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        return string.Equals(JsonNamingPolicy.CamelCase.ConvertName(segment), segment, StringComparison.Ordinal);
    }

    /// <summary>
    /// Refuses a <c>path</c> segment that is not canonical (<see cref="JsonPatchErrorCode.NonCanonicalSegment"/>) and
    /// returns the document with every key inside every <c>value</c> camelCased, as the merge writer would store it. Two
    /// keys of one object with the same camelCase form are refused (<see cref="JsonPatchErrorCode.CollidingKeys"/>) rather
    /// than letting one silently win.
    /// </summary>
    public static JsonPatchResult<JsonPatchDocument> Canonicalize(JsonPatchDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        var operations = new List<JsonPatchOperation>(document.Operations.Count);
        foreach (var operation in document.Operations)
        {
            if (!operation.Path.Segments.All(IsCanonicalSegment))
                return JsonPatchResult<JsonPatchDocument>.Fail(ErrorOf(operation, JsonPatchErrorCode.NonCanonicalSegment));

            var value = operation.Value;
            if (value is not null)
            {
                if (CanonicalCopy(value) is not { } canonical)
                    return JsonPatchResult<JsonPatchDocument>.Fail(ErrorOf(operation, JsonPatchErrorCode.CollidingKeys));
                value = canonical;
            }

            operations.Add(new JsonPatchOperation(operation.Index, operation.Op, operation.Path, value));
        }

        return JsonPatchResult<JsonPatchDocument>.Ok(new JsonPatchDocument(operations));
    }

    /// <summary>
    /// Refuses the first operation whose <c>path</c> is not strictly inside <paramref name="scope"/>
    /// (<see cref="JsonPatchErrorCode.OutOfScope"/>); null when every one is. The scope itself cannot be added, replaced
    /// or removed — only what is inside it.
    /// </summary>
    public static JsonPatchError? CheckScope(JsonPatchDocument document, JsonPointer scope)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(scope);

        var outside = document.Operations.FirstOrDefault(operation => !IsStrictlyInside(operation.Path, scope));
        return outside is null ? null : ErrorOf(outside, JsonPatchErrorCode.OutOfScope);
    }

    /// <summary>True when <paramref name="path"/> has every segment of <paramref name="scope"/> as a prefix, and more.</summary>
    public static bool IsStrictlyInside(JsonPointer path, JsonPointer scope)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(scope);

        if (path.Segments.Count <= scope.Segments.Count)
            return false;
        for (var i = 0; i < scope.Segments.Count; i++)
        {
            if (!string.Equals(path.Segments[i], scope.Segments[i], StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    /// <summary>The error for <paramref name="operation"/>, carrying its index, op and path as sent.</summary>
    public static JsonPatchError ErrorOf(JsonPatchOperation operation, JsonPatchErrorCode code)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return new JsonPatchError(operation.Index, operation.OpName, operation.Path.Text, code);
    }

    /// <summary>A copy with every object key camelCased; null when two keys of one object collide.</summary>
    private static JsonNode? CanonicalCopy(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
                var copy = new JsonObject();
                foreach (var (key, child) in obj)
                {
                    var canonicalKey = JsonNamingPolicy.CamelCase.ConvertName(key);
                    if (copy.ContainsKey(canonicalKey))
                        return null;
                    JsonNode? canonicalChild = null;
                    if (child is not null && (canonicalChild = CanonicalCopy(child)) is null)
                        return null;
                    copy[canonicalKey] = canonicalChild;
                }

                return copy;
            case JsonArray array:
                var items = new JsonArray();
                foreach (var item in array)
                {
                    JsonNode? canonicalItem = null;
                    if (item is not null && (canonicalItem = CanonicalCopy(item)) is null)
                        return null;
                    items.Add(canonicalItem);
                }

                return items;
            default:
                return node.DeepClone();
        }
    }
}
