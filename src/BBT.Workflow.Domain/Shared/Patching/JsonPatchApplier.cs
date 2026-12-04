using System.Text.Json.Nodes;

namespace BBT.Workflow.Shared.Patching;

/// <summary>
/// Applies a <see cref="JsonPatchDocument"/> to a JSON document per RFC 6902: operations in order, each on the result of
/// the one before, all or nothing. The input is never modified — the patch runs on a copy, and a refusal returns no
/// document at all.
/// </summary>
public static class JsonPatchApplier
{
    private const string EndOfArray = "-";

    /// <summary>
    /// Applies <paramref name="patch"/> to a copy of <paramref name="document"/>. Returns the patched copy, or the first
    /// operation that does not fit the data (codes for which <see cref="JsonPatchErrorCodeExtensions.IsApplyConflict"/> is
    /// true).
    /// </summary>
    public static JsonPatchResult<JsonNode> Apply(JsonNode document, JsonPatchDocument patch)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(patch);

        var working = document.DeepClone();
        foreach (var operation in patch.Operations)
        {
            if (ApplyOne(working, operation) is { } code)
                return JsonPatchResult<JsonNode>.Fail(
                    new JsonPatchError(operation.Index, operation.OpName, operation.Path.Text, code));
        }

        return JsonPatchResult<JsonNode>.Ok(working);
    }

    private static JsonPatchErrorCode? ApplyOne(JsonNode root, JsonPatchOperation operation)
    {
        var segments = operation.Path.Segments;
        var (parent, error) = ResolveParent(root, segments);
        if (error is not null)
            return error;

        var last = segments[^1];
        return parent switch
        {
            JsonObject obj => ApplyToObject(obj, last, operation),
            JsonArray array => ApplyToArray(array, last, operation),
            _ => JsonPatchErrorCode.NotAContainer
        };
    }

    /// <summary>Walks every segment but the last; each one must name an existing member or item.</summary>
    private static (JsonNode? Parent, JsonPatchErrorCode? Error) ResolveParent(JsonNode root, IReadOnlyList<string> segments)
    {
        JsonNode? current = root;
        for (var i = 0; i < segments.Count - 1; i++)
        {
            var segment = segments[i];
            switch (current)
            {
                case JsonObject obj:
                    if (!obj.TryGetPropertyValue(segment, out current))
                        return (null, JsonPatchErrorCode.PathNotFound);
                    break;
                case JsonArray array:
                    if (ExistingItemIndex(array, segment) is not { } index)
                        return (null, ItemError(segment));
                    current = array[index];
                    break;
                default:
                    return (null, JsonPatchErrorCode.NotAContainer);
            }
        }

        return (current, null);
    }

    private static JsonPatchErrorCode? ApplyToObject(JsonObject obj, string key, JsonPatchOperation operation)
    {
        switch (operation.Op)
        {
            case JsonPatchOperationType.Add:
                obj[key] = operation.Value?.DeepClone();
                return null;
            case JsonPatchOperationType.Remove:
                return obj.Remove(key) ? null : JsonPatchErrorCode.PathNotFound;
            default:
                if (!obj.ContainsKey(key))
                    return JsonPatchErrorCode.PathNotFound;
                obj[key] = operation.Value?.DeepClone();
                return null;
        }
    }

    private static JsonPatchErrorCode? ApplyToArray(JsonArray array, string segment, JsonPatchOperation operation)
    {
        if (operation.Op == JsonPatchOperationType.Add)
        {
            if (segment == EndOfArray)
            {
                array.Add(operation.Value?.DeepClone());
                return null;
            }

            if (!JsonPointer.TryGetArrayIndex(segment, out var position))
                return JsonPatchErrorCode.InvalidArrayIndex;
            if (position > array.Count)
                return JsonPatchErrorCode.IndexOutOfRange;
            array.Insert(position, operation.Value?.DeepClone());
            return null;
        }

        if (ExistingItemIndex(array, segment) is not { } index)
            return ItemError(segment);

        if (operation.Op == JsonPatchOperationType.Remove)
            array.RemoveAt(index);
        else
            array[index] = operation.Value?.DeepClone();
        return null;
    }

    /// <summary>The position <paramref name="segment"/> names when an item is there; null otherwise (<c>-</c> included).</summary>
    private static int? ExistingItemIndex(JsonArray array, string segment)
        => JsonPointer.TryGetArrayIndex(segment, out var index) && index < array.Count ? index : null;

    private static JsonPatchErrorCode ItemError(string segment)
        => segment == EndOfArray || JsonPointer.TryGetArrayIndex(segment, out _)
            ? JsonPatchErrorCode.IndexOutOfRange
            : JsonPatchErrorCode.InvalidArrayIndex;
}
