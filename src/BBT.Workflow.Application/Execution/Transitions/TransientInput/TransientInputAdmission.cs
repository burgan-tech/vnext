using BBT.Aether.Results;
using BBT.Workflow.Execution.Transitions;
using BBT.Workflow.Scripting;

namespace BBT.Workflow.Execution;

/// <summary>
/// Takes a transition's declared <c>transientInput</c> (vnext#1237) out of the request at intake.
/// </summary>
public interface ITransientInputAdmission
{
    /// <summary>
    /// Refuses a request whose declared fields would escape extraction or be quoted by a schema message (a non-string
    /// value, a member spelled differently, a repeated member, an array on the path). Runs BEFORE the transition schema.
    /// No-op for a transition without the declaration.
    /// </summary>
    Result Check(TransitionExecutionContext context);

    /// <summary>
    /// Moves the declared values into <see cref="TransitionExecutionContext.TransientInput"/> and removes them from
    /// <see cref="TransitionExecutionContext.Data"/>, <see cref="TransitionExecutionContext.HopInput"/> and the raw request
    /// body (a client's request only: a runtime-produced payload leaves the outer request's raw body as it is). Runs AFTER the transition schema (which validates the whole body) and before anything reads the payload for
    /// storage: the master-schema preview, the x-storage swap, the record, the job payload. Idempotent; no-op for a
    /// transition without the declaration and for a request the parent relays to its active SubFlow (the leaf admits it).
    /// </summary>
    Result Admit(TransitionExecutionContext context);
}

/// <inheritdoc />
public sealed class TransientInputAdmission(IRequestRawBodyProvider rawBodyProvider) : ITransientInputAdmission
{
    /// <inheritdoc />
    public Result Check(TransitionExecutionContext context)
    {
        if (!Declares(context) || context.TransientInput is not null)
            return Result.Ok();

        return TransientInputExtractor.Check(context.DataElement, context.TransitionKey, context.Transition!.TransientInput!);
    }

    /// <inheritdoc />
    public Result Admit(TransitionExecutionContext context)
    {
        if (!Declares(context) || context.TransientInput is not null)
            return Result.Ok();

        var paths = context.Transition!.TransientInput!;
        var extraction = TransientInputExtractor.Extract(context.DataElement, context.TransitionKey, paths);
        if (!extraction.IsSuccess)
            return Result.Fail(extraction.Error);

        var admitted = extraction.Value;
        if (admitted.Changed)
        {
            context.Data = admitted.Payload;
            // `input` (declarative expressions) and the record read the same payload the pipeline stores.
            context.HopInput = admitted.Payload;
        }

        context.TransientInput = admitted.Values;
        // By name, whatever the payload held: the raw body is the client request's, which a SubFlow proxy shares. A payload
        // the runtime produced (a sub-instance start, a trigger task) has no raw body of its own — the one in scope belongs
        // to the outer request, whose fields are not this transition's to remove.
        if (!context.TrustedPayload)
            rawBodyProvider.RemoveRawBodyAttributePaths(paths);
        return Result.Ok();
    }

    private static bool Declares(TransitionExecutionContext context)
        => context.Transition?.HasTransientInput == true && !SubflowForwardRule.WillForward(context);
}
