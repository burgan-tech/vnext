using System.Text.Json.Nodes;

namespace BBT.Workflow.Shared.Patching;

/// <summary>The RFC 6902 operations this platform accepts. <c>test</c>, <c>move</c> and <c>copy</c> are refused.</summary>
public enum JsonPatchOperationType
{
    /// <summary>
    /// <c>add</c> (RFC 6902 §4.1): sets an object member (replacing it if present), or inserts into an array at a position
    /// (the items from there on move one place up) or at the end with <c>-</c>. The parent must exist.
    /// </summary>
    Add = 1,

    /// <summary><c>remove</c> (§4.2): removes the object member or the array item at the path, which must exist.</summary>
    Remove,

    /// <summary><c>replace</c> (§4.3): sets a new value at the path, which must exist (an array keeps its length).</summary>
    Replace,
}

/// <summary>One operation of a JSON Patch document, as read and validated by <see cref="JsonPatchDocument.Parse"/>.</summary>
public sealed class JsonPatchOperation
{
    internal JsonPatchOperation(int index, JsonPatchOperationType op, JsonPointer path, JsonNode? value)
    {
        Index = index;
        Op = op;
        Path = path;
        Value = value;
    }

    /// <summary>Zero-based position of the operation in the document.</summary>
    public int Index { get; }

    /// <summary>The operation.</summary>
    public JsonPatchOperationType Op { get; }

    /// <summary>The target location.</summary>
    public JsonPointer Path { get; }

    /// <summary>The value of an <c>add</c> or <c>replace</c> (<c>null</c> for a JSON <c>null</c>, and for <c>remove</c>).</summary>
    public JsonNode? Value { get; }

    /// <summary>The operation's RFC name: <c>add</c>, <c>remove</c> or <c>replace</c>.</summary>
    public string OpName => NameOf(Op);

    internal static string NameOf(JsonPatchOperationType op) => op switch
    {
        JsonPatchOperationType.Add => "add",
        JsonPatchOperationType.Remove => "remove",
        JsonPatchOperationType.Replace => "replace",
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, null)
    };
}
