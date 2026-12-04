using System.Text.Json;
using BBT.Aether.Results;
using BBT.Workflow.Definitions;
using BBT.Workflow.Shared;

namespace BBT.Workflow.Logging;

/// <summary>
/// Domain-specific error factory for workflow operations.
/// Provides strongly-typed error creation with workflow-specific error codes.
/// </summary>
public static class WorkflowErrors
{
    #region Instance Errors
    
    /// <summary>
    /// Active instance already exists with the given key (strict idempotency check).
    /// Used for service-to-service calls to prevent false positive correlations.
    /// </summary>
    /// <param name="instanceId">The ID of the existing active instance.</param>
    /// <param name="key">The key of the existing active instance (optional).</param>
    public static Error ActiveInstanceAlreadyExists(Guid instanceId, string? key)
        => Error.Conflict(
            WorkflowErrorCodes.ActiveInstanceAlreadyExists,
            $"An active instance already exists with {(key != null ? $"key '{key}'" : $"id '{instanceId}'")}",
            target: key ?? instanceId.ToString());

    /// <summary>
    /// Instance was not found by ID or key.
    /// </summary>
    public static Error InstanceNotFound(string instanceIdentifier)
        => Error.NotFound(
            WorkflowErrorCodes.NotFoundInstanceData,
            $"Instance \"{instanceIdentifier}\" not found",
            target: instanceIdentifier);

    /// <summary>
    /// No unresolved incident on the instance. Expected whenever the incident was resolved between a
    /// state poll and the follow-up read of the <c>incident.active</c> link.
    /// </summary>
    public static Error ActiveIncidentNotFound(string instanceIdentifier)
        => Error.NotFound(
            WorkflowErrorCodes.ActiveIncidentNotFound,
            $"Instance \"{instanceIdentifier}\" has no active incident",
            target: instanceIdentifier);

    /// <summary>
    /// The task journal row does not exist or belongs to a different instance than the one in the
    /// route — the actions function never serves a task across instances.
    /// </summary>
    public static Error InstanceTaskNotFound(Guid taskId, string instanceIdentifier)
        => Error.NotFound(
            WorkflowErrorCodes.InstanceTaskNotFound,
            $"Task \"{taskId}\" not found for instance \"{instanceIdentifier}\"",
            target: taskId.ToString());

    /// <summary>
    /// The actions function needs the owning task journal row id as a query parameter.
    /// </summary>
    public static Error InstanceTaskIdRequired()
        => Error.Validation(
            WorkflowErrorCodes.InstanceTaskIdRequired,
            "Query parameter \"taskId\" is required and must be a task journal row id (GUID) from the tasks function",
            target: "taskId");
    
    /// <summary>
    /// Creates an error when instance data for a specific version is not found.
    /// </summary>
    /// <param name="key">The key of the instance.</param>
    /// <param name="version">The version that was not found.</param>
    public static Error InstanceDataNotFound(string key, string version)
        => Error.NotFound(
            WorkflowErrorCodes.NotFoundInstanceData,
            $"Instance data not found for key {key} and version {version}",
            target: $"{key}@{version}");

    /// <summary>
    /// The data row addressed by the data-history row read does not exist or belongs to a different instance than
    /// the one in the route — a data row is never served across instances.
    /// </summary>
    /// <param name="rowId">The requested data row id.</param>
    /// <param name="instanceIdentifier">The instance id or key from the route.</param>
    public static Error InstanceDataRowNotFound(Guid rowId, string instanceIdentifier)
        => Error.NotFound(
            WorkflowErrorCodes.NotFoundInstanceData,
            $"Data row \"{rowId}\" not found for instance \"{instanceIdentifier}\"",
            target: rowId.ToString());

    #endregion

    #region Workflow Definition Errors

    /// <summary>
    /// Creates an error when a workflow version already exists (conflict).
    /// </summary>
    public static Error WorkflowVersionConflict()
        => Error.Conflict(
            WorkflowErrorCodes.ConflictWorkflow,
            "A record with the same version already exists.");

    /// <summary>
    /// Workflow state was not found.
    /// </summary>
    /// <param name="stateKey">The key of the state.</param>
    /// <param name="workflowKey">The key of the workflow.</param>
    public static Error StateNotFound(string stateKey, string workflowKey)
        => Error.NotFound(
            WorkflowErrorCodes.RuntimeSchemaInvalidState,
            $"State \"{stateKey}\" not found in workflow \"{workflowKey}\"",
            target: stateKey);

    /// <summary>
    /// Workflow state is invalid for the operation.
    /// </summary>
    public static Error InvalidState(string transition, string? fromState = "N/A", string? currentState = "N/A")
        => Error.Validation(
            WorkflowErrorCodes.InvalidState,
            $"Transition \"{transition}\" is not valid for the current state. Expected state: {fromState}, Current state: {currentState}",
            target: transition);

    #endregion

    #region Transition Errors

    /// <summary>
    /// Transition is not authorized for the execution context.
    /// </summary>
    public static Error TransitionUnauthorized(string transitionKey, TriggerType triggerType,
        ExecutionActor executionActor)
        => Error.Forbidden(
            WorkflowErrorCodes.UnauthorizedTransition,
            $"Transition '{transitionKey}' with trigger type '{triggerType}' cannot be executed by '{executionActor}' context");

    /// <summary>
    /// No automatic transition succeeded.
    /// </summary>
    public static Error AutoTransitionFailed(Guid instanceId, string workflow)
        => Error.Validation(
            WorkflowErrorCodes.AutoTransitionFailed,
            $"No automatic transition succeeded for InstanceId={instanceId} in Workflow={workflow}",
            target: instanceId.ToString());

    /// <summary>
    /// Automatic transition condition was not met.
    /// This is not an error in multi-auto-transition scenarios, just means this specific transition cannot proceed.
    /// </summary>
    public static Error AutoTransitionConditionNotMet(string transitionKey, string? reason = null)
        => Error.Validation(
            WorkflowErrorCodes.AutoTransitionConditionNotMet,
            $"Auto-transition \"{transitionKey}\" condition not met" + (reason != null ? $": {reason}" : ""),
            target: transitionKey);

    /// <summary>
    /// Transition chain depth exceeded the maximum allowed limit.
    /// This prevents infinite loops in automatic transition chains.
    /// </summary>
    /// <param name="currentDepth">The current chain depth.</param>
    /// <param name="maxDepth">The maximum allowed chain depth.</param>
    /// <param name="transitionKey">The transition key that exceeded the limit.</param>
    public static Error TransitionChainDepthExceeded(int currentDepth, int maxDepth, string? transitionKey = null)
        => Error.Validation(
            WorkflowErrorCodes.TransitionChainDepthExceeded,
            $"Transition chain depth limit exceeded ({currentDepth}/{maxDepth})" +
            (string.IsNullOrEmpty(transitionKey) ? "" : $" for transition '{transitionKey}'"),
            target: transitionKey);

    /// <summary>
    /// Invalid actor for manual transition (requires User actor).
    /// </summary>
    /// <param name="instanceId">The instance ID.</param>
    /// <param name="actor">The current actor that is invalid.</param>
    public static Error InvalidActorForManualTransition(Guid instanceId, ExecutionActor actor)
        => Error.Validation(
            WorkflowErrorCodes.UnauthorizedTransition,
            $"Manual transitions require User actor. Current actor: {actor}",
            target: instanceId.ToString());

    /// <summary>
    /// Invalid actor for automatic transition (requires System actor).
    /// </summary>
    /// <param name="instanceId">The instance ID.</param>
    /// <param name="actor">The current actor that is invalid.</param>
    public static Error InvalidActorForAutomaticTransition(Guid instanceId, ExecutionActor actor)
        => Error.Validation(
            WorkflowErrorCodes.UnauthorizedTransition,
            $"Automatic transitions require System actor. Current actor: {actor}",
            target: instanceId.ToString());

    /// <summary>
    /// Invalid actor for scheduled transition (requires System actor).
    /// </summary>
    /// <param name="instanceId">The instance ID.</param>
    /// <param name="actor">The current actor that is invalid.</param>
    public static Error InvalidActorForScheduledTransition(Guid instanceId, ExecutionActor actor)
        => Error.Validation(
            WorkflowErrorCodes.UnauthorizedTransition,
            $"Scheduled transitions require System actor. Current actor: {actor}",
            target: instanceId.ToString());

    /// <summary>
    /// Invalid actor for event transition (requires System actor).
    /// </summary>
    /// <param name="instanceId">The instance ID.</param>
    /// <param name="actor">The current actor that is invalid.</param>
    public static Error InvalidActorForEventTransition(Guid instanceId, ExecutionActor actor)
        => Error.Validation(
            WorkflowErrorCodes.UnauthorizedTransition,
            $"Event transitions can only be triggered by the event subsystem. Current actor: {actor}",
            target: instanceId.ToString());

    /// <summary>
    /// Transition is not available in the current state.
    /// </summary>
    /// <param name="transitionKey">The transition key that is not available.</param>
    /// <param name="currentState">The current state key.</param>
    public static Error TransitionNotAvailableInCurrentState(string transitionKey, string currentState)
        => Error.Validation(
            WorkflowErrorCodes.TransitionNotAvailableInCurrentState,
            $"Transition '{transitionKey}' is not available in current state '{currentState}'",
            target: transitionKey);

    /// <summary>
    /// Shared transition is not available in the current state.
    /// </summary>
    /// <param name="transitionKey">The shared transition key.</param>
    /// <param name="currentState">The current state key.</param>
    public static Error SharedTransitionNotAvailableInState(string transitionKey, string currentState)
        => Error.Validation(
            WorkflowErrorCodes.SharedTransitionNotAvailableInState,
            $"Shared transition '{transitionKey}' is not available in state '{currentState}'. Check AvailableIn configuration.",
            target: transitionKey);

    /// <summary>
    /// A well-known workflow-level transition (cancel / updateData / exit) was requested from a state its
    /// <c>availableIn</c> list does not cover.
    /// </summary>
    public static Error WellKnownTransitionNotAvailableInState(string transitionKey, string currentState)
        => Error.Validation(
            WorkflowErrorCodes.WellKnownTransitionNotAvailableInState,
            $"Transition '{transitionKey}' is not available in state '{currentState}'. Check AvailableIn configuration.",
            target: transitionKey);

    /// <summary>
    /// The transition declares rule-based schemas and none of them matched the instance.
    /// </summary>
    public static Error TransitionSchemaNotMatched(string transitionKey)
        => Error.Validation(
            WorkflowErrorCodes.TransitionSchemaNotMatched,
            $"Transition '{transitionKey}' declares rule-based schemas and none of them matches the instance.",
            target: transitionKey);

    /// <summary>
    /// When the instance has an active SubFlow, a shared transition's target must be $self so the state does not change.
    /// </summary>
    /// <param name="transitionKey">The shared transition key.</param>
    /// <param name="currentTarget">The transition's target value (must be $self).</param>
    public static Error SharedTransitionTargetMustBeSelfWhenInSubFlow(string transitionKey, string currentTarget)
        => Error.Validation(
            WorkflowErrorCodes.SharedTransitionTargetMustBeSelfWhenInSubFlow,
            $"Shared transition '{transitionKey}' cannot be executed while in active SubFlow with target '{currentTarget}'. Target must be '$self'.",
            target: transitionKey);

    /// <summary>
    /// StartTransition can only be executed from Initial state.
    /// </summary>
    /// <param name="instanceId">The instance ID.</param>
    /// <param name="currentStateKey">The current state key.</param>
    /// <param name="currentStateType">The current state type.</param>
    public static Error StartTransitionNotFromInitialState(Guid instanceId, string currentStateKey, StateType currentStateType)
        => Error.Validation(
            WorkflowErrorCodes.StartTransitionNotFromInitialState,
            $"Start transition can only be executed from Initial state. Instance {instanceId} is currently in state '{currentStateKey}' (Type: {currentStateType})",
            target: instanceId.ToString());

    #endregion

    #region Task Errors

    /// <summary>
    /// Task headers conversion to dictionary failed.
    /// </summary>
    public static Error TaskHeadersConversionFailed(string taskKey, string reason)
        => Error.Validation(
            WorkflowErrorCodes.TaskHeadersConversionFailed,
            $"Failed to convert headers to dictionary for task '{taskKey}': {reason}",
            target: taskKey);

    #endregion

    #region Timeout Errors

    /// <summary>
    /// Workflow timeout configuration is missing.
    /// </summary>
    /// <param name="workflowKey">The key of the workflow with missing timeout config.</param>
    public static Error TimeoutConfigMissing(string workflowKey)
        => Error.Validation(
            WorkflowErrorCodes.TimeoutConfigMissing,
            $"Timeout configuration is missing for workflow '{workflowKey}'",
            target: workflowKey);

    #endregion

    #region Configuration Errors

    /// <summary>
    /// Configuration is invalid or not found.
    /// </summary>
    public static Error ConfigInvalid(Guid instanceId, string state)
        => Error.Validation(
            WorkflowErrorCodes.ConfigInvalid,
            $"Configuration not found for state {state} on instance {instanceId}",
            target: instanceId.ToString());

    #endregion
    
    #region Schema Errors

    /// <summary>
    /// Creates an error when schema is not configured in runtime options.
    /// </summary>
    /// <param name="schemaKey">The schema key that is not configured.</param>
    public static Error SchemaNotConfigured(string schemaKey)
        => Error.Validation(
            WorkflowErrorCodes.InvalidSchema,
            $"Schema '{schemaKey}' is not configured in runtime options",
            target: schemaKey);

    /// <summary>
    /// Failed to acquire distributed lock for schema migration.
    /// Another instance is already migrating this schema.
    /// </summary>
    /// <param name="schemaName">The name of the schema that could not be locked.</param>
    public static Error SchemaMigrationLockFailed(string schemaName)
        => Error.Conflict(
            WorkflowErrorCodes.ConflictWorkflow,
            $"Schema '{schemaName}' is already being migrated by another instance",
            target: schemaName);

    #endregion

    #region Domain Errors

    /// <summary>
    /// Domain validation failed.
    /// </summary>
    /// <param name="domain">The domain name that failed validation.</param>
    /// <param name="reason">The reason for the validation failure.</param>
    public static Error DomainValidationFailed(string domain, string reason)
        => Error.Validation(
            WorkflowErrorCodes.NotFoundDomain,
            $"Domain validation failed: {reason}",
            target: domain);

    #endregion

    #region Lock Errors

    /// <summary>
    /// Failed to acquire distributed lock for instance.
    /// </summary>
    /// <param name="instanceId">The ID of the instance that could not be locked.</param>
    public static Error InstanceLockConflict(Guid instanceId)
        => Error.Conflict(
            WorkflowErrorCodes.ConflictWorkflow,
            "Failed to acquire lock for instance",
            target: instanceId.ToString());

    /// <summary>
    /// A <c>history: none</c> parent started a SubFlow child whose definition keeps full history (vnext#1006).
    /// </summary>
    public static Error HistoryNoneSubFlowChildNotEligible(string childFlow, string childVersion, string? parentFlow)
        => Error.Validation(
            WorkflowErrorCodes.HistoryNoneSubFlowChildNotEligible,
            $"SubFlow '{childFlow}@{childVersion}' cannot start under parent '{parentFlow}' with history 'none': the child definition must also declare history 'none'",
            target: childFlow);

    /// <summary>
    /// Retry is not available for an instance of a <c>history: none</c> flow (vnext#1006).
    /// </summary>
    public static Error HistoryNoneRetryNotSupported(Guid instanceId, string flow)
        => Error.Conflict(
            WorkflowErrorCodes.HistoryNoneRetryNotSupported,
            $"Instance {instanceId} of flow '{flow}' runs with history 'none'; retry needs the transition history that such a flow never writes",
            target: instanceId.ToString());

    /// <summary>
    /// A <c>history: none</c> stage came to rest at a non-Finish state (vnext#1006).
    /// </summary>
    public static Error HistoryNoneNotTerminal(Guid instanceId, string state)
        => Error.Validation(
            WorkflowErrorCodes.HistoryNoneNotTerminal,
            $"Instance {instanceId} runs with history 'none' and came to rest at non-Finish state '{state}'; a one-shot flow must reach a Finish state",
            target: state);

    /// <summary>
    /// A client body writes the array at <paramref name="path"/>, whose elements carry fields this caller cannot see or sees
    /// masked (vnext#1261). An array is replaced whole on write, so the write would overwrite them in every element. The
    /// message names the array only — never which element fields are hidden.
    /// </summary>
    public static Error ProtectedArrayWriteRefused(string path)
        => Error.Validation(
            WorkflowErrorCodes.ProtectedArrayWriteRefused,
            $"The request writes \"{path}\", whose elements carry fields this caller cannot see or sees masked; an array is " +
            "replaced whole when it is written, so this would overwrite them. Change it through a transition with a mapping, " +
            "or as a caller that sees every element field.",
            target: path);

    /// <summary>
    /// The request body is a JSON <paramref name="kind"/>, not an object, and the transition has no mapping that turns
    /// it into one. Instance data is a JSON object a body is merged into key by key; a non-object body would replace the
    /// whole document. The message names the JSON kind only, never the value.
    /// </summary>
    public static Error InstanceDataNotAnObject(JsonValueKind kind)
        => Error.Validation(
            WorkflowErrorCodes.InstanceDataNotAnObject,
            $"The request body is a JSON {DescribeKind(kind)}, but instance data is a JSON object that a body is merged " +
            "into key by key. Send the values inside an object, or use a transition with a mapping that builds the object it writes.",
            target: "attributes");

    /// <summary>
    /// The request body itself (not its <c>attributes</c>) is a JSON <paramref name="kind"/> and no
    /// <c>x-vnext-payload-mode: raw</c> header says it is a free-form body. It is neither a standard payload
    /// (<c>{ "attributes": … }</c>) nor a business object, so it cannot be bound.
    /// </summary>
    public static Error RequestBodyNotAnObject(JsonValueKind kind)
        => Error.Validation(
            WorkflowErrorCodes.InstanceDataNotAnObject,
            $"The request body is a JSON {DescribeKind(kind)}. Send a JSON object (the data itself, or a standard payload " +
            "{ \"attributes\": { … } }); a transition with a mapping takes a non-object body with the header " +
            "'x-vnext-payload-mode: raw'.",
            target: "body");

    /// <summary>
    /// Task <paramref name="taskKey"/> returned a JSON <paramref name="kind"/> as the data to write. Instance data is a JSON
    /// object every write is merged into; a non-object output would have replaced the whole document. The task fails
    /// (its error boundary decides what happens next); the value is never echoed.
    /// </summary>
    public static Error TaskOutputNotAnObject(string taskKey, JsonValueKind kind)
        => Error.Validation(
            WorkflowErrorCodes.InstanceDataNotAnObject,
            $"Task \"{taskKey}\" returned a JSON {DescribeKind(kind)} as its data output, but instance data is a JSON object " +
            "that every write is merged into key by key. The task's output (or its mapping's) must be an object.",
            target: taskKey);

    /// <summary>
    /// The mapping of transition <paramref name="transitionKey"/> returned a JSON <paramref name="kind"/> as the data to
    /// write. Instance data is a JSON object every write is merged into; a non-object would have replaced the whole
    /// document. The mapping fails (a start answers 400, a transition hop fails its step); the value is never echoed.
    /// </summary>
    public static Error MappingOutputNotAnObject(string transitionKey, JsonValueKind kind)
        => Error.Validation(
            WorkflowErrorCodes.InstanceDataNotAnObject,
            $"The mapping of transition \"{transitionKey}\" returned a JSON {DescribeKind(kind)}, but instance data is a JSON " +
            "object that every write is merged into key by key. The mapping must return an object.",
            target: transitionKey);

    /// <summary>
    /// A JSON Patch document refused before or while applying it (vnext#1233). The message names the operation (index, op
    /// and path as sent) and why; never a value from the document or the data. Apply conflicts answer 409
    /// (<see cref="WorkflowErrorCodes.JsonPatchConflict"/>), field-security refusals 400
    /// (<see cref="WorkflowErrorCodes.JsonPatchProtectedField"/>), everything else 400
    /// (<see cref="WorkflowErrorCodes.JsonPatchInvalid"/>).
    /// </summary>
    public static Error JsonPatchRefused(Shared.Patching.JsonPatchError error)
    {
        ArgumentNullException.ThrowIfNull(error);

        var where = error.OperationIndex < 0
            ? "The JSON Patch document"
            : $"JSON Patch operation {error.OperationIndex}" +
              (error.Op is null ? string.Empty : $" ({error.Op}{(error.Path is null ? string.Empty : $" {error.Path}")})");
        var message = $"{where} was refused: {DescribeJsonPatchError(error.Code)}";
        var target = error.Path ?? (error.OperationIndex < 0 ? "body" : $"/{error.OperationIndex}");

        if (error.Code == Shared.Patching.JsonPatchErrorCode.ProtectedField)
            return Error.Validation(WorkflowErrorCodes.JsonPatchProtectedField, message, target);
        return error.IsApplyConflict
            ? Error.Conflict(WorkflowErrorCodes.JsonPatchConflict, message, target)
            : Error.Validation(WorkflowErrorCodes.JsonPatchInvalid, message, target);
    }

    /// <summary>The request says <c>application/json-patch+json</c> to a transition that reads a merge body (415).</summary>
    public static Error JsonPatchMediaNotSupported(string transitionKey)
        => Error.NotSupported(
            WorkflowErrorCodes.JsonPatchMediaNotSupported,
            $"Transition \"{transitionKey}\" reads a JSON object merged into the instance data, not a JSON Patch document; " +
            "send it as application/json.",
            target: "Content-Type");

    /// <summary>JSON Patch input is switched off in this environment (400); the body is never read as a merge instead.</summary>
    public static Error JsonPatchInputDisabled(string transitionKey)
        => Error.Validation(
            WorkflowErrorCodes.JsonPatchInputDisabled,
            $"Transition \"{transitionKey}\" takes a JSON Patch document, but JSON Patch input is switched off in this " +
            "environment.",
            target: "body");

    /// <summary>
    /// The transition takes JSON Patch, but the request does not carry a JSON Patch document as the top-level JSON array
    /// body of the public transition endpoint (400).
    /// </summary>
    public static Error JsonPatchBodyRequired(string transitionKey)
        => Error.Validation(
            WorkflowErrorCodes.JsonPatchBodyRequired,
            $"Transition \"{transitionKey}\" takes a JSON Patch document (RFC 6902): send the array of operations itself as " +
            "the request body of PATCH …/transitions/{transitionKey}, not inside an envelope, with the raw payload header, " +
            "or through another caller.",
            target: "body");

    /// <summary>
    /// A retry of a hop whose transition takes JSON Patch carries a body (400). The patch was applied when the hop first
    /// ran — a body would be applied a second time — so the retry continues the hop without one.
    /// </summary>
    public static Error JsonPatchRetryBodyRefused(string transitionKey)
        => Error.Validation(
            WorkflowErrorCodes.JsonPatchBodyRequired,
            $"Transition \"{transitionKey}\" takes a JSON Patch document, and its patch was applied when the hop ran: " +
            "retry it without a body.",
            target: "body");

    /// <summary>
    /// The workflow declares a master schema that cannot be read now, so the field-security rules a JSON Patch is checked
    /// against are unknown (503). The patch is refused, never applied unchecked.
    /// </summary>
    public static Error JsonPatchSchemaUnavailable(string transitionKey)
        => Error.Transient(
            WorkflowErrorCodes.JsonPatchSchemaUnavailable,
            $"Transition \"{transitionKey}\" takes a JSON Patch document, and the workflow's master schema cannot be read " +
            "now; retry later.",
            target: "schema");

    /// <summary>
    /// The write funnel could not apply a JSON Patch for a reason that is not the patch's (503): nothing was written and
    /// the instance is not faulted. The cause is logged, never put in the answer.
    /// </summary>
    public static Error JsonPatchApplyFailed(string transitionKey)
        => Error.Transient(
            WorkflowErrorCodes.JsonPatchApplyFailed,
            $"Transition \"{transitionKey}\" could not apply its JSON Patch document now; nothing was changed. Retry later.",
            target: "body");

    /// <summary>
    /// The patched instance data does not satisfy a schema (400): the transition's schema over what the caller sees of
    /// the result, or the master schema at the apply. <paramref name="validationErrors"/> name members, never values; the
    /// caller decides which of them it may see.
    /// </summary>
    public static Error JsonPatchResultInvalid(
        string transitionKey,
        IList<System.ComponentModel.DataAnnotations.ValidationResult> validationErrors)
        => Error.Validation(
            WorkflowErrorCodes.JsonPatchInvalid,
            $"The JSON Patch document of transition \"{transitionKey}\" was refused: the patched data does not satisfy the schema.",
            validationErrors,
            target: "body");

    /// <summary>What a <see cref="Shared.Patching.JsonPatchErrorCode"/> means, in a sentence.</summary>
    internal static string DescribeJsonPatchError(Shared.Patching.JsonPatchErrorCode code) => code switch
    {
        Shared.Patching.JsonPatchErrorCode.NotAnArray => "a JSON Patch document is a JSON array of operations.",
        Shared.Patching.JsonPatchErrorCode.TooManyOperations => "it carries more operations than this environment allows.",
        Shared.Patching.JsonPatchErrorCode.OperationNotAnObject => "an operation is a JSON object.",
        Shared.Patching.JsonPatchErrorCode.DuplicateMember => "a member name is repeated in the operation or inside its value.",
        Shared.Patching.JsonPatchErrorCode.MissingOp => "the operation has no \"op\".",
        Shared.Patching.JsonPatchErrorCode.MissingPath => "the operation has no \"path\".",
        Shared.Patching.JsonPatchErrorCode.MissingValue => "add and replace need a \"value\" (null is a value).",
        Shared.Patching.JsonPatchErrorCode.InvalidMemberType => "\"op\" and \"path\" are JSON strings.",
        Shared.Patching.JsonPatchErrorCode.UnknownOperation => "\"op\" is not a JSON Patch operation.",
        Shared.Patching.JsonPatchErrorCode.UnsupportedOperation => "only add, remove and replace are accepted.",
        Shared.Patching.JsonPatchErrorCode.InvalidPointer => "\"path\" is not a JSON Pointer (RFC 6901).",
        Shared.Patching.JsonPatchErrorCode.PointerTooLong => "\"path\" is longer than 1 KiB.",
        Shared.Patching.JsonPatchErrorCode.PointerTooDeep => "\"path\" has more than 32 segments.",
        Shared.Patching.JsonPatchErrorCode.RootPointer => "the whole document (\"\") cannot be a target; instance data is always an object.",
        Shared.Patching.JsonPatchErrorCode.NonCanonicalSegment => "instance data keys are camelCase; write each path segment in that form.",
        Shared.Patching.JsonPatchErrorCode.CollidingKeys => "two keys of one object in \"value\" are the same once camelCased.",
        Shared.Patching.JsonPatchErrorCode.OutOfScope => "the path is not inside the transition's declared scope.",
        Shared.Patching.JsonPatchErrorCode.ProtectedField => "this caller may not write that field through a patch.",
        Shared.Patching.JsonPatchErrorCode.PathNotFound => "the target, or for add its parent, does not exist.",
        Shared.Patching.JsonPatchErrorCode.IndexOutOfRange => "the array position is out of range.",
        Shared.Patching.JsonPatchErrorCode.InvalidArrayIndex => "an array position is a number without leading zeros, or \"-\" for add.",
        Shared.Patching.JsonPatchErrorCode.NotAContainer => "the path goes through a value that is not an object or an array.",
        _ => "it is not accepted."
    };

    /// <summary>"array", "string", "number", "boolean", "null" — the JSON name of <paramref name="kind"/>.</summary>
    internal static string DescribeKind(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Array => "array",
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Object => "object",
        _ => "null"
    };

    /// <summary>
    /// A request introduced a value carrying the reserved <c>ENCRYPTED:AES256:</c> prefix at <paramref name="path"/>
    /// that is not the token already stored there. The value is never echoed.
    /// </summary>
    public static Error EncryptedValueReserved(string path)
        => Error.Validation(
            WorkflowErrorCodes.EncryptedValueReserved,
            $"The value at \"{path}\" carries a reserved x-encryption prefix (\"ENCRYPTED:AES256:\" or \"HASHED:\"); only the value already stored at that path may be sent back",
            target: path);

    /// <summary>
    /// An <c>x-encryption.type: "encrypt"</c> value of the instance cannot be decrypted with this host's keyring,
    /// so the engine refuses to run on it (it would act on the token string). Transient: nothing is written, the
    /// instance is not faulted, and restoring the key recovers it.
    /// </summary>
    public static Error EncryptionKeyUnavailable(Guid instanceId, string path)
        => Error.Transient(
            WorkflowErrorCodes.EncryptionKeyUnavailable,
            $"An encrypted field of instance \"{instanceId}\" cannot be decrypted (path \"{path}\"); its key is not available on this host",
            target: instanceId.ToString());

    /// <summary>The binding holding <c>x-storage</c> files is unavailable; transient, nothing was persisted.</summary>
    public static Error FileStoreUnavailable(string component)
        => Error.Transient(
            WorkflowErrorCodes.FileStoreUnavailable,
            $"File store \"{component}\" is unavailable; the request was not applied and can be retried",
            target: component);

    /// <summary>An <c>x-storage</c> node is malformed or references a file not stored at that path.</summary>
    public static Error FileReferenceInvalid(string path, string reason)
        => Error.Validation(
            WorkflowErrorCodes.FileReferenceInvalid,
            $"The file at \"{path}\" is invalid: {reason}",
            target: path);

    /// <summary>The master schema could not be resolved, so the x-storage paths of the request are unknown.</summary>
    public static Error FileSchemaUnavailable(string schemaKey)
        => Error.Transient(
            WorkflowErrorCodes.FileSchemaUnavailable,
            $"Master schema \"{schemaKey}\" could not be resolved; the request may carry x-storage files and was not applied, it can be retried",
            target: schemaKey);

    /// <summary>The requested flow version is published but above the flow's activation ceiling (default version).</summary>
    public static Error FlowVersionNotActivated(string domain, string flow, string requested, string effectiveDefault)
        => Error.NotFound(
            WorkflowErrorCodes.FlowVersionNotActivated,
            $"Version \"{requested}\" of flow \"{domain}/{flow}\" is published but not activated; pass the exact version or move the default (current default: \"{effectiveDefault}\")",
            target: $"{domain}/{flow}@{requested}");

    /// <summary>The flow's registered default version pointer does not resolve to a published version.</summary>
    public static Error FlowDefaultVersionInvalid(string domain, string flow, string pointer)
        => Error.Conflict(
            WorkflowErrorCodes.FlowDefaultVersionInvalid,
            $"The default version \"{pointer}\" registered for flow \"{domain}/{flow}\" does not resolve to a published version",
            target: $"{domain}/{flow}");

    /// <summary>
    /// The version registry could not be read, so the flow's default version is unknown. The message is
    /// fixed text: it reaches the client, so the cause (an exception message, a lookup code) goes to the
    /// <c>VersionRegistryReadFailed</c> log only, as for <see cref="FileSchemaUnavailable"/>.
    /// </summary>
    public static Error VersionRegistryUnavailable(string domain, string flow)
        => Error.Transient(
            WorkflowErrorCodes.VersionRegistryUnavailable,
            "The version registry could not be read; retry the request.",
            target: $"{domain}/{flow}");

    /// <summary>The file is not referenced by the instance's latest data.</summary>
    public static Error FileNotFound(string file)
        => Error.NotFound(
            WorkflowErrorCodes.FileNotFound,
            $"File \"{file}\" is not referenced by this instance",
            target: file);

    /// <summary>
    /// Instance is Busy: a transition is already queued or executing.
    /// Returned when a new non-reserved async transition is requested while the
    /// instance is in Busy status (queued job or running pipeline).
    /// </summary>
    /// <param name="instanceId">The instance that is busy.</param>
    /// <param name="transitionKey">The transition key that was rejected.</param>
    public static Error InstanceBusy(Guid instanceId, string transitionKey)
        => Error.Conflict(
            WorkflowErrorCodes.InstanceBusy,
            $"Instance is busy; transition '{transitionKey}' cannot be accepted while another transition is queued or executing",
            target: instanceId.ToString());

    /// <summary>
    /// A background job for this transition is already active.
    /// Returned when sync=false is requested but an active job with the same
    /// instance and transition key already exists in the queue.
    /// </summary>
    /// <param name="instanceId">The instance being processed.</param>
    /// <param name="transitionKey">The transition key that is already queued.</param>
    public static Error TransitionJobAlreadyActive(Guid instanceId, string transitionKey)
        => Error.Conflict(
            WorkflowErrorCodes.TransitionLocked,
            $"Transition '{transitionKey}' is already being processed for instance",
            target: instanceId.ToString());

    #endregion
    
    #region Cancellation Errors

    /// <summary>
    /// Instance cancellation processing failed.
    /// </summary>
    /// <param name="instanceId">The ID of the instance that failed cancellation.</param>
    /// <param name="reason">The reason for the failure.</param>
    public static Error InstanceCancellationFailed(Guid instanceId, string reason)
        => Error.Failure(
            WorkflowErrorCodes.InstanceCancellationFailed,
            $"Failed to process instance cancellation for {instanceId}: {reason}");

    /// <summary>
    /// Child subflow cancellation failed.
    /// </summary>
    /// <param name="instanceId">The ID of the child subflow that failed cancellation.</param>
    /// <param name="reason">The reason for the failure.</param>
    public static Error ChildSubflowCancellationFailed(Guid instanceId, string reason)
        => Error.Failure(
            WorkflowErrorCodes.ChildSubflowCancellationFailed,
            $"Failed to cancel child subflow {instanceId}: {reason}");

    #endregion

    #region SubFlow Errors

    /// <summary>
    /// SubFlow start operation failed.
    /// </summary>
    /// <param name="subFlowKey">The key of the SubFlow that failed to start.</param>
    /// <param name="reason">The reason for the failure.</param>
    public static Error SubFlowStartFailed(string subFlowKey, string reason)
        => Error.Failure(
            WorkflowErrorCodes.SubflowStartFailed,
            $"Failed to start SubFlow '{subFlowKey}': {reason}",
            detail: subFlowKey);

    /// <summary>
    /// SubFlow input mapping failed.
    /// </summary>
    /// <param name="subFlowKey">The key of the SubFlow.</param>
    /// <param name="reason">The reason for the mapping failure.</param>
    /// <param name="stackTrace">
    /// Optional exception stack trace carried in <see cref="Error.Detail"/> so the
    /// post-commit fault path can record it on the instance incident. The SubFlow key
    /// is already part of the message, so no diagnostic context is lost.
    /// </param>
    public static Error SubFlowInputMappingFailed(string subFlowKey, string reason, string? stackTrace = null)
        => Error.Failure(
            WorkflowErrorCodes.SubflowStartFailed,
            $"SubFlow '{subFlowKey}' input mapping failed: {reason}",
            detail: stackTrace ?? subFlowKey);

    /// <summary>
    /// SubFlow output mapping script execution failed.
    /// </summary>
    /// <param name="parentInstanceId">The ID of the parent instance whose output mapping failed.</param>
    /// <param name="reason">The exception message from the failed OutputHandler.</param>
    /// <param name="stackTrace">Full exception stack trace stored in <see cref="Error.Detail"/>.</param>
    public static Error SubFlowOutputMappingFailed(Guid parentInstanceId, string reason, string? stackTrace = null)
        => Error.Failure(
            WorkflowErrorCodes.SubflowOutputMappingFailed,
            $"SubFlow output mapping failed for parent instance '{parentInstanceId}': {reason}",
            detail: stackTrace);

    /// <summary>
    /// Correlation not found for SubFlow start.
    /// </summary>
    /// <param name="correlationId">The correlation ID that was not found.</param>
    /// <param name="instanceId">The instance ID.</param>
    public static Error SubFlowCorrelationNotFound(Guid correlationId, Guid instanceId)
        => Error.NotFound(
            WorkflowErrorCodes.ConfigInvalid,
            $"Correlation '{correlationId}' not found for instance '{instanceId}'",
            target: correlationId.ToString());

    /// <summary>
    /// Target state not found or has no SubFlow configuration.
    /// </summary>
    /// <param name="stateKey">The state key that was not found.</param>
    /// <param name="instanceId">The instance ID.</param>
    public static Error SubFlowTargetStateNotFound(string stateKey, Guid instanceId)
        => Error.NotFound(
            WorkflowErrorCodes.ConfigInvalid,
            $"Target state '{stateKey}' not found or has no SubFlow configuration for instance '{instanceId}'",
            target: stateKey);

    #endregion

    #region Extension Errors

    /// <summary>
    /// Extension execution failed during instance data enrichment.
    /// </summary>
    /// <param name="extensionKey">The key of the extension that failed.</param>
    /// <param name="message">The error message from the failed execution.</param>
    public static Error ExtensionExecutionFailed(string extensionKey, string message)
        => Error.Validation(
            WorkflowErrorCodes.ExtensionExecutionFailed,
            $"Extension '{extensionKey}' execution failed: {message}",
            target: extensionKey);

    #endregion

    #region Function Errors

    /// <summary>
    /// Function is not declared in the workflow's Functions list.
    /// Used when executing a non-system function that is not referenced by the workflow.
    /// </summary>
    /// <param name="functionKey">The key of the function that was not found in the workflow.</param>
    /// <param name="workflowKey">The key of the workflow.</param>
    public static Error FunctionNotInWorkflow(string functionKey, string workflowKey)
        => Error.Validation(
            WorkflowErrorCodes.FunctionNotInWorkflow,
            $"Function '{functionKey}' is not defined for workflow '{workflowKey}'",
            target: functionKey);

    /// <summary>
    /// The function's scope requirements are not satisfied for the current request
    /// (e.g. an Instance/Flow-scoped function invoked without an instance, or a
    /// Flow-scoped function not declared in the instance's flow). Maps to HTTP 403.
    /// </summary>
    /// <param name="functionKey">The key of the function whose scope was violated.</param>
    /// <param name="scope">The scope description of the function.</param>
    public static Error FunctionScopeNotSatisfied(string functionKey, string scope)
        => Error.Forbidden(
            WorkflowErrorCodes.FunctionScopeNotSatisfied,
            $"Function '{functionKey}' with scope '{scope}' cannot be invoked in this context.");

    /// <summary>
    /// The function declares a set of supported HTTP verbs and the request's verb is not among them.
    /// Maps to HTTP 405; the allowed verbs travel in <c>Error.Target</c> so the HTTP layer can emit
    /// the <c>Allow</c> response header without re-reading the definition.
    /// </summary>
    /// <param name="functionKey">The key of the function that was invoked.</param>
    /// <param name="httpMethod">The rejected HTTP method.</param>
    /// <param name="allowedVerbs">The verbs the function declares support for.</param>
    public static Error FunctionVerbNotAllowed(
        string functionKey,
        string httpMethod,
        IEnumerable<string> allowedVerbs)
    {
        var allowed = string.Join(", ", allowedVerbs);
        return Error.Validation(
            WorkflowErrorCodes.FunctionVerbNotAllowed,
            $"Function '{functionKey}' does not support HTTP {httpMethod}. Allowed: {allowed}.",
            target: allowed);
    }

    /// <summary>
    /// The requested contract slot produced no reference: either the function declares nothing for it,
    /// or every declared entry carried a rule and none matched this request.
    /// </summary>
    /// <param name="functionKey">The key of the function that was queried.</param>
    /// <param name="slot">The contract slot name, e.g. <c>inputView</c>.</param>
    public static Error FunctionContractNotResolved(string functionKey, string slot)
        => Error.NotFound(
            WorkflowErrorCodes.FunctionContractNotResolved,
            $"Function '{functionKey}' has no {slot} for this request.");

    /// <summary>
    /// The <c>target</c> query value on a function view/schema request was not recognized.
    /// </summary>
    /// <param name="target">The rejected target value.</param>
    public static Error FunctionContractTargetInvalid(string? target)
        => Error.Validation(
            WorkflowErrorCodes.FunctionContractTargetInvalid,
            $"Unknown target '{target}'. Expected 'input' or 'output'.");

    /// <summary>
    /// The function declares a rule-based <c>inputSchema</c>, none of its entries matched, and the request carries a body.
    /// </summary>
    /// <param name="functionKey">The function key.</param>
    public static Error FunctionInputSchemaNotMatched(string functionKey)
        => Error.Validation(
            WorkflowErrorCodes.FunctionInputSchemaNotMatched,
            $"Function '{functionKey}' declares a rule-based input schema and the request matches none of its entries.");

    #endregion

    #region Authorization Errors

    /// <summary>
    /// Authorize requires exactly one of transitionKey, functionKey, queryRoles or ack (instance only).
    /// </summary>
    public static Error AuthorizeRequiresExactlyOneTarget()
        => Error.Validation(
            WorkflowErrorCodes.AuthorizeRequiresExactlyOneTarget,
            "Authorize requires exactly one of transitionKey, functionKey, queryRoles or ack (instance only)",
            target: "authorize");

    /// <summary>
    /// Workflow-scoped authorize (<c>GET .../workflows/{workflow}/functions/authorize</c>) was called with a
    /// missing or unsupported <c>type</c>. There is no default type: a caller who forgot it must not receive
    /// a verdict about some other question. Values match ordinally.
    /// </summary>
    public static Error AuthorizeUnsupportedType(string? type)
        => Error.Validation(
            WorkflowErrorCodes.AuthorizeUnsupportedType,
            string.IsNullOrWhiteSpace(type)
                ? "Workflow-scoped authorize requires the 'type' query parameter. Supported: instance"
                : $"Workflow-scoped authorize does not support type '{type}'. Supported: instance",
            target: "authorize");

    /// <summary>
    /// Query roles check is only valid for instance-level authorize.
    /// </summary>
    public static Error AuthorizeQueryRolesRequiresInstance()
        => Error.Validation(
            WorkflowErrorCodes.AuthorizeQueryRolesRequiresInstance,
            "Query roles check is only valid for instance-level authorize",
            target: "authorize");

    /// <summary>
    /// The current roles are not permitted to query the instance in its current state (state/workflow queryRoles).
    /// Maps to HTTP 403.
    /// </summary>
    public static Error QueryAccessDenied(string stateKey)
        => Error.Forbidden(
            WorkflowErrorCodes.AuthorizationRoleDenied,
            $"Access to state '{stateKey}' is not permitted for the current roles.");

    /// <summary>
    /// The current roles are not permitted to acknowledge long-poll termination for the instance. Maps to HTTP 403.
    /// </summary>
    public static Error LongPollAckAccessDenied(Guid instanceId)
        => Error.Forbidden(
            WorkflowErrorCodes.AuthorizationRoleDenied,
            $"Long-poll acknowledge for instance '{instanceId}' is not permitted for the current roles.");

    /// <summary>
    /// The current roles are not permitted to invoke the custom function (function-level roles). Maps to HTTP 403.
    /// </summary>
    public static Error FunctionAccessDenied(string functionKey)
        => Error.Forbidden(
            WorkflowErrorCodes.AuthorizationRoleDenied,
            $"Access to function '{functionKey}' is not permitted for the current roles.");

    /// <summary>
    /// The sub-endpoint gate refused a call to a runtime-internal endpoint (<c>sub-start</c> or
    /// <c>complete</c>): it carried no valid runtime-caller token and the configured grants do not
    /// admit the caller (vnext#1265). Maps to HTTP 403; nothing was read or written.
    /// </summary>
    public static Error SubEndpointAccessDenied(string operation)
        => Error.Forbidden(
            WorkflowErrorCodes.AuthorizationRoleDenied,
            $"The runtime-internal '{operation}' endpoint is not permitted for this caller.");

    /// <summary>
    /// The sub-endpoint gate needed the caller's roles (no valid runtime-caller token) and the role
    /// provider could not answer. Never an admit; retryable (HTTP 503).
    /// </summary>
    public static Error SubEndpointCallerRolesUnavailable()
        => Error.Transient(
            WorkflowErrorCodes.CallerRolesUnavailable,
            "The caller's roles could not be resolved, so the runtime-internal endpoint's gate cannot be decided; the request can be retried");

    /// <summary>
    /// The configured caller-role provider could not answer, so the caller's role set is unknown.
    /// Maps to HTTP 403 rather than a gateway error: the only safe reading of an unknown set is denial.
    /// <para>
    /// No built-in provider produces it since 0.0.94: morph-idm resolves its failures to an empty set,
    /// which is safe because a role-bound leaf is Unknown for a role-less caller
    /// (a deny refuses unless an identity leaf rules it out). Kept for a future provider
    /// that cannot make the same guarantee, and because consumers may still match on the code.
    /// </para>
    /// </summary>
    public static Error CallerRoleResolutionFailed(string provider, string reason)
        => Error.Forbidden(
            WorkflowErrorCodes.CallerRoleResolutionFailed,
            $"Caller roles could not be resolved from provider '{provider}': {reason}");

    /// <summary>
    /// A rule-based schema or view selection read the caller's roles and the provider could not answer.
    /// The selection fails instead of falling through to a later (possibly looser) entry; retryable.
    /// </summary>
    public static Error CallerRolesUnavailable()
        => Error.Transient(
            WorkflowErrorCodes.CallerRolesUnavailable,
            "The caller's roles could not be resolved, so a rule-based selection that reads them cannot be decided; the request can be retried");

    #endregion

    #region Discovery Errors

    /// <summary>
    /// Domain endpoint was not found in service discovery cache or registry.
    /// </summary>
    public static Error DomainEndpointNotFound(string domain)
        => Error.NotFound(
            WorkflowErrorCodes.DomainEndpointNotFound,
            $"Service discovery endpoint not found for domain '{domain}'",
            target: domain);

    /// <summary>
    /// Domain discovery operation failed.
    /// </summary>
    public static Error DomainDiscoveryFailed(string domain, string reason)
        => Error.Failure(
            WorkflowErrorCodes.DomainDiscoveryFailed,
            $"Failed to discover endpoint for domain '{domain}': {reason}");

    #endregion
}

