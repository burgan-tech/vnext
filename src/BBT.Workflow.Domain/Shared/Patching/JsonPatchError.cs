namespace BBT.Workflow.Shared.Patching;

/// <summary>
/// Why a JSON Patch document (RFC 6902) was refused. Codes up to <see cref="RootPointer"/> are found while reading the
/// document; <see cref="NonCanonicalSegment"/> to <see cref="ProtectedField"/> are this platform's rules on top of the
/// RFC (<see cref="JsonPatchConventions"/> and the caller's field-security plan). None of those depend on the instance
/// data. The rest are found while applying the document to the data
/// (<see cref="JsonPatchErrorCodeExtensions.IsApplyConflict"/>).
/// </summary>
public enum JsonPatchErrorCode
{
    /// <summary>The body is not a JSON array of operations.</summary>
    NotAnArray = 1,

    /// <summary>More operations than the configured limit (<see cref="JsonPatchLimits.MaxOperations"/>).</summary>
    TooManyOperations,

    /// <summary>An operation is not a JSON object.</summary>
    OperationNotAnObject,

    /// <summary>An operation, or an object inside its <c>value</c>, repeats a member name.</summary>
    DuplicateMember,

    /// <summary>An operation has no <c>op</c> member.</summary>
    MissingOp,

    /// <summary>An operation has no <c>path</c> member.</summary>
    MissingPath,

    /// <summary>An <c>add</c> or <c>replace</c> operation has no <c>value</c> member (a JSON <c>null</c> value is allowed).</summary>
    MissingValue,

    /// <summary>The <c>op</c> or <c>path</c> member is not a JSON string.</summary>
    InvalidMemberType,

    /// <summary>The <c>op</c> is not an RFC 6902 operation.</summary>
    UnknownOperation,

    /// <summary>The <c>op</c> is an RFC 6902 operation this platform does not accept (<c>test</c>, <c>move</c>, <c>copy</c>).</summary>
    UnsupportedOperation,

    /// <summary>The <c>path</c> is not an RFC 6901 JSON Pointer (no leading <c>/</c>, or a <c>~</c> not followed by <c>0</c> or <c>1</c>).</summary>
    InvalidPointer,

    /// <summary>The <c>path</c> is longer than <see cref="JsonPatchLimits.MaxPointerBytes"/>.</summary>
    PointerTooLong,

    /// <summary>The <c>path</c> has more segments than <see cref="JsonPatchLimits.MaxPointerSegments"/>.</summary>
    PointerTooDeep,

    /// <summary>The <c>path</c> is the whole document (<c>""</c>); instance data is always an object and is never replaced whole.</summary>
    RootPointer,

    /// <summary>
    /// A <c>path</c> segment is not in the stored key form: instance data keys are camelCase, so a segment must be its own
    /// camelCase form (<c>name</c>, not <c>Name</c>). Array positions and <c>-</c> always are.
    /// </summary>
    NonCanonicalSegment,

    /// <summary>
    /// An object inside a <c>value</c> has two keys with the same camelCase form (<c>Name</c> and <c>name</c>); stored keys
    /// are camelCased, so one would silently overwrite the other.
    /// </summary>
    CollidingKeys,

    /// <summary>The <c>path</c> is not strictly inside the transition's declared <c>inputFormat.scope</c>.</summary>
    OutOfScope,

    /// <summary>
    /// The operation addresses a field the caller may not write through a patch (hidden from the caller, a strict ancestor
    /// of a masked field, a file or a computed field, or a stored token that is not an echo). The refusal is the same
    /// whether or not the field exists.
    /// </summary>
    ProtectedField,

    /// <summary>The target (or, for <c>add</c>, its parent) does not exist in the data.</summary>
    PathNotFound,

    /// <summary>An array position past the end: beyond the length for <c>add</c>, at or beyond it (or <c>-</c>) for <c>remove</c> and <c>replace</c>.</summary>
    IndexOutOfRange,

    /// <summary>A segment addressing an array is not a position (<c>0</c>, <c>1</c>, …, no leading zeros) or <c>-</c>.</summary>
    InvalidArrayIndex,

    /// <summary>The path goes through a value that is not an object or an array (a string, a number, a boolean or <c>null</c>).</summary>
    NotAContainer,
}

/// <summary>Classification of <see cref="JsonPatchErrorCode"/>.</summary>
public static class JsonPatchErrorCodeExtensions
{
    /// <summary>
    /// True when the code was found while applying the patch to the data: the document is well formed but does not fit
    /// the data it met (a conflict with the current state), as opposed to a malformed or refused document.
    /// </summary>
    public static bool IsApplyConflict(this JsonPatchErrorCode code)
        => code is JsonPatchErrorCode.PathNotFound
            or JsonPatchErrorCode.IndexOutOfRange
            or JsonPatchErrorCode.InvalidArrayIndex
            or JsonPatchErrorCode.NotAContainer;
}

/// <summary>
/// A refusal of a JSON Patch document. Carries where it happened — the zero-based operation index (-1 for the document
/// as a whole), the operation name and the pointer as the caller wrote them — and never a value from the document or the
/// data.
/// </summary>
/// <param name="OperationIndex">Zero-based index of the refused operation; -1 when the document as a whole is refused.</param>
/// <param name="Op">The operation's <c>op</c> as sent, when known.</param>
/// <param name="Path">The operation's <c>path</c> as sent, when known.</param>
/// <param name="Code">Why it was refused.</param>
public sealed record JsonPatchError(int OperationIndex, string? Op, string? Path, JsonPatchErrorCode Code)
{
    /// <summary>See <see cref="JsonPatchErrorCodeExtensions.IsApplyConflict"/>.</summary>
    public bool IsApplyConflict => Code.IsApplyConflict();
}

/// <summary>The outcome of reading or applying a JSON Patch document: a value, or the error that refused it.</summary>
/// <typeparam name="T">The value produced on success.</typeparam>
public sealed class JsonPatchResult<T> where T : class
{
    private JsonPatchResult(T? value, JsonPatchError? error)
    {
        Value = value;
        Error = error;
    }

    /// <summary>The value; set when <see cref="IsSuccess"/>.</summary>
    public T? Value { get; }

    /// <summary>The refusal; set when not <see cref="IsSuccess"/>.</summary>
    public JsonPatchError? Error { get; }

    /// <summary>True when there is no <see cref="Error"/>.</summary>
    public bool IsSuccess => Error is null;

    /// <summary>A successful outcome.</summary>
    public static JsonPatchResult<T> Ok(T value) => new(value, null);

    /// <summary>A refused outcome.</summary>
    public static JsonPatchResult<T> Fail(JsonPatchError error) => new(null, error);
}
