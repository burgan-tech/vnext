using System.Text.Json.Serialization;

namespace BBT.Workflow.Definitions;

/// <summary>
/// How a transition reads its request body (vnext#1233). Absent, or <c>type: merge</c>, is the default: the body is a JSON
/// object merged into the instance data. <c>type: json-patch</c> takes an RFC 6902 JSON Patch document (a JSON array of
/// <c>add</c> / <c>remove</c> / <c>replace</c> operations) applied to the instance data; it is allowed on the
/// <c>updateData</c> transition only.
/// </summary>
public sealed class TransitionInputFormat
{
    /// <summary>The default: the body is a JSON object merged into the instance data.</summary>
    public const string MergeType = "merge";

    /// <summary>The body is an RFC 6902 JSON Patch document.</summary>
    public const string JsonPatchType = "json-patch";

    [JsonConstructor]
    public TransitionInputFormat(string type, string? scope = null)
    {
        Type = type;
        Scope = scope;
    }

    /// <summary><see cref="MergeType"/> or <see cref="JsonPatchType"/>; anything else is refused at publish.</summary>
    [JsonPropertyName("type")]
    public string Type { get; }

    /// <summary>
    /// Optional JSON Pointer (RFC 6901) for <see cref="JsonPatchType"/>: every operation must target a location strictly
    /// inside it, and the transition schema validates that subtree of the result. Absent ⇒ the whole instance data.
    /// </summary>
    [JsonPropertyName("scope")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Scope { get; }

    /// <summary>True for <see cref="JsonPatchType"/>.</summary>
    [JsonIgnore]
    public bool IsJsonPatch => string.Equals(Type, JsonPatchType, StringComparison.Ordinal);

    /// <summary>True for <see cref="MergeType"/>.</summary>
    [JsonIgnore]
    public bool IsMerge => string.Equals(Type, MergeType, StringComparison.Ordinal);
}
