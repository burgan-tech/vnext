using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BBT.Workflow.Instances;

/// <summary>
/// Instance data is a JSON object that every write — a request body, a mapping or task output — is merged into key by
/// key. A value that is an array, a string, a number or a boolean has no keys to merge and would replace the whole
/// document; a JSON null carries nothing to merge. The one place that decides which values can be written.
/// </summary>
public static class InstanceDataShape
{
    /// <summary>
    /// <paramref name="kind"/> when a value of that kind cannot be merged into instance data (array, string, number,
    /// boolean); null for an object or for no value (null, undefined).
    /// </summary>
    public static JsonValueKind? NonObjectKind(JsonValueKind kind)
        => kind is JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined ? null : kind;

    /// <summary>The non-object kind of a parsed JSON value (see <see cref="NonObjectKind(JsonValueKind)"/>); null when absent.</summary>
    public static JsonValueKind? NonObjectKind(JsonElement? element)
        => element is { } value ? NonObjectKind(value.ValueKind) : null;

    /// <summary>
    /// The non-object kind of an in-memory value such as a mapping script's output, decided by how it is written:
    /// JSON values and dictionaries directly, anything else by serializing it with the options instance data is written
    /// with (an <c>IEnumerable</c> serializes as an array, a <c>Guid</c> as a string, a plain or anonymous object as an
    /// object).
    /// </summary>
    public static JsonValueKind? NonObjectKindOf(object? value) => NonObjectKind(KindOf(value));

    private static JsonValueKind KindOf(object? value) => value switch
    {
        null => JsonValueKind.Null,
        JsonElement element => element.ValueKind,
        JsonNode node => node.GetValueKind(),
        IDictionary<string, object?> or IDictionary => JsonValueKind.Object,
        _ => JsonSerializer.SerializeToElement(value, JsonSerializerConstants.JsonOptions).ValueKind
    };
}
