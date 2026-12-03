using BBT.Aether.Results;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances;
using BBT.Workflow.Runtime;

namespace BBT.Workflow.Execution.Validation;

/// <summary>
/// Interface for transition validation operations within the execution pipeline using Result Pattern.
/// This service handles transition validation, rule execution, schema validation, and policy checks without throwing exceptions.
/// </summary>
public interface ITransitionValidationService
{
    /// <summary>
    /// Validates a transition execution context before pipeline execution using Result Pattern.
    /// Returns Result.Ok() if all validations pass, or Result.Fail() with detailed error information on failure.
    /// </summary>
    /// <param name="context">The transition execution context containing all necessary data</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation</param>
    /// <returns>Result indicating validation success or failure with detailed error information</returns>
    /// <remarks>
    /// This method performs validation steps using Result pattern:
    /// 1. Checks if the instance can execute the transition based on policies (returns Result with rule error details)
    /// 2. Validates input data against the transition's schema if present (returns Result with field-level validation errors)
    /// All validations use Result pattern and provide detailed error information for client consumption.
    /// </remarks>
    Task<Result> ValidateAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates only the request payload against the transition's JSON schema (if any).
    /// Runs at request intake points (HTTP transition, instance start, async accept, event
    /// delivery via the command app service) — system-generated hops (auto-chain, background
    /// job re-entry, subflow resume, scheduled/timeout fires) accept their data as already
    /// validated and never re-run schema validation.
    /// </summary>
    /// <param name="context">The transition execution context containing the request payload</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation</param>
    /// <returns>Result indicating validation success or failure with field-level error details</returns>
    Task<Result> ValidateSchemaAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates only the state-machine execution policy (specifications: state availability,
    /// actor authorization, well-known/shared transition gates, SubFlow bypass). Runs on every
    /// pipeline hop — including auto-chain iterations — because the current state changes
    /// between hops, unlike the schema which is fixed per request.
    /// </summary>
    /// <param name="context">The transition execution context</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation</param>
    /// <returns>Result indicating validation success or failure with rule error details</returns>
    Task<Result> ValidatePolicyAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates a start transition for a new instance before persistence using Result Pattern.
    /// This method is used during instance creation to validate the start transition before the instance is persisted.
    /// Returns Result.Ok() if all validations pass, or Result.Fail() with detailed error information on failure.
    /// </summary>
    /// <param name="workflow">The workflow definition</param>
    /// <param name="instance">The instance that will be persisted (not yet persisted)</param>
    /// <param name="transition">The start transition to validate</param>
    /// <param name="data">The input data/attributes for the transition</param>
    /// <param name="runtimeInfoProvider">Runtime information provider for domain and version</param>
    /// <param name="headers">Optional request headers</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation</param>
    /// <returns>Result indicating validation success or failure with detailed error information</returns>
    /// <remarks>
    /// This method performs the same validation as ValidateAsync but is specifically designed for start transitions
    /// where the instance has not yet been persisted. It constructs a TransitionExecutionContext internally and
    /// reuses the existing validation logic to ensure consistency.
    /// </remarks>
    Task<Result> ValidateStartTransitionAsync(
        Definitions.Workflow workflow,
        Instance instance,
        Transition transition,
        object? data,
        IRuntimeInfoProvider runtimeInfoProvider,
        IReadOnlyDictionary<string, string?>? headers = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="ValidateStartTransitionAsync"/>, returning the start payload as the validation admitted it: without the
    /// start transition's <c>transientInput</c> fields (vnext#1237), which come back separately. The start path continues
    /// with this payload — the x-storage swap, the instance row, the start mapping and the start hop never see the fields.
    /// </summary>
    /// <param name="request">The start to validate.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<Result<StartPayloadAdmission>> ValidateStartTransitionPayloadAsync(
        StartPayloadValidation request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Validates trigger type rules and execution context.
    /// Checks actor permissions, chain depth, and scheduled transition behavior.
    /// </summary>
    /// <param name="context">The transition execution context</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Result indicating validation success or failure</returns>
    /// <remarks>
    /// This method validates:
    /// - Actor permissions based on trigger type (User for Manual, System for others)
    /// - Chain depth limits for Automatic transitions
    /// - Scheduled transition skip logic based on IsReentry flag
    /// Returns Result.Ok() if valid, or Result.Fail() with specific error details
    /// </remarks>
    Task<Result> ValidateTriggerTypeAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>A start payload to validate and admit (vnext#1237).</summary>
/// <param name="Workflow">The workflow definition.</param>
/// <param name="Instance">The instance being created.</param>
/// <param name="Transition">The start transition.</param>
/// <param name="Data">The start payload as sent.</param>
/// <param name="RuntimeInfoProvider">Runtime information for the validation context.</param>
/// <param name="Headers">The request headers.</param>
/// <param name="TrustedPayload">
/// The runtime produced the payload (a sub-instance start, a trigger task): the raw body in scope is an outer request's and
/// is left as it is.
/// </param>
public sealed record StartPayloadValidation(
    Definitions.Workflow Workflow,
    Instance Instance,
    Transition Transition,
    object? Data,
    IRuntimeInfoProvider RuntimeInfoProvider,
    IReadOnlyDictionary<string, string?>? Headers = null,
    bool TrustedPayload = false);

/// <summary>The start payload as validation admitted it (vnext#1237).</summary>
/// <param name="Data">The payload the start continues with — the transient fields removed when the start transition declares them.</param>
/// <param name="TransientInput">The extracted values; null when the start transition declares none.</param>
public sealed record StartPayloadAdmission(object? Data, TransientInputValues? TransientInput);
