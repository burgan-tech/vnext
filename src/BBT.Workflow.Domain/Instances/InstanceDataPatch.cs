using System.Text.Json;
using BBT.Aether.Results;
using BBT.Workflow.Shared.Patching;

namespace BBT.Workflow.Instances;

/// <summary>
/// A JSON Patch write (RFC 6902, vnext#1233) handed to <see cref="IInstanceDataWriteService.AppendPatchAsync"/>: the
/// document, already parsed, put in the stored key form and checked against the caller's field-security plan, plus what
/// the caller decides about the result. The funnel applies it to the head it reads under the per-instance row lock —
/// the one place where the outcome is authoritative.
/// </summary>
public sealed class InstanceDataPatch
{
    /// <summary>Creates a patch write.</summary>
    /// <param name="document">The canonical document (<see cref="JsonPatchConventions.Canonicalize"/>).</param>
    public InstanceDataPatch(JsonPatchDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        Document = document;
    }

    /// <summary>The operations, in the stored key form.</summary>
    public JsonPatchDocument Document { get; }

    /// <summary>
    /// The patch writes a field the caller sees masked, or an <c>x-encryption</c> field: its write always makes a new
    /// version, even when the result equals the stored data, so whether a version appeared never tells the caller that
    /// a guessed value was the stored one.
    /// </summary>
    public bool NeverDeduplicate { get; init; }

    /// <summary>
    /// The caller's check of the patched data (the transition's schema over what the caller sees of it), run on the
    /// opened, hashed result just before the master schema. A failure refuses the write with that error.
    /// </summary>
    public Func<JsonElement, Result>? VerifyResult { get; init; }
}
