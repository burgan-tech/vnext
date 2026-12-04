namespace BBT.Workflow;

/// <summary>
/// Defines workflow-specific error codes and prefixes for consistent error categorization.
/// Error codes follow the pattern: prefix:code
/// Prefixes: App (Application), Instance, Transition, Execution, Validation, Task
/// </summary>
public static class WorkflowErrorCodes
{
    public const string ErrorUri = "https://errors.vnext.io";
    
    #region Application Errors (900xxx)

    public const string Dependency = "App:900000";
    public const string Locked = "App:900001";
    public const string ValidationErrors = "App:900002";
    public const string SchemaFilterValidation = "Validation:900010";

    /// <summary>Instance-query filter failed boundary validation (syntax, unknown operator, unrecognized format).</summary>
    public const string InstanceFilterInvalid = "Validation:900011";

    /// <summary>Instance-query sort/orderBy failed boundary validation.</summary>
    public const string InstanceSortInvalid = "Validation:900012";

    /// <summary>Instance-query groupBy failed boundary validation.</summary>
    public const string InstanceGroupByInvalid = "Validation:900013";

    /// <summary>Instance-query aggregations failed boundary validation.</summary>
    public const string InstanceAggregationInvalid = "Validation:900014";

    public const string ExecutionStrategyNotSupported = "App:900003";
    public const string TransitionHandlerNotSupported = "App:900004";
    public const string InvalidSchema = "App:900005";
    public const string InvalidWorkflow = "App:900006";
    public const string MigrationFailed = "App:900007";

    #endregion
    
    #region Instance Errors (100xxx)
    
    public const string NotFoundDomain = "Instance:100001";
    public const string ConflictWorkflow = "Instance:100002";
    public const string NotFoundInitialState = "Instance:100003";
    public const string ConfigInvalid = "Instance:100012";
    public const string NotFoundInstanceData = "Instance:100013";
    public const string NotFoundWorkflow = "Instance:100015";
    public const string CancelNotConfiguredForWorkflow = "Instance:100016";
    public const string InstanceNotFound = "Instance:100017";
    public const string InstanceCompleted = "Instance:100018";
    public const string DuplicateInstanceKey = "Instance:100019";
    public const string InstanceCancellationFailed = "Instance:100020";
    public const string ChildSubflowCancellationFailed = "Instance:100021";
    public const string SubflowCompletionFailed = "Instance:100022";
    public const string SubflowStartFailed = "Instance:100023";
    public const string UpdateDataNotConfiguredForWorkflow = "Instance:100024";
    public const string ActiveInstanceAlreadyExists = "Instance:100025";
    public const string ExitNotConfiguredForWorkflow = "Instance:100026";
    public const string InstanceNotFaulted = "Instance:100027";
    public const string SubflowTerminalLockNotAcquired = "Instance:100032";
    public const string NoIncompleteTransitionFound = "Instance:100028";
    public const string TimeoutConfigMissing = "Instance:100029";
    public const string SubflowOutputMappingFailed = "Instance:100030";
    public const string InstanceBusy = "Instance:100031";
    public const string RelatedInstanceReadFailed = "Instance:100033";
    public const string InstanceDataLockTimeout = "Instance:100035";
    public const string InstanceDataWriteTimeout = "Instance:100036";

    /// <summary>
    /// No unresolved incident is recorded for the instance. A normal answer for the active-incident
    /// endpoint, not a fault: the link is emitted while the flag is set, but a retry can resolve the
    /// incident between the poll and the follow-up read.
    /// </summary>
    public const string ActiveIncidentNotFound = "Instance:100037";

    /// <summary>
    /// The task journal row addressed by the actions function does not exist or does not
    /// belong to the instance in the route.
    /// </summary>
    public const string InstanceTaskNotFound = "Instance:100038";

    /// <summary>
    /// The actions function was called without a usable <c>taskId</c> query parameter.
    /// </summary>
    public const string InstanceTaskIdRequired = "Instance:100039";

    /// <summary>
    /// An <c>x-encryption.type: "encrypt"</c> value of the instance cannot be decrypted (its key id is not
    /// in this host's keyring, or the token failed authentication), so the engine refuses to run on it.
    /// Transient by design: restoring the key recovers the instance with no repair. Maps to HTTP 503.
    /// </summary>
    public const string EncryptionKeyUnavailable = "Instance:100040";

    /// <summary>
    /// A request introduced a string carrying the reserved <c>ENCRYPTED:AES256:</c> prefix. Only the token
    /// already stored at the same path may be echoed back. Maps to HTTP 400.
    /// </summary>
    public const string EncryptedValueReserved = "Instance:100041";


    /// <summary>
    /// The instance's master schema could not be resolved while field encryption is configured, so the
    /// write cannot know which paths to encrypt and is refused rather than stored in plaintext. Maps to 503.
    /// </summary>
    public const string EncryptionSchemaUnavailable = "Instance:100043";

    /// <summary>
    /// A parent with <c>history: none</c> started a SubFlow (<c>S</c>) child whose own definition is not
    /// <c>history: none</c> (vnext#1006). Raised by the child before anything is persisted; the parent
    /// faults through the post-commit coordination path. Maps to HTTP 400.
    /// </summary>
    public const string HistoryNoneSubFlowChildNotEligible = "Instance:100044";

    /// <summary>
    /// Retry was requested for an instance whose flow runs with <c>history: none</c>; retry needs the
    /// transition and task journal such a flow never writes (vnext#1006). Maps to HTTP 409.
    /// </summary>
    public const string HistoryNoneRetryNotSupported = "Instance:100045";

    /// <summary>
    /// Incident code: a <c>history: none</c> stage came to rest at a non-Finish state (for example every
    /// automatic rule evaluated false), so the one-shot flow could not finish and is faulted (vnext#1006).
    /// </summary>
    public const string HistoryNoneNotTerminal = "Instance:100046";

    /// <summary>The Dapr binding holding <c>x-storage</c> files could not store or return an object. Transient; nothing was persisted. Maps to HTTP 503.</summary>
    public const string FileStoreUnavailable = "Instance:100047";

    /// <summary>An <c>x-storage</c> node is malformed: <c>content</c> with <c>file</c>, invalid base64, or a <c>file</c> reference that is not already stored at that path on this instance. Maps to HTTP 400.</summary>
    public const string FileReferenceInvalid = "Instance:100048";

    /// <summary>The requested file is not referenced by the instance's latest data. Maps to HTTP 404.</summary>
    public const string FileNotFound = "Instance:100049";

    /// <summary>
    /// The flow's master schema could not be resolved while a request may carry <c>x-storage</c> nodes, so the runtime
    /// cannot know which paths hold files and refuses the write instead of persisting bytes or unchecked references.
    /// Transient. Maps to HTTP 503.
    /// </summary>
    public const string FileSchemaUnavailable = "Instance:100050";

    /// <summary>
    /// The requested flow version is published but not activated: the flow's version registry holds a default
    /// (<c>defaultVersion</c>) that is lower than the request, so the version is above the activation ceiling.
    /// Maps to HTTP 404.
    /// </summary>
    public const string FlowVersionNotActivated = "Instance:100051";

    /// <summary>
    /// The flow's version registry points at a default version that does not resolve to any published version
    /// (or is not a valid pointer). A configuration conflict, never silently replaced by the latest version.
    /// Maps to HTTP 409.
    /// </summary>
    public const string FlowDefaultVersionInvalid = "Instance:100052";

    /// <summary>
    /// The version registry could not be read (database or registry flow failure), so the flow's default version
    /// cannot be determined. Transient; the resolution fails instead of falling back to latest. Maps to HTTP 503.
    /// </summary>
    public const string VersionRegistryUnavailable = "Instance:100053";

    /// <summary>
    /// The agent run named by <c>?runId=</c> does not belong to the instance (issue #1105). Maps to HTTP 404.
    /// </summary>
    public const string AgentRunNotFound = "Instance:100054";

    /// <summary>
    /// <c>?runId=</c> is not a GUID (issue #1105). Maps to HTTP 400.
    /// </summary>
    public const string AgentRunIdInvalid = "Instance:100055";

    /// <summary>
    /// A client body writes an array whose elements carry fields the caller cannot see or sees masked (vnext#1261). An
    /// array is replaced whole on write, so the caller would overwrite what it was not shown. Maps to HTTP 400.
    /// </summary>
    public const string ProtectedArrayWriteRefused = "Instance:100056";

    /// <summary>
    /// A write that is not a JSON object: a request body (array, string, number, boolean) for a transition or start
    /// without a mapping, or a mapping / task output. Instance data is a JSON object a body is merged into key by key;
    /// a non-object would have replaced the whole document. HTTP 400 at intake and for a start; inside a pipeline step
    /// it fails the step (a task's error boundary decides, an unhandled one faults the instance). Instance:100057 is
    /// left to another change that claimed it first.
    /// </summary>
    public const string InstanceDataNotAnObject = "Instance:100058";

    /// <summary>
    /// A JSON Patch document (vnext#1233) that is refused before any data is read: not an array, too many operations, a
    /// malformed operation or pointer, an operation other than add / remove / replace, the whole document as a target, a
    /// segment not in the stored camelCase key form, colliding value keys, or a path outside the declared scope. The body
    /// names the operation index and path, never a value. Maps to HTTP 400.
    /// </summary>
    public const string JsonPatchInvalid = "Instance:100059";

    /// <summary>
    /// A JSON Patch operation does not fit the instance data (vnext#1233): its target, or for add its parent, does not
    /// exist, an array position is out of range, or the path goes through a value that is not a container. Nothing is
    /// written. Maps to HTTP 409.
    /// </summary>
    public const string JsonPatchConflict = "Instance:100060";

    /// <summary>
    /// A JSON Patch operation addresses a field this caller may not write through a patch (vnext#1233): hidden from it, a
    /// strict ancestor of a field it sees masked, a file or a computed field, or a stored token that is not an echo. The
    /// answer is the same whether or not the field exists. Maps to HTTP 400.
    /// </summary>
    public const string JsonPatchProtectedField = "Instance:100061";

    /// <summary>
    /// The request declares <c>Content-Type: application/json-patch+json</c> but the transition reads a merge body
    /// (vnext#1233). Maps to HTTP 415.
    /// </summary>
    public const string JsonPatchMediaNotSupported = "Instance:100062";

    /// <summary>
    /// The transition takes JSON Patch but JSON Patch input is switched off in this environment
    /// (<c>WorkflowExecution:InstanceDataWrite:JsonPatchInput</c>, vnext#1233). Maps to HTTP 400.
    /// </summary>
    public const string JsonPatchInputDisabled = "Instance:100063";

    /// <summary>
    /// The transition takes JSON Patch but the request does not carry it as the top-level JSON array body of the public
    /// transition endpoint (vnext#1233): an envelope, a raw-mode body, a non-array body, a runtime relay, an event or a
    /// retry body. Maps to HTTP 400.
    /// </summary>
    public const string JsonPatchBodyRequired = "Instance:100064";

    /// <summary>
    /// The transition takes JSON Patch and the workflow declares a master schema that cannot be read now (vnext#1233):
    /// without it the field-security rules a patch is checked against are unknown, so the request is refused rather than
    /// applied unchecked. Transient. Maps to HTTP 503.
    /// </summary>
    public const string JsonPatchSchemaUnavailable = "Instance:100065";

    /// <summary>
    /// The write funnel could not apply a JSON Patch for a reason that is not the patch's (vnext#1233) — a database or
    /// infrastructure failure. Nothing was written; the instance is not faulted. Transient. Maps to HTTP 503.
    /// </summary>
    public const string JsonPatchApplyFailed = "Instance:100066";

    #endregion

    #region AI Agent Errors (issue #1105)

    /// <summary>The <c>sys-agents</c> component an AiAgent state references could not be resolved.</summary>
    public const string AgentNotFound = "Agent:100001";

    /// <summary>The agent's provider profile is not configured in this environment (<c>AiAgent:Providers</c>).</summary>
    public const string AgentProviderNotConfigured = "Agent:100002";

    /// <summary>The run failed and the agent's <c>policy.onProviderError</c> is <c>fault</c>.</summary>
    public const string AgentRunFailed = "Agent:100003";

    /// <summary>The caller may not dry-run agents (<c>AiAgent:DryRun:Roles</c>).</summary>
    public const string AgentDryRunForbidden = "Agent:100004";

    /// <summary>The dry-run request or the agent definition is invalid.</summary>
    public const string AgentDryRunInvalid = "Agent:100005";

    #endregion
    
    #region Transition Errors (100xxx)
    
    public const string NotFoundTransition = "Transition:100004";
    public const string InvalidState = "Transition:100005";
    public const string RuntimeSchemaInvalidState = "Transition:100006";
    public const string TransitionRuleFailed = "Transition:100007";
    public const string TransitionLocked = "Transition:100009";
    public const string UnauthorizedTransition = "Transition:100010";
    public const string AutoTransitionFailed = "Transition:100011";
    public const string AutoTransitionConditionNotMet = "Transition:100014";
    public const string TransitionChainDepthExceeded = "Transition:100017";
    public const string TransitionNotAvailableInCurrentState = "Transition:100020";
    public const string SharedTransitionNotAvailableInState = "Transition:100021";
    public const string StartTransitionNotFromInitialState = "Transition:100022";
    public const string SharedTransitionTargetMustBeSelfWhenInSubFlow = "Transition:100023";
    public const string WellKnownTransitionNotAvailableInState = "Transition:100024";

    /// <summary>A rule-based transition schema was declared but no entry matched the instance.</summary>
    public const string TransitionSchemaNotMatched = "Transition:100025";

    #endregion
    
    #region Execution Errors (200xxx)
    
    public const string ExecutionStepFailed = "Execution:200002";
    public const string ResourceLockConflict = "Execution:200010";

    public const string ResourceLockKeyEmpty = "Execution:200011";
    public const string ResourceLockKeyResolutionFailed = "Execution:200012";
    public const string ResourceLockInvalidAction = "Execution:200013";

    /// <summary>
    /// The transition lost a resource-lock race under <c>onConflict: Reject</c>.
    /// <para>
    /// <b>Client guidance.</b> Both this and <see cref="ResourceLockConflict"/> answer 409, and the
    /// difference is what happened to the instance:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <c>Execution:200010</c> (<c>onConflict: Abort</c>, the default) — the instance is FAULTED. The
    /// contended work is gone; retrying means starting a NEW instance.
    /// </description></item>
    /// <item><description>
    /// <c>Execution:200014</c> (<c>onConflict: Reject</c>) — the instance is untouched and still Active.
    /// Repeat the SAME call once the lock frees; no new instance, no cleanup.
    /// </description></item>
    /// </list>
    /// <para>
    /// A domain that would rather not answer the caller at all can leave <c>onConflict</c> at Abort and
    /// add an <c>errorBoundary</c> rule for <c>Execution:200010</c>, which reroutes the instance instead
    /// of faulting it.
    /// </para>
    /// </summary>
    public const string ResourceLockRejected = "Execution:200014";
    
    #endregion
    
    #region Task Errors (400xxx)
    
    public const string TaskContextCreation = "Task:400001";
    public const string TaskExecution = "Task:400002";
    public const string TaskPersistenceStrategyNotFound = "Task:400003";
    public const string TaskCreationPersistenceFailed = "Task:400004";
    public const string TaskCompletionPersistenceFailed = "Task:400005";
    public const string TaskHeadersConversionFailed = "Task:400006";
    public const string TaskInputMappingFailed = "Task:400007";
    public const string TaskOutputMappingFailed = "Task:400008";
    public const string UnsupportedTaskType = "Task:400009";
    public const string TaskBindingMappingFailed = "Task:400010";
    public const string TaskExecutionFailed = "Task:400011";
    public const string TaskCoordinationFailed = "Task:400012";
    public const string TaskRemoteInvocationFailed = "Task:400013";
    public const string TaskFactoryCreationFailed = "Task:400014";
    public const string TaskHandlerNotFound = "Task:400015";
    
    #endregion
    
    #region Cache Errors (300xxx)
    
    public const string CacheItemNotFound = "Cache:300001";
    public const string CacheInvalidKey = "Cache:300002";
    public const string CacheTypeNotSupported = "Cache:300003";
    
    #endregion
    
    #region Trigger Errors (500xxx)
    
    public const string TriggerCreateHttpTaskFailed = "Trigger:500001";
    public const string TriggerResolveInstanceFailed = "Trigger:500002";
    public const string TriggerExtractInstanceIdFailed = "Trigger:500003";
    public const string TriggerDirectExecutionFailed = "Trigger:500004";
    public const string TriggerGetInstanceDataFailed = "Trigger:500005";
    public const string TriggerStartExecutionFailed = "Trigger:500006";
    public const string TriggerSubProcessExecutionFailed = "Trigger:500007";
    public const string TriggerInvalidResponseFormat = "Trigger:500008";
    public const string TriggerInvalidResponseStructure = "Trigger:500009";
    
    #endregion
    
    #region Extension Errors (600xxx)
    
    public const string ExtensionExecutionFailed = "Extension:600001";
    
    #endregion
    #region Function Errors (800xxx)
    
    public const string FunctionNotInWorkflow = "Function:800001";
    public const string FunctionScopeNotSatisfied = "Function:800002";

    /// <summary>The function does not declare support for the request's HTTP verb. Maps to HTTP 405.</summary>
    public const string FunctionVerbNotAllowed = "Function:800003";

    /// <summary>
    /// The requested contract slot resolved to nothing: the function declares no view/schema for it, or
    /// every declared entry carried a rule and none matched this request. Maps to HTTP 404.
    /// </summary>
    public const string FunctionContractNotResolved = "Function:800004";

    /// <summary>The <c>target</c> query value is neither <c>input</c> nor <c>output</c>. Maps to HTTP 400.</summary>
    public const string FunctionContractTargetInvalid = "Function:800005";

    /// <summary>A rule-based input schema was declared but no entry matched the request.</summary>
    public const string FunctionInputSchemaNotMatched = "Function:800006";

    #endregion

    #region Authorization Errors (110xxx)

    /// <summary>
    /// Role denied: a read or acknowledge the caller's roles may not perform, or a call the sub-endpoint gate
    /// refused (no valid runtime-caller token and the configured grants do not admit the caller).
    /// </summary>
    public const string AuthorizationRoleDenied = "Authorization:110001";

    /// <summary>Authorize requires exactly one of transitionKey, functionKey, or queryRoles (instance only).</summary>
    public const string AuthorizeRequiresExactlyOneTarget = "Authorization:110002";

    /// <summary>Query roles check is only valid for instance-level authorize.</summary>
    public const string AuthorizeQueryRolesRequiresInstance = "Authorization:110003";

    /// <summary>The configured caller-role provider could not resolve the caller's role set.</summary>
    public const string CallerRoleResolutionFailed = "Authorization:110004";

    /// <summary>Workflow-scoped authorize was called without a supported <c>type</c> (supported: <c>instance</c>).</summary>
    public const string AuthorizeUnsupportedType = "Authorization:110005";

    /// <summary>
    /// A decision that reads the caller's roles could not be made because the caller-role provider could
    /// not answer: a rule-based selection (schema or view), an automatic rule, a timer script, and the
    /// sub-endpoint gate for a caller without a runtime-caller token. Never an admit.
    /// Transient: the request can be retried. Maps to HTTP 503.
    /// </summary>
    public const string CallerRolesUnavailable = "Authorization:110006";

    #endregion
    
    #region Discovery Errors (700xxx)
    
    public const string DomainEndpointNotFound = "Discovery:700001";
    public const string DomainDiscoveryFailed = "Discovery:700002";
    
    #endregion
}
