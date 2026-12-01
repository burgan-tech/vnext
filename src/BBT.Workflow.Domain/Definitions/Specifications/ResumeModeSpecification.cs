using BBT.Aether.Results;
using BBT.Workflow.Execution;

namespace BBT.Workflow.Definitions.Specifications;

/// <summary>
/// Specification for internal pipeline resume scenarios (SubFlow completion, workflow timeout, SubProcess wake).
/// This is a bypass specification that skips all other validations when applicable.
/// These scenarios use a virtual/empty transition key and are triggered internally by the system,
/// so state-machine and actor validations do not apply.
/// </summary>
/// <remarks>
/// The SubProcess wake (vnext#1259) is not an internal resume — it is admitted unconditionally and never re-enters an
/// owner's chain — but like the SubFlow resume it re-runs the automatic-transition step of the state the parent rests
/// in under an empty key, so the state-machine rules have no transition to check. The bypass is limited to that empty
/// key: the winner it hands off is an ordinary automatic transition of that state, built with fresh execution info, and
/// is validated in full on its own hop.
/// </remarks>
public sealed class ResumeModeSpecification : ITransitionSpecification
{
    /// <inheritdoc />
    /// <summary>
    /// Highest priority to execute first and potentially bypass all other specs.
    /// </summary>
    public int Priority => 10;

    /// <inheritdoc />
    /// <summary>
    /// Applicable when execution is resuming from SubFlow completion, triggered by workflow timeout, or a SubProcess wake.
    /// </summary>
    public bool IsApplicable(TransitionExecutionContext context)
        => context.Directives.IsInternalResume
           || context.Directives.IsTimeoutTransition
           || (context.Directives.IsSubProcessWake && string.IsNullOrEmpty(context.TransitionKey));

    /// <inheritdoc />
    /// <summary>
    /// Always returns Ok to bypass all validations.
    /// Internal pipeline resumes are system-triggered and require no external validation.
    /// </summary>
    public Result IsSatisfiedBy(TransitionExecutionContext context)
    {
        // Internal pipeline resume - skip all validations
        // This is a bypass specification - always returns Ok to short-circuit validation chain
        return Result.Ok();
    }
}
