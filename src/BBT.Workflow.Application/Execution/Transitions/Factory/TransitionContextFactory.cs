using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using BBT.Workflow.Runtime;
using System.Diagnostics;
using BBT.Aether.Results;

namespace BBT.Workflow.Execution.Transitions.Factory;

/// <inheritdoc />
public sealed class TransitionContextFactory(
    IInstanceRepository instanceRepository,
    IComponentCacheStore componentCacheStore,
    IRuntimeInfoProvider runtimeInfoProvider,
    IInstanceSecretPreloader? secretPreloader = null) : ITransitionContextFactory
{
    /// <inheritdoc />
    /// <summary>
    /// Creates a TransitionExecutionContext from the input.
    /// Railway chain: Validate Domain → Rehydrate Instance → Resolve State/Transition → Build Context
    /// </summary>
    public async Task<Result<TransitionExecutionContext>> CreateAsync(
        WorkflowExecutionContext input,
        CancellationToken cancellationToken)
    {
        using var activity = PipelineStepActivityHelper.StartTransitionActivity(
            "Transition.LoadContext", input.TransitionKey);
        activity?.SetTag("vnext.context.source", "storage");
        var result = await ValidateDomain(input.Domain)
            .BindAsync(_ => RehydrateInstanceAsync(input, activity, cancellationToken))
            .ThenAsync(data => Task.FromResult(ResolveStateAndTransition(data, input)))
            .MapAsync(data => BuildExecutionContext(data, input));

        if (!result.IsSuccess)
            activity?.SetStatus(ActivityStatusCode.Error, result.Error.Message);

        return result;
    }

    /// <summary>
    /// Validates the domain using runtime info provider.
    /// Converts potential validation exception to Result.Fail.
    /// </summary>
    private Result<string> ValidateDomain(string domain)
    {
        try
        {
            runtimeInfoProvider.Check(domain);
            return Result<string>.Ok(domain);
        }
        catch (Exception ex)
        {
            return Result<string>.Fail(
                WorkflowErrors.DomainValidationFailed(domain, ex.Message));
        }
    }

    /// <summary>
    /// Rehydrates the workflow and instance from storage.
    /// Combines GetFlowAsync and GetActiveAsync Results using Railway pattern.
    /// </summary>
    private Task<Result<(Definitions.Workflow Workflow, Instance Instance)>> RehydrateInstanceAsync(
        WorkflowExecutionContext input,
        Activity? activity,
        CancellationToken cancellationToken)
    {
        return ResolveWorkflowAsync(input, cancellationToken)
            .BindAsync(workflow =>
                UseCreatedOrLoadInstanceAsync(input, workflow, activity, cancellationToken)
                    .MapAsync(instance => (workflow, instance)));
    }

    /// <summary>
    /// The start hop of a request that has just created the instance takes that instance instead of
    /// reading the row back (<see cref="WorkflowExecutionContext.CreatedInstance"/>): it is attached
    /// Unchanged to this unit of work, then goes through the same post-load steps a loaded one does.
    /// A transition request takes the instance its intake read the same way
    /// (<see cref="WorkflowExecutionContext.IntakeInstance"/>). Each carrier is cleared first, so it serves exactly
    /// one context; anything that keeps it from being attached falls back to the load.
    /// </summary>
    private async Task<Result<Instance>> UseCreatedOrLoadInstanceAsync(
        WorkflowExecutionContext input,
        Definitions.Workflow workflow,
        Activity? activity,
        CancellationToken cancellationToken)
    {
        var created = input.CreatedInstance;
        input.CreatedInstance = null;
        var intake = input.IntakeInstance;
        input.IntakeInstance = null;

        if (created is not null
            && created.Id.ToString() == input.InstanceId
            && await instanceRepository.TryAttachHandedOverAsync(created, cancellationToken))
        {
            activity?.SetTag("vnext.context.source", "created");
            return await CompleteLoadAsync(created, cancellationToken);
        }

        // The intake's read of a transition request. A terminal one (the reserved cancel of a Faulted instance) is
        // loaded, so the load's own terminal admission decides it exactly as before.
        if (created is null
            && intake is not null
            && !intake.IsCompleted
            && intake.Id.ToString() == input.InstanceId
            && await instanceRepository.TryAttachHandedOverAsync(intake, cancellationToken))
        {
            activity?.SetTag("vnext.context.source", "intake");
            return await CompleteLoadAsync(intake, cancellationToken);
        }

        return await LoadInstanceAsync(input.InstanceId, AdmitsFaulted(workflow, input), cancellationToken);
    }

    /// <summary>
    /// A Faulted instance admits the reserved cancel only, and only to run inline (vnext#1252). The intake forces
    /// such a cancel to sync from its snapshot; an async request still reaching a Faulted row here faulted after
    /// that snapshot, and admitting it would queue a job the fault's own cleanup cancels — it is refused as before,
    /// and sent again it runs inline. A transition job re-enters with <c>sync: true</c>, so a queued cancel is
    /// still taken over in the pipeline.
    /// </summary>
    private static bool AdmitsFaulted(Definitions.Workflow workflow, WorkflowExecutionContext input)
        => workflow.IsCancelKey(input.TransitionKey) && input.Mode != ExecMode.Async;

    /// <summary>
    /// Uses the definition the caller already resolved for these coordinates when it supplied one,
    /// otherwise resolves it. The carried value was produced from this same context's
    /// Domain/WorkflowKey/WorkflowVersion, so reusing it cannot yield a different definition than
    /// resolving here would — it only avoids repeating the generation-token read and the deserialize.
    /// </summary>
    private Task<Result<Definitions.Workflow>> ResolveWorkflowAsync(
        WorkflowExecutionContext input,
        CancellationToken cancellationToken)
    {
        if (input.ResolvedWorkflow is { } carried)
            return Task.FromResult(Result<Definitions.Workflow>.Ok(carried));

        return componentCacheStore.GetFlowAsync(
            input.Domain, input.WorkflowKey, input.WorkflowVersion, cancellationToken);
    }

    /// <summary>
    /// Loads the active instance by identifier, wrapped in its own span so instance-load
    /// latency is attributable independent of the flow-cache lookup that precedes it.
    /// </summary>
    /// <param name="instanceId">The instance identifier.</param>
    /// <param name="admitsFaulted">True for the reserved cancel, the one request a Faulted instance
    /// admits (vnext#1252); the pipeline takes such an instance over before the cancel runs.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async Task<Result<Instance>> LoadInstanceAsync(
        string instanceId, bool admitsFaulted, CancellationToken cancellationToken)
    {
        using var activity = PipelineStepActivityHelper.StartOperationActivity("Instance.Load");
        var result = admitsFaulted
            ? await instanceRepository.GetActiveOrFaultedAsync(instanceId, cancellationToken)
            : await instanceRepository.GetActiveAsync(instanceId, cancellationToken);
        if (!result.IsSuccess)
        {
            activity?.SetStatus(ActivityStatusCode.Error, result.Error.Message);
            return result;
        }

        return await CompleteLoadAsync(result.Value!, cancellationToken);
    }

    /// <summary>
    /// What every instance the pipeline starts from goes through after it is tracked, whether it was
    /// loaded or handed over by the start path.
    /// </summary>
    private async Task<Result<Instance>> CompleteLoadAsync(Instance instance, CancellationToken cancellationToken)
    {
        // Incidents are never included with the aggregate; bring in the unresolved ones so the
        // pipeline (FinalizeTransitionStep resolve, Fault's upward payload, the script context's
        // Incident block) sees them. No query when the flag is false.
        await instanceRepository.LoadActiveIncidentsAsync(instance, cancellationToken);

        // Cache the row's x-encryption secret in one query, so a script's DecryptAsync (and the write funnel) open
        // values without another round trip. The row itself is never decrypted here.
        if (secretPreloader is not null && EncryptedValueFormat.MayContainToken(instance.LatestData?.Data.Json))
            await secretPreloader.PreloadAsync([instance.Id], cancellationToken);

        return Result<Instance>.Ok(instance);
    }

    /// <summary>
    /// Resolves the current state and transition using Railway pattern.
    /// Uses Map to transform GetState result - no throwing on domain errors.
    /// </summary>
    private Result<(Definitions.Workflow Workflow, Instance Instance, State CurrentState, Transition? Transition)>
        ResolveStateAndTransition(
            (Definitions.Workflow Workflow, Instance Instance) data,
            WorkflowExecutionContext input)
    {
        return data.Workflow.GetState(data.Instance.GetCurrentState)
            .Map(currentState =>
            {
                // In Resume mode, transition is optional (e.g., SubFlow completion scenarios)
                var transition = input.Mode == ExecMode.Resume
                    ? null
                    : ResolveTransition(data.Workflow, currentState, input.TransitionKey);

                return (data.Workflow, data.Instance, currentState, transition);
            });
    }

    /// <summary>
    /// Builds the final TransitionExecutionContext.
    /// </summary>
    private TransitionExecutionContext BuildExecutionContext(
        (Definitions.Workflow Workflow, Instance Instance, State CurrentState, Transition? Transition) data,
        WorkflowExecutionContext input)
    {
        var (traceId, spanId) = InitializeTelemetry();

        // A hop writes once, at its flush (IHopCommitter): its task journal rows are staged on the instance, and
        // its data appends (body, task outputs) merge in memory into one version. updateData keeps the short
        // funnel — it is not a hop of its own and its data is written at once — except in a history: none stage,
        // whose data is written once per stage. Both idempotent, so an inline follow-up hop keeps them.
        data.Instance.EnableTaskJournal();
        var transitionKey = data.Transition?.Key ?? input.TransitionKey;
        if (data.Workflow.SuppressesHistory || !data.Workflow.IsUpdateDataKey(transitionKey))
            data.Instance.EnableDataBuffering();

        var executionContext = new TransitionExecutionContext
        {
            // Identity
            Domain = input.Domain,
            InstanceId = data.Instance.Id,
            WorkflowKey = data.Workflow.Key,
            TransitionKey = data.Transition?.Key ?? input.TransitionKey,
            Trigger = data.Transition?.TriggerType ?? input.TriggerType,
            Actor = input.Actor,
            CorrelationId = input.CorrelationId ?? Guid.NewGuid().ToString("N"),
            CausationId = input.CausationId,
            ExecutionChainId = input.Execution?.ExecutionChainId ?? Guid.NewGuid().ToString("N"),
            ChainDepth = input.Execution?.ChainDepth ?? 0,
            RequestedAt = input.RequestedAt ?? DateTimeOffset.UtcNow,

            // Definitions
            Workflow = data.Workflow,
            Current = data.CurrentState,
            Transition = data.Transition,

            // Instance state
            Instance = data.Instance,
            Data = input.Data?.Attributes,
            // The hop's `input`: this request's attributes. A continuation, a fired timer and a SubFlow resume
            // carry none (their WorkflowExecutionContext has no Data), so it is null there.
            HopInput = input.Data?.Attributes,
            InstanceKey = input.Data?.Key,
            Tags = input.Data?.Tags,
            Stage = input.Data?.Stage,

            // Flags
            Mode = input.Mode,
            CallerMode = input.CallerMode,
            IsReentry = input.IsReentry,
            IsPreReserved = input.IsPreReserved,
            SubflowChainReserved = input.SubflowChainReserved,
            RetryOfTransitionRecordId = input.Retry?.TransitionId,
            IsErrorBoundaryTransition = input.IsErrorBoundaryTransition,
            Termination = input.Termination,

            // Telemetry
            TraceId = traceId,
            SpanId = spanId,
            Headers = ToCaseInsensitiveHeaders(input.Headers),
            RouteValues = new Dictionary<string, string?>(input.RouteValues)
        };

        // Configure pipeline directives
        if (input.Execution?.ResumeFrom.HasValue == true)
            executionContext.Directives.RequestResumeFrom(input.Execution.ResumeFrom.Value);

        if (input.Execution?.IsSubFlowResume == true)
            executionContext.Directives.MarkAsSubFlowResume(
                input.Execution.SubFlowResumeInstanceId,
                input.Execution.SubFlowResumeTerminalOutcome,
                input.Execution.SubFlowResumeSettledAt);

        if (input.Execution?.IsLongPollAckResume == true)
            executionContext.Directives.MarkAsLongPollAckResume();

        if (input.Execution?.IsTimeoutTransition == true)
            executionContext.Directives.MarkAsTimeoutTransition();

        return executionContext;
    }

    /// <summary>
    /// Builds a case-insensitive view of the request headers. HTTP headers are case-insensitive,
    /// but upstream hops may lower-case keys (e.g. <c>x-parent-instance-id</c>) while the runtime
    /// stamps the canonical form (<c>X-Parent-Instance-Id</c>). A case-insensitive dictionary makes
    /// both lookups (e.g. <c>TryGetValue</c>) and writes (replace, not duplicate) behave correctly.
    /// Copy uses last-wins so any case-variant duplicates collapse into a single entry.
    /// </summary>
    private static IReadOnlyDictionary<string, string?> ToCaseInsensitiveHeaders(
        IReadOnlyDictionary<string, string?>? headers)
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (headers is null)
            return result;

        foreach (var kv in headers)
            result[kv.Key] = kv.Value;

        return result;
    }

    /// <inheritdoc />
    public Result<TransitionExecutionContext> CreateFromPreloaded(
        WorkflowExecutionContext input,
        Definitions.Workflow workflow,
        Instance instance)
    {
        using var activity = PipelineStepActivityHelper.StartTransitionActivity(
            "Transition.LoadContext", input.TransitionKey);
        activity?.SetTag("vnext.context.source", "preloaded");
        var result = ResolveStateAndTransition((workflow, instance), input)
            .Map(data => BuildExecutionContext(data, input));
        if (!result.IsSuccess)
            activity?.SetStatus(ActivityStatusCode.Error, result.Error.Message);
        return result;
    }

    /// <summary>
    /// Resolves and validates the transition for the given trigger type.
    /// </summary>
    private static Transition? ResolveTransition(
        Definitions.Workflow workflow,
        State currentState,
        string transitionKey)
    {
        return workflow.ResolveTransition(transitionKey, currentState) ??
               workflow.FindTransitionInContext(transitionKey);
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
}
