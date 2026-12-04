using System.Text.Json;
using System.Text.Json.Nodes;

namespace BBT.Workflow.Shared.Patching;

/// <summary>
/// A JSON Patch document (RFC 6902): a JSON array of operations applied in order, all or nothing. Reading it checks
/// everything that does not depend on the data — shape, members, operation names, pointers and limits — so a malformed
/// document is refused before any data is read.
/// </summary>
public sealed class JsonPatchDocument
{
    private const string OpMember = "op";
    private const string PathMember = "path";
    private const string ValueMember = "value";

    internal JsonPatchDocument(IReadOnlyList<JsonPatchOperation> operations) => Operations = operations;

    /// <summary>The operations, in document order. An empty document is valid and changes nothing.</summary>
    public IReadOnlyList<JsonPatchOperation> Operations { get; }

    /// <summary>
    /// Reads <paramref name="body"/> as a JSON Patch document. Members other than <c>op</c>, <c>path</c> and <c>value</c>
    /// are ignored (RFC 6902 §4); a repeated member name, in an operation or inside its value, is refused.
    /// </summary>
    public static JsonPatchResult<JsonPatchDocument> Parse(JsonElement body, JsonPatchLimits? limits = null)
    {
        limits ??= JsonPatchLimits.Default;

        if (body.ValueKind != JsonValueKind.Array)
            return Fail(-1, null, null, JsonPatchErrorCode.NotAnArray);
        if (body.GetArrayLength() > limits.EffectiveMaxOperations)
            return Fail(-1, null, null, JsonPatchErrorCode.TooManyOperations);

        var operations = new List<JsonPatchOperation>(body.GetArrayLength());
        var index = 0;
        foreach (var element in body.EnumerateArray())
        {
            var operation = ParseOperation(element, index++, limits);
            if (operation.Error is { } error)
                return JsonPatchResult<JsonPatchDocument>.Fail(error);
            operations.Add(operation.Value!);
        }

        return JsonPatchResult<JsonPatchDocument>.Ok(new JsonPatchDocument(operations));
    }

    private static JsonPatchResult<JsonPatchOperation> ParseOperation(JsonElement element, int index, JsonPatchLimits limits)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return FailOperation(index, null, null, JsonPatchErrorCode.OperationNotAnObject);

        var members = ReadMembers(element);
        if (members.Error is { } memberError)
            return FailOperation(index, members.Op, members.Path, memberError);

        if (members.Op is not { } opName)
            return FailOperation(index, null, members.Path, JsonPatchErrorCode.MissingOp);
        if (OperationTypeOf(opName) is not { } op)
            return FailOperation(index, opName, members.Path, IsRfcOperation(opName)
                ? JsonPatchErrorCode.UnsupportedOperation
                : JsonPatchErrorCode.UnknownOperation);
        if (members.Path is not { } pathText)
            return FailOperation(index, opName, null, JsonPatchErrorCode.MissingPath);

        var (pointer, pointerError) = JsonPointer.Parse(pathText, limits);
        if (pointerError is { } invalid)
            return FailOperation(index, opName, pathText, invalid);
        if (pointer!.IsRoot)
            return FailOperation(index, opName, pathText, JsonPatchErrorCode.RootPointer);

        JsonNode? value = null;
        if (op != JsonPatchOperationType.Remove)
        {
            if (members.Value is not { } valueElement)
                return FailOperation(index, opName, pathText, JsonPatchErrorCode.MissingValue);
            if (HasRepeatedMember(valueElement))
                return FailOperation(index, opName, pathText, JsonPatchErrorCode.DuplicateMember);
            value = JsonNode.Parse(valueElement.GetRawText());
        }

        return JsonPatchResult<JsonPatchOperation>.Ok(new JsonPatchOperation(index, op, pointer, value));
    }

    private static OperationMembers ReadMembers(JsonElement element)
    {
        var members = new OperationMembers();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!seen.Add(property.Name))
                return members with { Error = JsonPatchErrorCode.DuplicateMember };

            switch (property.Name)
            {
                case OpMember when property.Value.ValueKind != JsonValueKind.String:
                case PathMember when property.Value.ValueKind != JsonValueKind.String:
                    return members with { Error = JsonPatchErrorCode.InvalidMemberType };
                case OpMember:
                    members = members with { Op = property.Value.GetString() };
                    break;
                case PathMember:
                    members = members with { Path = property.Value.GetString() };
                    break;
                case ValueMember:
                    members = members with { Value = property.Value };
                    break;
            }
        }

        return members;
    }

    private static JsonPatchOperationType? OperationTypeOf(string op) => op switch
    {
        "add" => JsonPatchOperationType.Add,
        "remove" => JsonPatchOperationType.Remove,
        "replace" => JsonPatchOperationType.Replace,
        _ => null
    };

    private static bool IsRfcOperation(string op) => op is "test" or "move" or "copy";

    private static bool HasRepeatedMember(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name) || HasRepeatedMember(property.Value))
                        return true;
                }

                return false;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (HasRepeatedMember(item))
                        return true;
                }

                return false;
            default:
                return false;
        }
    }

    private static JsonPatchResult<JsonPatchDocument> Fail(int index, string? op, string? path, JsonPatchErrorCode code)
        => JsonPatchResult<JsonPatchDocument>.Fail(new JsonPatchError(index, op, path, code));

    private static JsonPatchResult<JsonPatchOperation> FailOperation(int index, string? op, string? path, JsonPatchErrorCode code)
        => JsonPatchResult<JsonPatchOperation>.Fail(new JsonPatchError(index, op, path, code));

    private readonly record struct OperationMembers(
        string? Op = null, string? Path = null, JsonElement? Value = null, JsonPatchErrorCode? Error = null);
}
