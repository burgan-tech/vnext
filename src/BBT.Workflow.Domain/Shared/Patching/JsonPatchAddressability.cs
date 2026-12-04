using BBT.Workflow.Definitions.Schemas;

namespace BBT.Workflow.Shared.Patching;

/// <summary>
/// The rule keys a JSON Patch is checked against for one caller (vnext#1233), all in rule-key form (dot path, no array
/// positions — <see cref="ExposurePath"/>).
/// </summary>
/// <param name="Hidden">Keys the caller may not see (<c>x-roles</c>).</param>
/// <param name="Masked">Keys the caller reads masked (<c>x-masking</c> it is not exempt from).</param>
/// <param name="Unwritable">Keys no patch may touch: <c>x-storage</c> files and <c>x-computed</c> fields.</param>
/// <param name="Sealed">Keys whose stored value is protected for some reader (<c>x-masking</c>, <c>x-encryption</c>): a
/// write of one is never deduplicated.</param>
public sealed record JsonPatchProtectedPaths(
    IReadOnlyCollection<string> Hidden,
    IReadOnlyCollection<string> Masked,
    IReadOnlyCollection<string> Unwritable,
    IReadOnlyCollection<string> Sealed)
{
    /// <summary>No rule: every operation is addressable, every write may be deduplicated.</summary>
    public static readonly JsonPatchProtectedPaths None = new([], [], [], []);
}

/// <summary>
/// "Addressability" (vnext#1233): which operations of a JSON Patch this caller may send, decided from the operations and
/// the schema's rules alone — before any instance data is read, so a refusal is the same whether or not the target
/// exists and says nothing about the data.
/// </summary>
/// <remarks>
/// <para>An operation's <c>path</c> is read as a rule key: its segments joined with dots, every all-digit segment and
/// <c>-</c> dropped as array positions. A path is checked as given and in that form (<see cref="ExposurePath.Forms"/>), so a
/// key whose name is all digits can only widen a refusal.</para>
/// <list type="bullet">
/// <item><b>Hidden</b>: refused when the target equals a hidden key, sits under one or is an ancestor of one. Every key of a
/// <c>value</c> sits under the target, so the ancestor rule covers them; appending an element to an array whose items carry
/// a hidden field is refused too (fail closed).</item>
/// <item><b>Masked</b>: writing the masked field itself is allowed; writing a strict ancestor — which would replace what the
/// caller was only shown masked — is refused.</item>
/// <item><b>Unwritable</b> (<c>x-storage</c>, <c>x-computed</c>): refused when related in any direction.</item>
/// <item><c>x-encryption</c> fields are writable: the write funnel seals or hashes what is written.</item>
/// </list>
/// </remarks>
public static class JsonPatchAddressability
{
    /// <summary>The first operation this caller may not send (<see cref="JsonPatchErrorCode.ProtectedField"/>), or null.</summary>
    public static JsonPatchError? FindRefused(JsonPatchDocument document, JsonPatchProtectedPaths paths)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(paths);

        foreach (var operation in document.Operations)
        {
            if (IsRefused(Forms(operation.Path), paths))
                return JsonPatchConventions.ErrorOf(operation, JsonPatchErrorCode.ProtectedField);
        }

        return null;
    }

    /// <summary>
    /// True when an operation writes, removes or replaces a value under a <see cref="JsonPatchProtectedPaths.Sealed"/> or
    /// <see cref="JsonPatchProtectedPaths.Masked"/> key, or an ancestor of one: such a write is never deduplicated, so a
    /// result equal to the stored data cannot confirm a guess of a value the caller does not read in clear.
    /// </summary>
    public static bool WritesProtectedValue(JsonPatchDocument document, JsonPatchProtectedPaths paths)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(paths);

        return document.Operations.Any(operation => Forms(operation.Path).Any(form =>
            paths.Sealed.Any(key => ExposurePath.IsRelated(form, key))
            || paths.Masked.Any(key => ExposurePath.IsRelated(form, key))));
    }

    /// <summary>The dot path of <paramref name="pointer"/> as given, and its rule key.</summary>
    internal static IReadOnlyList<string> Forms(JsonPointer pointer)
    {
        var given = string.Join('.', pointer.Segments);
        var ruleKey = string.Join('.', pointer.Segments.Where(segment => !IsPosition(segment)));
        return string.Equals(given, ruleKey, StringComparison.Ordinal)
            ? [given]
            : ExposurePath.Forms(given).Append(ruleKey).Distinct(StringComparer.Ordinal).ToList();
    }

    private static bool IsRefused(IReadOnlyList<string> forms, JsonPatchProtectedPaths paths)
        => forms.Any(form =>
            paths.Hidden.Any(key => ExposurePath.IsRelated(form, key))
            || paths.Unwritable.Any(key => ExposurePath.IsRelated(form, key))
            || paths.Masked.Any(key => key.StartsWith(form + ".", StringComparison.Ordinal)));

    private static bool IsPosition(string segment)
        => segment == "-" || (segment.Length > 0 && segment.All(char.IsAsciiDigit));
}
