using BBT.Workflow.Authorization;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.Schemas;
using BBT.Workflow.Definitions.Policies;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.Transitions;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using BBT.Workflow.Runtime;
using BBT.Workflow.Shared;
using BBT.Workflow.Validation;
using BBT.Workflow.Versions;
using System.Diagnostics;
using System.Text.Json;
using BBT.Aether.Results;

namespace BBT.Workflow.Execution.Validation;

/// <inheritdoc />
public class TransitionValidationService(
    TransitionExecutionPolicy transitionExecutionPolicy,
    IJsonSchemaValidator schemaValidator,
    IComponentCacheStore componentCacheStore,
    IVersionRegistryWriteGuard versionRegistryWriteGuard,
    ITransitionSchemaResolver schemaResolver,
    ISchemaFieldFilterService schemaFieldFilterService,
    IInstanceDataWriteService? instanceDataWriteService = null,
    IJsonPatchInputGate? jsonPatchInputGate = null) : ITransitionValidationService
{
    /// <inheritdoc />
    /// <summary>
    /// Validates a transition execution context.
    /// Railway chain: Body Shape → Transition Schema → State Machine Policy → Protected Array Write → Master Schema Preview
    /// </summary>
    public async Task<Result> ValidateAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        using var activity = PipelineStepActivityHelper.StartTransitionActivity(
            "Transition.Validate", context.TransitionKey);

        // vnext#1233: a JSON Patch is not merged — its own chain (see ValidateJsonPatchAsync).
        if (context.TakesJsonPatch())
        {
            var patchResult = await ValidateJsonPatchAsync(context, cancellationToken);
            if (!patchResult.IsSuccess)
                activity?.SetStatus(ActivityStatusCode.Error, patchResult.Error.Message);
            return patchResult;
        }

        // 0. The body is merged into the instance data (a JSON object) key by key: it must be an object itself
        // unless the transition's mapping builds the object it writes.
        var result = ValidateBodyShape(context);

        // 1. Transition schema over the body as sent
        if (result.IsSuccess)
            result = await ValidateSchemaAsync(context, cancellationToken);

        // 2. State Machine Validation using Specification Pattern
        // Includes: Actor authorization, state transition rules, SubFlow bypass, etc.
        if (result.IsSuccess)
            result = await ValidatePolicyAsync(context, cancellationToken);

        // 3. An array whose elements this caller reads incompletely may not be written back by it (vnext#1261).
        if (result.IsSuccess)
            result = await GuardProtectedArrayWriteAsync(context, cancellationToken);

        // 4. Master schema over the body merged onto the stored data. After the policy on purpose:
        // it reads the stored document and its cost grows with it, so a request the policy refuses
        // (wrong state, unauthorized actor) never reaches it and never sees a master-schema message.
        if (result.IsSuccess)
            result = await PreviewMasterSchemaAsync(context, cancellationToken);

        if (!result.IsSuccess)
            activity?.SetStatus(ActivityStatusCode.Error, result.Error.Message);

        return result;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Spanned like <see cref="ValidateAsync"/> even though it does no I/O: it runs on every hop of
    /// an auto-chain, and a trace that shows the schema-bearing validation but not this one reads
    /// as if the later hops validated nothing.
    /// </remarks>
    public Task<Result> ValidatePolicyAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        using var activity = PipelineStepActivityHelper.StartTransitionActivity(
            "Transition.ValidatePolicy", context.TransitionKey);
        // A job re-entry validates the policy only (its accept checked the body); the body shape is checked again here
        // so a job accepted by an older runtime, which never checked it, fails as a Result instead of at the data write.
        var result = ValidateBodyShape(context);
        if (result.IsSuccess)
            result = transitionExecutionPolicy.Validate(context);
        if (!result.IsSuccess)
            activity?.SetStatus(ActivityStatusCode.Error, result.Error.Message);

        return Task.FromResult(result);
    }

    /// <summary>
    /// Instance data is a JSON object a request body is merged into key by key. A body that is an array, a string, a
    /// number or a boolean has no keys to merge: the write funnel would store it as the WHOLE document — every field the
    /// instance had is gone — or, under a master schema, fault the instance. Refused here with a 400, before the schema,
    /// the policy and admission, so nothing is touched.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item>A JSON null (or no body) carries nothing to merge and passes.</item>
    /// <item>A transition (or start) with a mapping — a script or a declarative <c>output</c> block — passes: the
    /// mapping reads the body and returns the object that is written; the write funnel refuses a mapping output that
    /// is not an object.</item>
    /// <item>A Manual request the parent relays to its active SubFlow passes: the leaf validates it against its own
    /// transition. Only the Manual profile runs the forward step (<c>ForwardToActiveSubflowStep</c>, excluded from the
    /// AutoChain, Scheduled, Event and ErrorBoundary profiles), so any other hop's body is checked here — it would be
    /// written on this instance.</item>
    /// <item>Every trigger and both modes: start (<see cref="ValidateStartTransitionAsync"/>), a transition's sync run
    /// and its async accept all validate here; an async job re-entry carries a body its accept already checked.</item>
    /// </list>
    /// </remarks>
    private static Result ValidateBodyShape(TransitionExecutionContext context)
    {
        // A transition that takes JSON Patch reads an array of operations; IJsonPatchInputGate checks it.
        if (context.TakesJsonPatch()
            || context.Transition?.HasDataMapping == true
            || IsRelayedToActiveSubflow(context)
            || InstanceDataShape.NonObjectKind(context.DataElement) is not { } kind)
        {
            return Result.Ok();
        }

        return Result.Fail(WorkflowErrors.InstanceDataNotAnObject(kind));
    }

    /// <summary>
    /// The chain of an <c>updateData</c> hop whose transition takes JSON Patch (vnext#1233), in the order that keeps every
    /// refusal independent of the data until the data is read:
    /// <list type="number">
    /// <item>the request itself — kill switch, body shape, document, conventions, scope (<see cref="IJsonPatchInputGate.ReadDocument"/>);</item>
    /// <item>the state-machine policy, as for every transition;</item>
    /// <item>the caller's addressability over the master schema's rules (<see cref="IJsonPatchInputGate.PrepareAsync"/>);</item>
    /// <item>the operations applied to the stored data — a missing target is a 409 — and the result checked against the
    /// transition schema over the caller's view and the master schema, whose errors are filtered to what the caller may know.</item>
    /// </list>
    /// The transition schema never validates the operations themselves, and none of the merge checks (non-object body,
    /// reserved prefixes in the body, protected array write-back, merge preview) applies: their concerns are the patch's
    /// addressability and result checks. The write funnel applies the patch again under the row lock, and that apply is the
    /// authority; this is the early answer.
    /// </summary>
    private async Task<Result> ValidateJsonPatchAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        // No gate registered (a host without the pipeline services): fail closed rather than merge an array.
        if (jsonPatchInputGate is null)
            return Result.Fail(WorkflowErrors.JsonPatchInputDisabled(context.TransitionKey));

        var read = jsonPatchInputGate.ReadDocument(context);
        if (!read.IsSuccess)
            return Result.Fail(read.Error);

        var policy = await ValidatePolicyAsync(context, cancellationToken);
        if (!policy.IsSuccess)
            return policy;

        var prepared = await jsonPatchInputGate.PrepareAsync(context, cancellationToken);
        if (!prepared.IsSuccess)
            return Result.Fail(prepared.Error);

        if (prepared.Value is not { } patch || instanceDataWriteService is null || context.Instance is null)
            return Result.Ok();

        var preview = await instanceDataWriteService.PreviewPatchAsync(
            context.Instance, patch, context.Workflow, ResolveCulture(context.Headers), cancellationToken);
        if (preview.IsSuccess || !string.Equals(preview.Error.Code, WorkflowErrorCodes.ValidationErrors, StringComparison.Ordinal))
            return preview;

        // The master schema's own refusal: its members may name keys this caller cannot see.
        return Result.Fail(await jsonPatchInputGate.FilterResultErrorAsync(context, preview.Error, cancellationToken));
    }

    /// <summary>The parent relays this request to its active SubFlow: a Manual, non-boundary hop the forward step runs for.</summary>
    private static bool IsRelayedToActiveSubflow(TransitionExecutionContext context)
        => context.Trigger == TriggerType.Manual
           && !context.IsErrorBoundaryTransition
           && SubflowForwardRule.WillForward(context);

    /// <summary>
    /// Master-schema preview (vnext#1255): the write funnel validates the merged document inside the
    /// pipeline, where a failure faults the instance. A caller's body is checked here first, before
    /// admission, so one field a closed master schema does not allow is a 400 and nothing is touched.
    /// The funnel keeps its own check — it is the authority, this is only the early refusal.
    /// </summary>
    /// <remarks>
    /// Scope is the caller's own body and nothing else:
    /// <list type="bullet">
    /// <item>Manual trigger only — a System hop's payload is not a client error to answer with 400.</item>
    /// <item>No transition mapping (script or declarative <c>output</c> block) — the mapping's output is what gets
    /// written, the flow author decides it, and previewing it would mean running the mapping before admission.</item>
    /// <item>Not a request the parent relays to its active SubFlow — the leaf records the body and
    /// previews it against its own master schema.</item>
    /// </list>
    /// </remarks>
    private Task<Result> PreviewMasterSchemaAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        if (instanceDataWriteService is null || !IsDirectClientMerge(context))
            return Task.FromResult(Result.Ok());

        return instanceDataWriteService.PreviewAppendAsync(
            context.Instance,
            new JsonData(context.Data),
            context.Workflow,
            ResolveCulture(context.Headers),
            cancellationToken);
    }

    /// <summary>
    /// The caller's own body merged straight onto the stored data: Manual trigger, a body, an existing instance with
    /// a master schema, no transition mapping, not relayed to an active SubFlow (see <see cref="PreviewMasterSchemaAsync"/>).
    /// </summary>
    private static bool IsDirectClientMerge(TransitionExecutionContext context)
        => context.Data is not null
           && context.Trigger == TriggerType.Manual
           && context.Workflow?.Schema is not null
           && context.Instance is not null
           && context.Transition?.HasDataMapping != true
           && !SubflowForwardRule.WillForward(context);

    /// <summary>
    /// vnext#1261: <c>x-roles</c> and <c>x-masking</c> act on every element of an array, and a merge replaces an array
    /// whole. A caller that is shown an element without a field (or with it masked) and sends the array back would erase
    /// that field — or store the mask — in every element. Refused here, before admission, as a 400 whatever the array
    /// holds (so the answer says nothing about the hidden values). Same scope as the master-schema preview: a mapping
    /// reads the stored data unfiltered and loses nothing, and a System hop's payload is not a client error.
    /// </summary>
    /// <remarks>
    /// <para>Costs a role resolution only when the body carries an array with a guarded or masked path inside its items;
    /// the schema walk is memoized per schema object and shared with the plan. An unreadable master schema is left to
    /// the write funnel, which refuses to write protected values without it.</para>
    /// <para>The plan is built from the request's headers and route values. A transition carries no query parameters, so
    /// a grant reading <c>$.context.QueryParameters</c> evaluates without them here, as at the long-poll gate — a grant
    /// on caller-chosen query parameters protects nothing anyway.</para>
    /// <para>Counted: a field hidden inside the items, a mask on an item field or on scalar items. Not counted: the
    /// array's own <c>x-roles</c> (an <c>x-roles</c> stored on a scalar <c>items</c> schema guards the array the same
    /// way) — <c>x-roles</c> does not govern writes of a whole field, here as for any hidden property.</para>
    /// </remarks>
    private async Task<Result> GuardProtectedArrayWriteAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        // A start (root, or a SubFlow child's) has no stored data yet: the body creates the array, nothing is overwritten.
        if (!IsDirectClientMerge(context) || context.Instance.LatestData is null ||
            context.DataElement is not { ValueKind: JsonValueKind.Object } payload)
            return Result.Ok();

        var arrays = new List<string>();
        CollectArrayPaths(payload, string.Empty, arrays);
        if (arrays.Count == 0)
            return Result.Ok();

        var schema = await componentCacheStore.GetSchemaAsync(context.Workflow.Schema!, cancellationToken);
        if (!schema.IsSuccess)
            return Result.Ok();

        var itemPaths = SchemaRolesParser.ExposureOf(schema.Value!).ItemPaths;
        var candidates = arrays.Where(array => HoldsItemPath(itemPaths, array)).ToList();
        if (candidates.Count == 0)
            return Result.Ok();

        var plan = await schemaFieldFilterService.PrepareAsync(
            context.Workflow, context.Instance,
            new AuthorizationRequestContext(context.Headers, null, context.RouteValues), cancellationToken);
        if (plan.Outcome != SchemaExposureOutcome.Ready)
            return Result.Ok();

        var refused = candidates.Find(plan.ObscuresElementsOf);
        return refused is null ? Result.Ok() : Result.Fail(WorkflowErrors.ProtectedArrayWriteRefused(refused));
    }

    /// <summary>True when a rule inside items sits at <paramref name="arrayPath"/> (scalar items) or below it.</summary>
    private static bool HoldsItemPath(IReadOnlySet<string> itemPaths, string arrayPath)
    {
        if (itemPaths.Contains(arrayPath))
            return true;

        var below = arrayPath + ".";
        return itemPaths.Any(path => path.StartsWith(below, StringComparison.Ordinal));
    }

    /// <summary>The outermost arrays of the body, by dot path through objects (an array inside an array is part of it).</summary>
    private static void CollectArrayPaths(JsonElement node, string path, List<string> arrays)
    {
        foreach (var property in node.EnumerateObject())
        {
            var childPath = path.Length == 0 ? property.Name : $"{path}.{property.Name}";
            switch (property.Value.ValueKind)
            {
                case JsonValueKind.Array:
                    arrays.Add(childPath);
                    break;
                case JsonValueKind.Object:
                    CollectArrayPaths(property.Value, childPath, arrays);
                    break;
                default:
                    // A scalar or null holds no array.
                    break;
            }
        }
    }

    /// <inheritdoc />
    /// <summary>
    /// Validates transition data against JSON schema.
    /// Chains GetSchemaAsync Result into validation.
    /// </summary>
    public async Task<Result> ValidateSchemaAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        // x-encryption: a request may not introduce a value carrying a reserved prefix (ENCRYPTED:, HASHED:) —
        // only send back the value already stored at the same path. Refused here, before admission, so a client
        // error is a 400 and never reaches the write funnel inside the pipeline (where it would fault the
        // instance). The funnel keeps its own check for values produced by mappings.
        if (context.DataElement is { } payload && EncryptedValueFormat.MayContainReserved(payload.GetRawText()) &&
            EncryptedValueFormat.FindIntroducedToken(payload, context.Instance?.LatestData?.Data.JsonElement) is { } path)
        {
            return Result.Fail(WorkflowErrors.EncryptedValueReserved(path));
        }

        // sys-version-registry: a pointer matching no published version would fail closed every start of the
        // flow, so it is refused here — with the other request rejections, before admission reserves Busy and
        // before the pipeline runs (a failing pipeline step would fault the registry instance instead).
        // Start (ValidateStartTransitionAsync) and every transition accept both pass through here.
        if (string.Equals(context.WorkflowKey, RuntimeSysSchemaInfo.VersionRegistry, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(context.Instance?.Key))
        {
            var guardResult = await versionRegistryWriteGuard.ValidateAsync(
                context.Domain, context.Instance.Key, context.DataElement, cancellationToken);
            if (!guardResult.IsSuccess)
                return guardResult;
        }

        if (context.Transition is null)
            return Result.Ok();

        // Defensive: without the workflow and instance nothing can be resolved — no schema declared
        // accepts, a declared one fails closed.
        if (context.Workflow is null || context.Instance is null)
            return context.Transition.HasSchema
                ? Result.Fail(WorkflowErrors.TransitionSchemaNotMatched(context.TransitionKey))
                : Result.Ok();

        // Rule-based selection: the first matching `schemas` entry wins; none matching is a rejection.
        var resolved = await schemaResolver.ResolveAsync(
            context.Workflow, context.Instance, context.Transition, context.Headers, context.DataElement, cancellationToken);
        if (!resolved.IsSuccess)
            return Result.Fail(resolved.Error);
        if (resolved.Value is null)
            return Result.Ok();

        var schemaResult = await componentCacheStore.GetSchemaAsync(
            resolved.Value, cancellationToken);

        if (!schemaResult.IsSuccess)
            return Result.Fail(schemaResult.Error);

        using var schemaActivity = PipelineStepActivityHelper.StartTransitionActivity(
            "Schema.Validate", context.TransitionKey);
        var validationResult = schemaValidator.Validate(
            schemaResult.Value!.Schema,
            context.DataElement,
            CreateSchemaValidationOptions(context.Headers));
        if (!validationResult.IsSuccess)
            schemaActivity?.SetStatus(ActivityStatusCode.Error, validationResult.Error.Message);

        return validationResult;
    }

    private static SchemaValidationOptions CreateSchemaValidationOptions(IReadOnlyDictionary<string, string?>? headers)
    {
        return new SchemaValidationOptions(
            Culture: ResolveCulture(headers),
            IncludeVocabularyDetails: true,
            CustomValidationEnabled: true);
    }

    private static string ResolveCulture(IReadOnlyDictionary<string, string?>? headers)
        => LanguageResolver.ResolveCulture(headers);

    /// <inheritdoc />
    /// <summary>
    /// Validates a start transition.
    /// Railway chain: Get Initial State → Build Context → Validate
    /// </summary>
    public async Task<Result> ValidateStartTransitionAsync(
        Definitions.Workflow workflow,
        Instance instance,
        Transition transition,
        object? data,
        IRuntimeInfoProvider runtimeInfoProvider,
        IReadOnlyDictionary<string, string?>? headers = null,
        CancellationToken cancellationToken = default)
    {
        var contextResult = workflow.GetInitialState()
            .Map(initialState => BuildStartTransitionContext(
                workflow, instance, transition, initialState,
                data, runtimeInfoProvider, headers));

        if (!contextResult.IsSuccess)
            return Result.Fail(contextResult.Error);

        return await ValidateAsync(contextResult.Value!, cancellationToken);
    }

    /// <summary>
    /// Builds a TransitionExecutionContext for start transition validation.
    /// </summary>
    private static TransitionExecutionContext BuildStartTransitionContext(
        Definitions.Workflow workflow,
        Instance instance,
        Transition transition,
        State initialState,
        object? data,
        IRuntimeInfoProvider runtimeInfoProvider,
        IReadOnlyDictionary<string, string?>? headers)
    {
        var (traceId, spanId) = InitializeTelemetry();

        return new TransitionExecutionContext
        {
            // Identity
            Domain = runtimeInfoProvider.Domain,
            InstanceId = instance.Id,
            WorkflowKey = workflow.Key,
            TransitionKey = transition.Key,
            Trigger = TriggerType.Manual, // Start transitions are always manual
            Actor = ExecutionActor.User, // Start transitions are always user-initiated
            CorrelationId = Guid.NewGuid().ToString("N"),
            CausationId = null,
            ExecutionChainId = Guid.NewGuid().ToString("N"),
            ChainDepth = 0,
            RequestedAt = DateTimeOffset.UtcNow,

            // Definitions
            Workflow = workflow,
            Current = initialState,
            Transition = transition,

            // Instance state
            Instance = instance,
            Data = data,
            HopInput = data,

            // Flags
            IsReentry = false, // Start transitions are never re-entry

            // Telemetry
            TraceId = traceId,
            SpanId = spanId,
            Headers = headers ?? new Dictionary<string, string?>()
        };
    }

    /// <summary>
    /// Initializes telemetry context for distributed tracing.
    /// </summary>
    private static (string TraceId, string SpanId) InitializeTelemetry()
    {
        var activity = Activity.Current;
        var traceId = activity?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");
        var spanId = activity?.SpanId.ToString() ?? Guid.NewGuid().ToString("N")[..16];

        return (traceId, spanId);
    }

    /// <inheritdoc />
    /// <summary>
    /// Validates trigger type rules and execution context.
    /// </summary>
    public Task<Result> ValidateTriggerTypeAsync(
        TransitionExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        var result = context.Trigger switch
        {
            TriggerType.Manual => ValidateManualTrigger(context),
            TriggerType.Automatic => ValidateAutomaticTrigger(context),
            TriggerType.Scheduled => ValidateScheduledTrigger(context),
            TriggerType.Event => ValidateEventTrigger(context),
            _ => Result.Fail(Error.NotSupported(
                "UnsupportedTriggerType",
                $"Trigger type {context.Trigger} is not supported"))
        };

        return Task.FromResult(result);
    }

    /// <summary>
    /// Validates manual trigger execution rules.
    /// Manual transitions should be initiated by User actors.
    /// </summary>
    private static Result ValidateManualTrigger(TransitionExecutionContext context)
    {
        // Actor should be User for manual transitions
        if (context.Actor != ExecutionActor.User)
        {
            return Result.Fail(WorkflowErrors.InvalidActorForManualTransition(
                context.InstanceId,
                context.Actor));
        }

        return Result.Ok();
    }

    /// <summary>
    /// Validates automatic trigger execution rules.
    /// Automatic transitions should be initiated by System actors and respect chain depth limits.
    /// </summary>
    private static Result ValidateAutomaticTrigger(TransitionExecutionContext context)
    {
        // Actor should be System for automatic transitions
        if (context.Actor != ExecutionActor.System)
        {
            return Result.Fail(WorkflowErrors.InvalidActorForAutomaticTransition(
                context.InstanceId,
                context.Actor));
        }

        // Chain depth check (defense in depth - also checked in pipeline)
        const int maxChainDepth = 50;
        if (context.ChainDepth > maxChainDepth)
        {
            return Result.Fail(WorkflowErrors.TransitionChainDepthExceeded(
                context.ChainDepth,
                maxChainDepth,
                context.TransitionKey));
        }

        return Result.Ok();
    }

    /// <summary>
    /// Validates scheduled trigger execution rules.
    /// Scheduled transitions should be initiated by System actors.
    /// Sets SkipImmediateExecution flag if not a re-entry call (initial schedule request).
    /// </summary>
    private static Result ValidateScheduledTrigger(TransitionExecutionContext context)
    {
        // Actor should be System for scheduled transitions
        if (context.Actor != ExecutionActor.System)
        {
            return Result.Fail(WorkflowErrors.InvalidActorForScheduledTransition(
                context.InstanceId,
                context.Actor));
        }

        // Skip immediate execution if not re-entry (first call = schedule only)
        // When background job executes (IsReentry=true), it will execute immediately
        if (!context.IsReentry)
        {
            context.SkipImmediateExecution = true;
        }

        return Result.Ok();
    }

    /// <summary>
    /// Validates event trigger execution rules.
    /// Event transitions are the exclusive entry point of the event subsystem and are dispatched under
    /// the <see cref="ExecutionActor.System"/> actor.
    /// </summary>
    private static Result ValidateEventTrigger(TransitionExecutionContext context)
    {
        if (context.Actor != ExecutionActor.System)
        {
            return Result.Fail(WorkflowErrors.InvalidActorForEventTransition(
                context.InstanceId,
                context.Actor));
        }

        return Result.Ok();
    }
}
