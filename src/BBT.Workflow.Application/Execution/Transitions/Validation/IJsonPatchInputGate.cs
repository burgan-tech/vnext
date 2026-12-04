using BBT.Aether.Results;
using BBT.Workflow.Instances;

namespace BBT.Workflow.Execution.Validation;

/// <summary>
/// Decides whether the JSON Patch document of an <c>updateData</c> hop whose transition takes JSON Patch (vnext#1233) may
/// be applied, and prepares it for the write funnel. Two halves, so a refusal never depends on the instance data:
/// <see cref="ReadDocument"/> looks at the request alone; <see cref="PrepareAsync"/> adds the caller's field-security
/// rules from the master schema and the check of the result against the transition schema.
/// </summary>
/// <remarks>
/// Both halves memoize on the hop's <see cref="TransitionExecutionContext.Items"/>: the sync path validates and applies on
/// one context, so the apply reuses what validation prepared; a job re-entry or a retry starts from a fresh context and
/// prepares again — with the headers the job carries, so the same caller's rules.
/// </remarks>
public interface IJsonPatchInputGate
{
    /// <summary>
    /// The request-only checks, in this order: the kill switch (<c>Instance:100063</c>), the body (<c>Instance:100064</c>:
    /// the top-level array of the public transition endpoint, or the body a job re-entry carries; a retry carries none),
    /// the document itself (RFC 6902 structure, operation limit, pointer limits, refused operations), the camelCase
    /// key convention and the transition's <c>inputFormat.scope</c> (<c>Instance:100059</c>).
    /// </summary>
    /// <returns>The document; <c>null</c> for a retry without a body (the patch was applied when the hop first ran).</returns>
    Result<Shared.Patching.JsonPatchDocument?> ReadDocument(TransitionExecutionContext context);

    /// <summary>
    /// <see cref="ReadDocument"/>, then the caller's addressability over the master schema's rules
    /// (<c>Instance:100061</c>; <c>Instance:100065</c> when the master schema or the caller's plan cannot be read) and the
    /// patch the write funnel applies: its result check (the transition schema over what the caller sees of the result,
    /// <c>Instance:100059</c>) and whether its write may be deduplicated.
    /// </summary>
    /// <returns>The patch; <c>null</c> for a retry without a body.</returns>
    Task<Result<InstanceDataPatch?>> PrepareAsync(TransitionExecutionContext context, CancellationToken cancellationToken);

    /// <summary>
    /// Keeps the members of a master-schema refusal of the patched data that this caller may know about: an error on a
    /// key it cannot see, or one whose message names such a key, is dropped. Returns the refusal as
    /// <c>Instance:100059</c>, with what is left.
    /// </summary>
    Task<Error> FilterResultErrorAsync(
        TransitionExecutionContext context,
        Error masterSchemaError,
        CancellationToken cancellationToken);
}
