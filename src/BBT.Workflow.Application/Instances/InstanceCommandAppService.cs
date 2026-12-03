using System.Diagnostics;
using System.Text.Json;
using BBT.Aether;
using BBT.Aether.Users;
using BBT.Workflow.Authorization;
using BBT.Workflow.Execution.LongPoll;
using BBT.Workflow.Gateway;
using BBT.Workflow.RepresentationEtag;
using BBT.Aether.Application.Services;
using BBT.Aether.BackgroundJob;
using BBT.Aether.Guids;
using BBT.Aether.Results;
using BBT.Aether.Uow;
using BBT.Workflow.BackgroundJobs.Handlers;
using BBT.Workflow.BackgroundJobs.Payloads;
using BBT.Workflow.Caching;
using BBT.Workflow.CurrentUser;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.Services;
using BBT.Workflow.Logging;
using BBT.Workflow.Telemetry;
using BBT.Workflow.Execution.Transitions.Services;
using BBT.Workflow.Execution.Validation;
using BBT.Workflow.Extentions;
using BBT.Workflow.Files;
using BBT.Workflow.Headers;
using BBT.Workflow.Runtime;
using BBT.Workflow.Definitions.Timer;
using Dapr.Jobs.Models;
using BBT.Workflow.Scripting;
using BBT.Workflow.SubFlow;
using BBT.Workflow.Tasks.Evaluation;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Instances;

/// <summary>
/// Application service for workflow instance commands (start, transition).
/// Lock management is delegated to TransitionPipeline for proper lifecycle scoping.
/// </summary>
public sealed class InstanceCommandAppService(
    IServiceProvider serviceProvider,
    IRuntimeInfoProvider runtimeInfoProvider,
    IWorkflowExecutionService workflowExecutionService,
    IComponentCacheStore componentCacheStore,
    IInstanceRepository instanceRepository,
    IInstanceDataWriteService instanceDataWriteService,
    IInstanceJobRepository instanceJobRepository,
    IBackgroundJobService backgroundJobService,
    IGuidGenerator guidGenerator,
    IHeaderService headerService,
    ITransitionDataMapper transitionDataMapper,
    ITransitionValidationService transitionValidationService,
    ITransitionAdmissionService transitionAdmissionService,
    IRepresentationEtagService representationEtagService,
    IInstanceDataReadService instanceDataReadService,
    IScriptContextFactory scriptContextFactory,
    ITimerEvaluator timerEvaluator,
    ITransitionAuthorizationManager transitionAuthorizationManager,
    IInstanceCancellationService cancellationService,
    ILongPollAckResumeService longPollAckResumeService,
    IInstanceCommandGateway instanceCommandGateway,
    IWorkflowOutputMappingService workflowOutputMappingService,
    IFileOffloadService fileOffloadService,
    IRequestRawBodyProvider rawBodyProvider,
    ISubflowProxyService subflowProxyService,
    ILogger<InstanceCommandAppService> logger)
    : ApplicationService(serviceProvider), IInstanceCommandAppService
{
    /// <inheritdoc />
    public async Task<Result<StartInstanceOutput>> StartAsync(
        StartInstanceInput input,
        CancellationToken cancellationToken = default)
    {
        runtimeInfoProvider.Check(input.Domain);
        // Step 1: Load workflow
        var workflowResult = await LoadWorkflowAsync(input.Domain, input.Workflow, input.Version, cancellationToken);
        if (!workflowResult.IsSuccess)
            return Result<StartInstanceOutput>.Fail(workflowResult.Error);

        var workflow = workflowResult.Value!;

        // A history-none parent only starts history-none SubFlow children (vnext#1006). Checked before
        // anything is persisted; the parent faults through its post-commit coordination path.
        if (input.Instance.ExtraProperties.RequiresHistoryNoneChild() && !workflow.SuppressesHistory)
        {
            var parentFlow = input.Instance.ExtraProperties.TryGetValue(DomainConsts.MetaDataKeys.Flow, out var flow)
                ? flow?.ToString()
                : null;
            var parentId = input.Instance.ExtraProperties.TryGetValue(DomainConsts.MetaDataKeys.Id, out var id)
                ? id?.ToString()
                : null;
            logger.SubFlowChildHistoryNotSuppressed(parentId, workflow.Key, workflow.Version);
            return Result<StartInstanceOutput>.Fail(
                WorkflowErrors.HistoryNoneSubFlowChildNotEligible(workflow.Key, workflow.Version, parentFlow));
        }

        // The start request opened the activation episode (the request middleware seeded its start
        // from the server span); name the trigger and the transition now that both are known.
        using var episode = WorkflowTraceLane.UseEpisode(
            TelemetryConstants.ActivationTriggers.Start, workflow.StartTransition?.Key);

        // Step 2: Check existing instance
        var existingInstanceResult = await CheckExistingInstanceAsync(input, cancellationToken);
        if (existingInstanceResult.HasValue)
        {
            if (input.Sync && existingInstanceResult.Value.IsSuccess)
                return await EnrichSyncOutputAsync(existingInstanceResult.Value.Value!, existingInstanceResult.Value.Value!.Id, workflow, input,
                    // Idempotent answer: no hop ran here (nothing admitted or swapped), so there is no `input`.
                    hopInput: null, cancellationToken);
            return existingInstanceResult.Value;
        }

        // Step 3-6: Continue with normal railway flow for NEW instances.
        // Order matters: PrepareInstanceAsync runs schema validation before persisting the instance,
        // ExecuteStartTransitionAsync dispatches the (sync or async) execution, and only after a
        // successful dispatch do we schedule the workflow timeout — otherwise a failed enqueue or
        // a 409 lock conflict would leave a dangling timeout job for an instance that never started.
        return await PrepareInstanceAsync(workflow, input, cancellationToken)
            .ThenAsync(data => ExecuteStartTransitionAsync(data, input, cancellationToken)
                .ThenAsync(async output =>
                {
                    await ScheduleWorkflowTimeoutIfConfiguredAsync(
                        data.Workflow, data.Instance, input.Instance.ExtraProperties, input.Instance.Attributes, cancellationToken);
                    return Result<StartInstanceOutput>.Ok(output);
                }))
            .OnSuccess(output =>
            {
                // Emitted while the start HTTP request is live: the log-record enrichers attach
                // the request id, closing the X-Request-Id ↔ instance-id join for the client.
                logger.InstanceStarted(output.Id, output.Key, input.Domain, input.Workflow, workflow.Version);
                AddWorkflowHeader(output, input);
            });
    }

    /// <summary>
    /// Checks if an active instance already exists before starting workflow creation.
    /// Implements idempotent behavior for active instances only (when StrictIdempotency is false).
    /// When StrictIdempotency is true (service-to-service calls), returns 409 Conflict.
    /// </summary>
    /// <returns>
    /// - null: No existing instance OR existing completed instance, continue with creation
    /// - Ok: Existing active instance found, return its current status (idempotent, only when StrictIdempotency is false)
    /// - Fail: Existing active instance found and StrictIdempotency is true (409 Conflict)
    /// </returns>
    private async Task<Result<StartInstanceOutput>?> CheckExistingInstanceAsync(
        StartInstanceInput input,
        CancellationToken cancellationToken)
    {
        var instanceId = input.Instance.Id;
        var instanceKey = input.Instance.Key;

        // Key path: only a non-terminal (Active/Busy) row occupies the key. A plain
        // FindByIdentifierAsync(key) uses FirstOrDefault with no status filter, so when terminal
        // history rows share the key it can return an arbitrary (possibly completed) row and let a
        // second active instance be created. FindActiveByKeyLeanAsync is the deterministic check.
        // Id path: a typed Guid — FindLeanByIdAsync probes the PK only. The generic identifier
        // resolver would, on a miss (every fresh subprocess start), fall back to comparing Key
        // against the id string: a second guaranteed-miss full-row query per start.
        // Both probes are include-free: only Id/Key/Status are read below.
        var existingInstance = !instanceKey.IsNullOrWhiteSpace()
            ? await instanceRepository.FindActiveByKeyLeanAsync(instanceKey, cancellationToken)
            : instanceId.HasValue
                ? await instanceRepository.FindLeanByIdAsync(instanceId.Value, cancellationToken)
                : null;

        if (existingInstance is null)
            return null; // No existing instance, continue with creation

        if (existingInstance.IsCompleted)
            return null; // Completed instance, allow creating new one

        // Strict idempotency: Return 409 Conflict for service-to-service calls
        // This prevents false positive correlations in SubFlow/SubProcess scenarios
        if (input.StrictIdempotency)
        {
            logger.LogWarning(
                "Strict idempotency check failed: Active instance already exists with key '{InstanceKey}' or id '{InstanceId}'",
                instanceKey, existingInstance.Id);

            return Result<StartInstanceOutput>.Fail(
                WorkflowErrors.ActiveInstanceAlreadyExists(existingInstance.Id, instanceKey));
        }

        // Default idempotent behavior for client calls
        return Result<StartInstanceOutput>.Ok(new StartInstanceOutput
        {
            Id = existingInstance.Id,
            Key = existingInstance.Key,
            Status = existingInstance.Status,
            FlowVersion = existingInstance.FlowVersion
        });
    }

    /// <inheritdoc />
    public async Task<Result> AcknowledgeLongPollAsync(
        AcknowledgeLongPollInput input,
        CancellationToken cancellationToken = default)
    {
        runtimeInfoProvider.Check(input.Domain);

        var instanceResult = await instanceRepository.GetActiveAsync(input.Instance, cancellationToken);
        if (!instanceResult.IsSuccess)
            return Result.Fail(instanceResult.Error);

        var instance = instanceResult.Value!;

        // Not the awaiting instance — descend the active SubFlow chain (local or cross-domain via the
        // gateway) to the instance that actually paused. The State function follows the same SubFlow
        // chain downward, so the awaiting instance is the deepest active subflow child.
        if (!instance.IsAwaitingLongPollAck)
        {
            var sub = instance.Subflow;
            if (sub is not null)
            {
                // The one chain descent in the codebase that had no descend span. Every other
                // descent — the five built-in function helpers, the authorize forward, the retry —
                // opens one; InstanceRetryAppService explicitly argues why. Without it a
                // same-domain ack hop produced no span at all (the local gateway creates a DI
                // scope, not a span), so the cheap hop was invisible while the cross-domain one
                // showed up as a bare HttpClient call.
                using var descent = InstanceReadActivityHelper.StartDescendScope(
                    runtimeInfoProvider,
                    sub.SubFlowDomain,
                    sub.SubFlowName,
                    sub.SubFlowInstanceId.ToString(),
                    instance.Id.ToString(),
                    TelemetryConstants.DescentFunctions.Ack);

                return await instanceCommandGateway.AcknowledgeLongPollAsync(new AcknowledgeLongPollInput
                {
                    Domain = sub.SubFlowDomain,
                    Workflow = sub.SubFlowName,
                    Instance = sub.SubFlowInstanceId.ToString(),
                    Version = sub.SubFlowVersion,
                    Role = input.Role,
                    Headers = input.Headers
                }, cancellationToken);
            }

            // Idempotent: nothing awaiting anywhere in the chain (already resumed or fallback fired).
            return Result.Ok();
        }

        var workflowResult = await LoadWorkflowAsync(input.Domain, input.Workflow, input.Version, cancellationToken);
        if (!workflowResult.IsSuccess)
            return Result.Fail(workflowResult.Error);

        var workflow = workflowResult.Value!;

        // The long-poll acknowledge is NOT authorized here. Enforcement of the interaction's
        // roles/rule arm belongs to the Internal Gateway, which asks `GET .../functions/authorize?ack=true`
        // — that target admits through the very same ILongPollInteractionGate, so the `rule` arm (a C#
        // script no gateway can evaluate itself) is still covered, by a question rather than by a guard.
        // What remains here is the endpoint's own idempotency: descend to the awaiting leaf, or answer Ok.

        // Best-effort cancel the fallback timeout job; the token guard in the resume path keeps the
        // operation safe even if cancellation is missed.
        await cancellationService.ProcessStateTransitionsCancellationAsync(
            instance.Id, sourceState: null, [LongPollAckConstants.JobKey], cancellationToken);

        return await longPollAckResumeService.ResumeAsync(
            workflow.Domain, workflow.Key, workflow.Version, instance.Id, cancellationToken);
    }

    /// <summary>
    /// Step 2: Loads the workflow definition from the component cache.
    /// </summary>
    /// <remarks>
    /// This used to short-circuit on a scope-held definition (the retired <c>IWorkflowContext</c>),
    /// but that memo compared the KEY only — a request pinning a version silently got whatever
    /// version the scope happened to hold. The component cache already answers a repeat read from
    /// its in-process layer, so the memo bought little and risked the wrong definition.
    /// </remarks>
    private async Task<Result<Definitions.Workflow>> LoadWorkflowAsync(
        string domain,
        string workflow,
        string? version,
        CancellationToken cancellationToken)
    {
        var workflowResult = await componentCacheStore.GetFlowAsync(
            domain, workflow, version, cancellationToken);

        return workflowResult.IsSuccess
            ? Result<Definitions.Workflow>.Ok(workflowResult.Value!)
            : Result<Definitions.Workflow>.Fail(workflowResult.Error);
    }

    /// <summary>
    /// Step 3: Prepares the instance (create, configure, persist) in one transaction that is committed
    /// only when every step succeeded; a failed step rolls it back and leaves no instance. The start
    /// transition runs after this commit, so its own failure keeps the committed instance.
    /// Railway chain: Create Instance → Validate → x-storage swap → Persist → Map Data
    /// </summary>
    private async Task<Result<(Definitions.Workflow Workflow, Instance Instance)>> PrepareInstanceAsync(
        Definitions.Workflow workflow,
        StartInstanceInput input,
        CancellationToken cancellationToken)
    {
        // Everything that makes the instance exist — aggregate construction, start-transition
        // validation, the INSERT, the initial data version and the commit that makes them durable —
        // ran unnamed inside the start transaction; only the inner Instance.AppendData was visible.
        using var activity = PipelineStepActivityHelper.StartOperationActivity("Instance.Create");
        activity?.SetTag(TelemetryConstants.TagNames.Flow, workflow.Key);
        activity?.SetTag(TelemetryConstants.TagNames.FlowVersion, workflow.Version);
        // What the caller asked for (floating, "latest" or explicit); FlowVersion above is what it resolved to.
        activity?.SetTag(TelemetryConstants.TagNames.FlowVersionRequested, input.Version);
        activity?.SetTag(TelemetryConstants.TagNames.InstanceDataAppended, input.Instance.Attributes != null);

        await using var uow = UnitOfWorkManager.Begin(
            new UnitOfWorkOptions { Scope = UnitOfWorkScopeOption.RequiresNew, IsTransactional = true });
        var result = await CreateAndPrepareInstanceAsync(
                workflow,
                input.Instance.Id ?? guidGenerator.Create(),
                input.Instance.Key,
                input.Instance.Tags?.ToList(),
                input.Instance.Stage,
                input.Instance.ExtraProperties,
                input.Sync,
                input.Instance.Callback,
                cancellationToken)
            .ThenAsync(instance => ValidateStartTransitionAsync(workflow, instance, input, cancellationToken))
            .ThenAsync(instance => OffloadStartFilesAsync(workflow, instance, input, cancellationToken))
            .ThenAsync(instance => PersistInstanceAsync(workflow, instance, cancellationToken))
            .ThenAsync(data => MapAndAppendInstanceDataAsync(data, input, cancellationToken));

        // Creating the instance is all or nothing. The INSERT runs before the start mapping and the
        // initial data version; committing a failed result kept that instance without its data. Its
        // key or id then answered every retry with the empty instance (CheckExistingInstanceAsync), a
        // child stayed Busy (sub-items are created Busy), and its parent's retry went to the leftover
        // child instead of restarting the start.
        if (!result.IsSuccess)
        {
            await uow.RollbackAsync(cancellationToken);
            activity?.SetStatus(ActivityStatusCode.Error, result.Error.Message);
            // transientInput (vnext#1237): no start hop will run to drop the values the start validation admitted.
            input.TransientInput?.Clear();
            return result;
        }

        await uow.CommitAsync(cancellationToken);
        activity?.SetTag(TelemetryConstants.TagNames.InstanceId, result.Value.Instance.Id.ToString());
        return result;
    }

    /// <summary>
    /// Validates the start transition for the instance.
    /// Uses MatchAsync to convert non-generic Result to Result&lt;Instance&gt;.
    /// </summary>
    private Task<Result<Instance>> ValidateStartTransitionAsync(
        Definitions.Workflow workflow,
        Instance instance,
        StartInstanceInput input,
        CancellationToken cancellationToken)
    {
        // transientInput (vnext#1237): a start transition that declares it validates through the payload-returning variant,
        // which takes the fields out; every other start keeps the plain validation.
        if (workflow.StartTransition?.HasTransientInput == true)
            return ValidateAndAdmitStartAsync(workflow, instance, input, cancellationToken);

        return transitionValidationService.ValidateStartTransitionAsync(
                workflow,
                instance,
                workflow.StartTransition,
                input.Instance.Attributes,
                runtimeInfoProvider,
                input.Headers,
                cancellationToken)
            .MatchAsync(
                onSuccess: () => Result<Instance>.Ok(instance),
                onFailure: error =>
                {
                    logger.StartTransitionValidationFailed(instance.Id, error.Code);
                    return Result<Instance>.Fail(error);
                });
    }

    /// <summary>
    /// The start validation of a start transition that declares <c>transientInput</c> (vnext#1237): the rest of the start —
    /// the x-storage swap, the instance row, the start mapping, the start hop and its record — continues with the payload
    /// the validation admitted, and the values travel in memory on <paramref name="input"/>.
    /// </summary>
    private Task<Result<Instance>> ValidateAndAdmitStartAsync(
        Definitions.Workflow workflow,
        Instance instance,
        StartInstanceInput input,
        CancellationToken cancellationToken)
    {
        return transitionValidationService.ValidateStartTransitionPayloadAsync(
                new StartPayloadValidation(
                    workflow,
                    instance,
                    workflow.StartTransition,
                    input.Instance.Attributes,
                    runtimeInfoProvider,
                    input.Headers,
                    input.TrustedPayload),
                cancellationToken)
            .MatchAsync(
                onSuccess: admitted =>
                {
                    input.Instance.Attributes = admitted.Data switch
                    {
                        System.Text.Json.JsonElement element => element,
                        null => null,
                        var other => System.Text.Json.JsonSerializer.SerializeToElement(other)
                    };
                    input.TransientInput = admitted.TransientInput;
                    return Result<Instance>.Ok(instance);
                },
                onFailure: error =>
                {
                    logger.StartTransitionValidationFailed(instance.Id, error.Code);
                    return Result<Instance>.Fail(error);
                });
    }

    /// <summary>
    /// x-storage on start (spec §3): swap file content for handles after validation and before the
    /// instance row exists, so a store failure creates no instance and a retry with the same key is not
    /// turned into an idempotent no-op. The start transition later runs with
    /// <c>PayloadSchemaValidated</c> and reuses the swapped attributes. A start has no LatestData, so an
    /// external content-less reference is always rejected.
    /// </summary>
    private async Task<Result<Instance>> OffloadStartFilesAsync(
        Definitions.Workflow workflow,
        Instance instance,
        StartInstanceInput input,
        CancellationToken cancellationToken)
    {
        // Not applicable ⇒ no work and no span (trace-span-tree: non-applicable steps leave no trace).
        if (input.Instance.Attributes is not { ValueKind: JsonValueKind.Object })
            return Result<Instance>.Ok(instance);
        // Nothing file-shaped in the attributes ⇒ nothing to swap or check, whatever the schema declares: no schema load.
        if (!FileNodeWalker.AnyFileShapedNode(input.Instance.Attributes.Value))
            return Result<Instance>.Ok(instance);
        // A master schema that cannot be loaded fails closed (503 FileSchemaUnavailable, no instance row) when the
        // attributes could carry a file; otherwise the start proceeds with no fields.
        var resolved = FileStorageFields.ForPayload(
            await fileOffloadService.GetFieldsAsync(workflow, cancellationToken), input.Instance.Attributes.Value);
        if (!resolved.IsSuccess)
            return Result<Instance>.Fail(resolved.Error);
        var fields = resolved.Value!;
        if (fields.Count == 0)
            return Result<Instance>.Ok(instance);

        using var activity = PipelineStepActivityHelper.StartTransitionActivity(
            "Files.Offload", workflow.StartTransition?.Key);
        var result = await fileOffloadService.OffloadAsync(new FileOffloadRequest(
            workflow,
            instance.Id,
            input.Instance.Attributes,
            LatestData: null,
            input.TrustedPayload ? FileOffloadMode.Trusted : FileOffloadMode.External,
            fields), cancellationToken);
        if (!result.IsSuccess)
        {
            activity?.SetStatus(ActivityStatusCode.Error, result.Error.Code);
            return Result<Instance>.Fail(result.Error);
        }

        if (result.Value!.Changed)
        {
            input.Instance.Attributes = result.Value.Payload;
            // Scripts read ScriptContext.RawBody, which is whatever the provider returns: a client start
            // must expose the handles, never the bytes (the envelope's other members are kept). A trusted
            // start (subflow input, trigger task) has no raw body of its own and must not overwrite the
            // outer request's.
            if (!input.TrustedPayload)
                rawBodyProvider.ReplaceRawBodyAttributes(result.Value.Payload);
        }

        return Result<Instance>.Ok(instance);
    }

    /// <summary>
    /// Persists the instance to the repository (data-less — the initial data version is
    /// appended AFTERWARDS through the write service, so its row lock has a row to grab).
    /// Infrastructure errors (DB connection, etc.) propagate to middleware - not wrapped in Result.
    /// </summary>
    private async Task<Result<(Definitions.Workflow Workflow, Instance Instance)>> PersistInstanceAsync(
        Definitions.Workflow workflow,
        Instance instance,
        CancellationToken cancellationToken)
    {
        using var activity = PipelineStepActivityHelper.StartOperationActivity("Instance.Persist");
        await instanceRepository.InsertAsync(instance, true, cancellationToken);
        return Result<(Definitions.Workflow, Instance)>.Ok((workflow, instance));
    }

    /// <summary>
    /// Maps the start payload and appends the initial data version IMMEDIATELY through the
    /// InstanceData write service (identity computed under the per-instance row lock).
    /// </summary>
    private async Task<Result<(Definitions.Workflow Workflow, Instance Instance)>> MapAndAppendInstanceDataAsync(
        (Definitions.Workflow Workflow, Instance Instance) data,
        StartInstanceInput input,
        CancellationToken cancellationToken)
    {
        if (input.Instance.Attributes == null)
            return Result<(Definitions.Workflow, Instance)>.Ok(data);

        return await transitionDataMapper.MapTransitionDataAsync(
                input.Instance.Attributes,
                data.Workflow.StartTransition,
                data.Workflow,
                data.Instance,
                input.Headers,
                onScriptFailure: ex => logger.StartTransitionMappingFailed(
                    data.Workflow.Key, data.Workflow.StartTransition.Key, data.Instance.Id, ex),
                // The start hop's actor, as ToExecutionContext leaves it for the start pipeline (User): a declarative
                // output block's `user` is the starting caller.
                actor: Shared.ExecutionActor.User,
                cancellationToken: cancellationToken,
                transientInput: input.TransientInput)
            .TapAsync(async mappedData =>
            {
                // history: none (vnext#1006) writes no initial row: the start transition maps the same
                // payload again in the pipeline, where the data is buffered until the single write.
                if (mappedData != null && !data.Workflow.SuppressesHistory)
                {
                    await instanceDataWriteService.AppendAsync(
                        data.Instance,
                        new JsonData(mappedData),
                        data.Workflow.StartTransition.VersionStrategy,
                        cancellationToken,
                        data.Workflow);
                }
            })
            .MapAsync(_ => data);
    }

    /// <summary>
    /// The run's committed instance when the sync response may be projected from it, else null (the enrichment
    /// then reads the row). The post-commit settlement — the instance a hop that entered a SubFlow hands back —
    /// loads the latest data row by the CALLER's mode (<c>PostCommitParentMutationService.NeedsLatestDataForSettle</c>),
    /// not the effective one. A start or transition the definition forces to sync (<c>executionType: S</c>) for a
    /// caller that sent <c>sync=false</c> therefore comes back without its data, and projecting it answered
    /// 200 with no <c>attributes</c>. The settle rule cannot use the effective mode instead: jobs and inline
    /// continuations also run with <c>Mode = Sync</c> and would all load a row nobody projects.
    /// </summary>
    internal static Instance? ReusableForResponse(Instance? pipelineInstance, ExecMode callerMode) =>
        callerMode == ExecMode.Sync ? pipelineInstance : null;

    /// <summary>
    /// Whether the start hop may take the created instance instead of loading it
    /// (<see cref="WorkflowExecutionContext.CreatedInstance"/>). Sync only: an async start's accept and its
    /// job keep their own loads. Not for <c>history: none</c>: its creation buffers the payload in memory,
    /// which a loaded instance would not carry, so the hop would see different data.
    /// </summary>
    internal static bool HandsCreatedInstanceToStartHop(Definitions.Workflow workflow, ExecMode mode) =>
        mode == ExecMode.Sync && !workflow.SuppressesHistory;

    /// <summary>
    /// Whether <see cref="MapAndAppendInstanceDataAsync"/> stored the start payload exactly as the start hop will
    /// carry it: there was a payload, the flow keeps history (a <c>history: none</c> creation writes no row), and the
    /// start transition maps nothing, so the mapper handed the payload through unchanged. Only then is the hop's own
    /// append a guaranteed no-op that may be skipped.
    /// </summary>
    internal static bool CreationStoredStartPayload(Definitions.Workflow workflow, StartInstanceInput input) =>
        input.Instance.Attributes is not null
        && !workflow.SuppressesHistory
        && workflow.StartTransition is { HasDataMapping: false };

    /// <summary>
    /// Step 4: Executes the start transition.
    /// Lock management is handled by TransitionPipeline for proper lifecycle scoping.
    /// Underlying service returns Result - unexpected exceptions propagate to middleware.
    /// </summary>
    private Task<Result<StartInstanceOutput>> ExecuteStartTransitionAsync(
        (Definitions.Workflow Workflow, Instance Instance) data,
        StartInstanceInput input,
        CancellationToken cancellationToken)
    {
        var context = input.ToExecutionContext(data.Instance.Id, data.Workflow.StartTransition.Key);

        // #1003: the definition overrides the caller's sync query parameter for the START, too — the
        // start transition's executionType (inner) wins over the flow's (outer). ToExecutionContext set
        // Mode/CallerMode from Sync; keep CallerMode (what the caller asked) and override Mode with the
        // effective mode so the strategy factory dispatches sync/async per the definition.
        // EXCEPT runtime-internal calls: subflow start/forward set SuppressResponseEnrichment and force
        // sync=true so the parent can await the child to a rest point — executionType must NOT flip that
        // to async (the child would only be enqueued and the parent would proceed on an unfinished child).
        var callerMode = input.Sync ? ExecMode.Sync : ExecMode.Async;
        context.CallerMode = callerMode;
        if (input.SuppressResponseEnrichment)
        {
            context.Mode = callerMode;
        }
        else
        {
            context.Mode = ExecutionModeResolver.Resolve(
                data.Workflow.StartTransition?.ExecutionType, data.Workflow.ExecutionType, callerMode);
            TagExecutionMode(callerMode, context.Mode,
                data.Workflow.StartTransition?.ExecutionType, data.Workflow.ExecutionType);
        }

        // transientInput (vnext#1237) outranks every level: a queued start is stored with its body. Publish requires
        // executionType "S" on such a start transition; this also covers a definition published before the rule.
        if (data.Workflow.StartTransition?.HasTransientInput == true)
            context.Mode = ExecMode.Sync;

        // The definition and the payload verdict both travel with the request: the start already
        // resolved this flow, and it already validated the payload against the start transition's
        // schema — necessarily so, because that check has to happen before the instance row is
        // persisted, which is earlier than any execution entry runs.
        context.ResolvedWorkflow = data.Workflow;
        context.PayloadSchemaValidated = true;
        context.InitialDataPersisted = CreationStoredStartPayload(data.Workflow, input);

        // Creation is the reservation: a sub-item is persisted Busy at creation (IsSubItem seed
        // in CreateAndPrepareInstanceAsync), and this request — the one that just created the
        // row — owns it. Without this, the child's own start transition classifies as Normal
        // and rejects itself with 409 against its birth-Busy status. Regular instances are
        // created Active and keep the normal reserve path. Applies uniformly to sync/async and
        // local/cross-domain subflow starts, since every start funnels through here.
        context.IsPreReserved = data.Instance.IsBusy;

        // The sync start hop takes the instance this request has just committed instead of reading the
        // row back (two SELECTs per start: the instance with its data row, and its correlations).
        context.CreatedInstance = HandsCreatedInstanceToStartHop(data.Workflow, context.Mode) ? data.Instance : null;

        // Exactly the requests that run the enrichment below, which re-reads the row: only they may take a
        // skipped settlement's status from that read (TransitionRunner.IsSettleFreeClientHandoff).
        context.ResponseRereadsInstance = context.Mode == ExecMode.Sync && !input.SuppressResponseEnrichment;

        // Execute transition - lock is managed by TransitionPipeline
        return workflowExecutionService
            .ExecuteTransitionAsync(context, cancellationToken)
            .MapAsync(transitionOutput =>
            {
                var startOutput = new StartInstanceOutput
                {
                    Id = data.Instance.Id,
                    Key = data.Instance.Key,
                    Status = transitionOutput.Status,
                    FlowVersion = data.Instance.FlowVersion,
                    // Stamp the effective sync/async outcome from context.Mode (the mode we resolved and
                    // dispatched on) so the controller shapes 200 vs 202 by what actually ran, not the caller's
                    // sync query parameter (#1003). Authoritative here — the output may have been built by the
                    // post-commit settle path (subflow start), which does not carry it.
                    ExecutedAsync = context.Mode == ExecMode.Async,
                    // The committed instance the run ended with — the settlement's own reload when the start
                    // handed off to a SubFlow (loaded with its latest data for a sync caller precisely so the
                    // response can be projected from it). Enrichment reuses it unless it is Busy, exactly as
                    // on the transition path; dropping it here made every sync start read the row again.
                    PipelineInstance = ReusableForResponse(transitionOutput.PipelineInstance, callerMode),
                    StatusFromResponseRead = transitionOutput.StatusFromResponseRead
                };

                // A runtime-internal sync start (cross-domain sub start) skips the enrichment below but
                // still answers with the child's state (vnext#1182). Read off the instance the pipeline
                // already holds — the same snapshot Status came from, so the pair is consistent — and
                // never off the database: this surface stays identity-only in cost.
                if (context.Mode == ExecMode.Sync && input.SuppressResponseEnrichment)
                {
                    ApplySyncState(startOutput, transitionOutput.PipelineInstance);
                    // The child's latest sub:state-changed, for a parent in another domain whose copy
                    // of it the child domain's Inbox drops (SubflowStarter applies it). Same snapshot.
                    startOutput.SubState = SubStateSnapshot.From(transitionOutput.PipelineInstance);
                }

                return startOutput;
            })
            // Enrich by the EFFECTIVE mode, not the caller's query parameter (#1003): a definition-forced
            // sync run returns the full instance, a forced-async accept returns identity only — so the body
            // matches the 200/202 the controller shapes from ExecutedAsync.
            .ThenAsync(output => context.Mode == ExecMode.Sync && !input.SuppressResponseEnrichment
                ? EnrichSyncOutputAsync(output, output.Id, data.Workflow, input,
                    // Offloaded in place before the instance row (ApplyFileOffloadAsync): handles, never bytes.
                    hopInput: input.Instance.Attributes, cancellationToken)
                : Task.FromResult(Result<StartInstanceOutput>.Ok(output)));
    }

    /// <summary>
    /// Schedules a workflow timeout job if the workflow has a timeout configuration.
    /// When extraProperties contains a timeout override (set by SubflowStarter), it takes precedence over the workflow's own timeout.
    /// When a mapping script is configured, it is evaluated to determine the timeout schedule dynamically.
    /// If mapping fails, the static Timer.Duration is used as fallback.
    /// </summary>
    private async Task ScheduleWorkflowTimeoutIfConfiguredAsync(
        Definitions.Workflow workflow,
        Instance instance,
        ExtraPropertyDictionary extraProperties,
        JsonElement? startInput,
        CancellationToken cancellationToken)
    {
        // The SubFlow override (if any) wins over the workflow's own timeout — resolved through the
        // SINGLE resolver the fire path and the state function's timeout block also call, so the
        // instant armed here, the target fired later and the deadline published to clients can
        // never disagree. See InstanceMetadataExtensions.ResolveEffectiveTimeout.
        //
        // The parse used to sit here, OUTSIDE the try below: a malformed
        // subflow.timeout_override threw straight out of the start request, even though a
        // scheduling failure a few lines down is deliberately swallowed so that a timeout stays a
        // backstop and never fails a start. The resolver degrades instead and reports it.
        var effectiveTimeout = extraProperties.ResolveEffectiveTimeout(workflow, out var overrideMalformed);

        if (overrideMalformed)
        {
            logger.TimeoutOverrideMalformed(instance.Id, workflow.Key);
        }

        // Check if there is any timeout configuration to schedule
        if (effectiveTimeout == null)
        {
            return;
        }

        // The timeout arm is the start request's tail: a schedule resolve (possibly a script), a
        // Dapr scheduler round-trip and a job row, none of which had a name in the trace.
        using var scheduleActivity = PipelineStepActivityHelper.StartOperationActivity("Instance.Timeout.Schedule");
        scheduleActivity?.SetTag(TelemetryConstants.TagNames.InstanceId, instance.Id.ToString());

        try
        {
            var jobName = JobName.ForTimeout(instance.Id, runtimeInfoProvider.JobDomain(workflow.Domain));
            scheduleActivity?.SetTag(TelemetryConstants.TagNames.JobName, jobName.Value);
            var activity = Activity.Current;
            var payload = new WorkflowTimeoutPayload
            {
                JobName = jobName.Value,
                Domain = workflow.Domain,
                InstanceId = instance.Id,
                FlowName = workflow.Key,
                Version = workflow.Version,
                TraceParent = activity?.Id,
                TraceState = activity?.TraceStateString
            };

            var resolvedSchedule = await ResolveTimeoutScheduleAsync(
                effectiveTimeout, workflow, instance, startInput, cancellationToken);

            // One instant feeds the scheduler arming, the timeoutAt metadata and the persisted
            // ExecuteAt — separate clock reads would make the three disagree for Duration schedules.
            var timeoutAt = resolvedSchedule.ResolveExecuteAt(DateTimeOffset.UtcNow);
            var schedule = DaprJobSchedule.FromDateTime(timeoutAt).ExpressionValue;

            var metadata = new Dictionary<string, object>
            {
                ["domain"] = workflow.Domain,
                ["flowName"] = workflow.Key,
                ["instanceId"] = instance.Id.ToString(),
                ["timeoutAt"] = timeoutAt.UtcDateTime.ToString("O")
            };

            // Enqueue the timeout job
            // directly: true arms the scheduler as part of the enqueue, like every other job type in
            // this codebase. Omitting it persisted the row as Pending and called nobody, leaving the
            // timeout to the background-job arming poller — which is disabled
            // (BackgroundJob:WithHostedService = false), so workflow timeouts were never armed and
            // never fired: no error, no log, the row just sat there.
            var jobId = await backgroundJobService.EnqueueAsync(
                FlowTimeoutJobHandler.HandlerName,
                jobName.Value,
                payload,
                schedule,
                metadata,
                directly: true,
                cancellationToken: cancellationToken);

            // Track the job in the database
            await instanceJobRepository.InsertAsync(
                InstanceJob.Create(
                    jobId,
                    jobName,
                    jobId,
                    workflow.Domain,
                    workflow.Key,
                    instance.Id,
                    timeoutAt
                ),
                true,
                cancellationToken);

            logger.WorkflowTimeoutScheduled(instance.Id, effectiveTimeout.Timer.Duration, timeoutAt.UtcDateTime);
        }
        catch (Exception ex)
        {
            logger.WorkflowTimeoutSchedulingFailed(ex, instance.Id);
            scheduleActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            // Don't throw - timeout scheduling failure should not prevent workflow start
        }
    }

    /// <summary>
    /// Resolves the timeout schedule, trying mapping first (if configured) with static duration as fallback.
    /// </summary>
    private async Task<TimerSchedule> ResolveTimeoutScheduleAsync(
        WorkflowTimeout effectiveTimeout,
        Definitions.Workflow workflow,
        Instance instance,
        JsonElement? startInput,
        CancellationToken cancellationToken)
    {
        if (effectiveTimeout.Mapping != null)
        {
            var scriptContext = await scriptContextFactory.NewBuilder(instanceRepository)
                .WithWorkflow(workflow)
                .WithInstance(instance)
                .WithRuntime(runtimeInfoProvider)
                .WithTransition(effectiveTimeout.Key)
                .WithBody(instance.LatestData?.Data ?? new JsonData("{}"))
                .BuildAsync(cancellationToken)
                // Armed by the start hop: `input` is the start request's attributes.
                .WithHopInputAsync(startInput);

            var mappingResult = await timerEvaluator.EvaluateAsync(
                effectiveTimeout.Mapping, scriptContext, cancellationToken);

            if (mappingResult.IsSuccess)
            {
                logger.TimeoutMappingResolved(instance.Id, mappingResult.Value!.ScheduleType.ToString());
                return mappingResult.Value!;
            }

            logger.TimeoutMappingFallback(
                instance.Id,
                effectiveTimeout.Timer.Duration,
                mappingResult.Error.Message ?? mappingResult.Error.Code);
        }

        // Static fallback: parse ISO 8601 duration
        var timeoutDuration = System.Xml.XmlConvert.ToTimeSpan(effectiveTimeout.Timer.Duration);
        var timeoutDateTime = DateTime.UtcNow.Add(timeoutDuration);
        return TimerSchedule.FromDateTime(timeoutDateTime);
    }

    /// <summary>
    /// Step 5: Adds workflow header to response.
    /// </summary>
    private void AddWorkflowHeader(StartInstanceOutput output, StartInstanceInput input)
    {
        headerService.AddHeader(
            WorkflowInfo.Name,
            WorkflowInfo.Generate(runtimeInfoProvider.Domain, input.Workflow, input.Version, output.Id)
        );
    }

    /// <inheritdoc />
    public async Task<Result<TransitionOutput>> TransitionAsync(
        string instance,
        string transitionKey,
        TransitionInput input,
        CancellationToken cancellationToken = default)
    {
        runtimeInfoProvider.Check(input.Domain);

        // The request opened the activation episode (seeded by the request middleware from the
        // server span); name it. An entry point that already classified itself — an event
        // delivery, a relayed subflow forward — keeps its trigger, only the key is refreshed.
        using var episode = WorkflowTraceLane.UseEpisode(TelemetryConstants.ActivationTriggers.Manual, transitionKey); // skipcq: CS-W1100 — the episode scope ends on dispose

        // 1) Light Busy check FIRST — a single-row projection (no DataList, no includes) so a
        //    Busy rejection never pays the full aggregate load. The snapshot also carries the
        //    bound Flow/FlowVersion, so the workflow definition is resolved ONCE here (from the
        //    component cache) and reused for the rest of the request. Classification decides the
        //    fast-fail: cancel/exit/updateData are exempt, and a Busy parent with an active
        //    SubFlow is not rejected here — a forwardable request is proxied to the subflow below
        //    (step 3), anything else runs on the parent. This is a fast-fail only — the
        //    authoritative decision is the reserve under the status lock.
        InstanceExecutionSnapshot? snapshot;
        Definitions.Workflow? workflowDefinition = null;
        // Named because it is the head of every transition request and used to sit unattributed
        // under the server span: the projection and the definition resolve, with the Busy verdict.
        using (var intake = PipelineStepActivityHelper.StartTransitionActivity(
                   "Transition.Intake", transitionKey))
        {
            snapshot = await instanceRepository.GetExecutionSnapshotAsync(instance, cancellationToken);

            if (snapshot is not null)
            {
                intake?.SetTag(TelemetryConstants.TagNames.InstanceBusy, snapshot.IsBusy);
                var snapshotWorkflow = await LoadWorkflowAsync(
                    input.Domain, snapshot.Flow!, snapshot.FlowVersion, cancellationToken);
                if (!snapshotWorkflow.IsSuccess)
                    return Result<TransitionOutput>.Fail(snapshotWorkflow.Error);

                workflowDefinition = snapshotWorkflow.Value!;

                // input.ChainReserved exempts the relay: the accept that admitted the request already
                // reserved this instance's Busy flag as part of its SubFlow chain reserve, so the Busy
                // it finds here is its own. Server-internal — see TransitionInput.ChainReserved.
                if (snapshot is { IsBusy: true, HasActiveSubFlow: false }
                    && !input.ChainReserved
                    && transitionAdmissionService.ClassifyKey(workflowDefinition, transitionKey)
                        == AdmissionKind.Normal)
                {
                    logger.TransitionRejectedInstanceBusy(snapshot.Id, transitionKey);
                    return Result<TransitionOutput>.Fail(
                        WorkflowErrors.InstanceBusy(snapshot.Id, transitionKey));
                }
            }
        }

        // 2) Admitted. The intake does NOT materialize the aggregate: everything left to do here —
        //    build the dispatch context, stamp the response headers — reads Id/Flow/FlowVersion/Key,
        //    all of which the projection above already carries. The execution entry loads the
        //    aggregate for real, in its own scope and DbContext; loading it here as well was a
        //    second ~20 ms round trip for a copy that could not be handed across that boundary.
        // Reproduced verbatim from the aggregate load this replaces (EfCoreInstanceRepository's
        // GetResultAsync): same code, same message. WorkflowErrors.InstanceNotFound is a DIFFERENT
        // code (NotFoundInstanceData) despite the name, and using it here would silently change the
        // error a client sees for an unknown instance.
        if (snapshot is null)
        {
            return Result<TransitionOutput>.Fail(Error.NotFound(
                WorkflowErrorCodes.InstanceNotFound,
                $"Instance with ID {instance} not found",
                instance));
        }

        // Terminal check the aggregate load used to perform (GetActiveAsync). IsTerminal, not
        // IsCompleted: Faulted and Passive are terminal for admission too — except for the reserved
        // cancel on a Faulted instance (vnext#1252).
        if (IsRefusedAsTerminal(snapshot, workflowDefinition!, transitionKey))
        {
            return Result<TransitionOutput>.Fail(Error.Validation(
                WorkflowErrorCodes.InstanceCompleted,
                $"Instance {instance} is already completed with status: {snapshot.Status.Code}",
                instance));
        }

        // 3) A parent with an active SubFlow is a proxy for a forwardable transition: no lock, no
        //    Busy, no job here. It resolves the mode (its own definition, else the caller's flag) and
        //    the child admits the request in exactly that mode — validation, x-storage swap, Busy CAS,
        //    its own job. A child that is itself a parent proxies again, so the leaf is reached
        //    level by level. Non-forwardable keys (updateData/cancel/exit/timeout, a shared transition
        //    available in this state, an old-version relay that claims a chain reserve) run here.
        var proxied = await subflowProxyService.TryProxyAsync(
            snapshot, workflowDefinition!, transitionKey, input, cancellationToken);
        if (proxied is { } proxyResult)
        {
            if (!proxyResult.IsSuccess)
                return proxyResult;

            var proxiedOutput = proxyResult.Value!;
            AddTransitionHeader(proxiedOutput, snapshot.Flow!, snapshot.FlowVersion);

            // Same response contract as the run-here path below: a sync client gets the parent's
            // enriched body (the status stays the child's — enrichment only lifts a Busy that has
            // meanwhile settled terminal); an async client and a runtime-internal relay get identity.
            if (proxiedOutput.ExecutedAsync != true && !input.SuppressResponseEnrichment)
                return await EnrichSyncOutputAsync(proxiedOutput, proxiedOutput.Id, workflowDefinition,
                    // The hop ran at the leaf (which also swapped the payload): no `input` here.
                    input, hopInput: null, cancellationToken);

            proxiedOutput.Key = snapshot.Key;
            return proxyResult;
        }

        var context = BuildTransitionContext(snapshot, transitionKey, input, workflowDefinition!);

        // No validation here. Validation belongs to the execution entry, and both entries run it
        // before any side effect: the async strategy validates before it flips Busy and enqueues,
        // the sync pipeline before it admits. Validating here as well meant every request resolved
        // its schema twice and built a whole execution context that was then thrown away — and it
        // bought nothing, because the 400-before-side-effect guarantee it was written for is the
        // execution entry's guarantee too. The Busy fast-fail above is a different check and stays.

        return await workflowExecutionService
            .ExecuteTransitionAsync(context, cancellationToken)
            .OnSuccess(output => AddTransitionHeader(output, snapshot.Flow!, snapshot.FlowVersion))
            .ThenAsync(output =>
            {
                // Stamp the effective sync/async outcome from context.Mode (authoritative — the output may
                // have come from the post-commit settle path, which does not carry it) so the controller
                // shapes 200 vs 202 by what actually ran (#1003).
                output.ExecutedAsync = context.Mode == ExecMode.Async;
                // Enrich by the EFFECTIVE mode, not the caller's query parameter, so the body matches that
                // status. A runtime-internal relay (SuppressResponseEnrichment) awaits the pipeline like any
                // sync caller but takes the identity-only response — see TransitionInput.
                if (context.Mode == ExecMode.Sync && !input.SuppressResponseEnrichment)
                {
                    output.PipelineInstance = ReusableForResponse(output.PipelineInstance, context.CallerMode);
                    return EnrichSyncOutputAsync(output, output.Id, workflowDefinition, input,
                        // The pipeline's hop input — the payload after the x-storage swap (FileAdmission writes the
                        // handles back to context.Data), never TransitionInput.Data, which keeps the inline bytes.
                        // A payload this instance did not admit (FileAdmission skipped it for the active SubFlow): no `input`.
                        hopInput: context.HopPayloadNotAdmitted ? null : context.Data?.Attributes,
                        cancellationToken);
                }
                output.Key = snapshot.Key;
                // Identity-only relay that still ran sync: carry the state from the pipeline's own
                // instance, no read (vnext#1182). Null when the pipeline answered from a ClientResponse.
                if (context.Mode == ExecMode.Sync)
                    ApplySyncState(output, output.PipelineInstance);
                return Task.FromResult(Result<TransitionOutput>.Ok(output));
            });
    }


    /// <summary>
    /// Whether a terminal instance refuses the transition: Completed and Passive refuse every key, Faulted
    /// all but the reserved cancel — the one way to close an instance a failed hop left Faulted when retrying
    /// it is not wanted, or cannot succeed (vnext#1252).
    /// </summary>
    private static bool IsRefusedAsTerminal(
        InstanceExecutionSnapshot snapshot, Definitions.Workflow workflow, string transitionKey)
        => snapshot.IsTerminal
           && !(snapshot.Status.Equals(InstanceStatus.Faulted) && workflow.IsCancelKey(transitionKey));

    /// <summary>
    /// Builds execution context for transition using instance's Flow and FlowVersion (not from request).
    /// </summary>
    private static WorkflowExecutionContext BuildTransitionContext(
        InstanceExecutionSnapshot snapshot,
        string transitionKey,
        TransitionInput input,
        Definitions.Workflow workflow)
    {
        // #1003: the definition is the source of truth for sync/async — see TransitionRequestMode,
        // shared with the SubFlow proxy. CallerMode always keeps what the caller asked for, so the
        // requested-vs-effective divergence is visible on the trace. Runtime-internal calls
        // (SuppressResponseEnrichment: the subflow forward, the cross-domain relay, the proxy) carry
        // the mode decided one level up as the sync flag and are not re-resolved here.
        var (callerMode, effectiveMode) = TransitionRequestMode.Resolve(workflow, transitionKey, input, snapshot.CurrentState);

        // A Faulted instance reaches here only for the reserved cancel (IsRefusedAsTerminal), and that cancel
        // always runs inline (vnext#1252). Queued, it would wait as a job on an instance that is still Faulted,
        // and the fault's own cleanup — outbox → Inbox, often a moment later — cancels every active job of a
        // Faulted instance, the cancel's included: the caller got 202 and the instance stayed Faulted.
        if (snapshot.Status.Equals(InstanceStatus.Faulted))
        {
            effectiveMode = ExecMode.Sync;
            TransitionRequestMode.Tag(callerMode, effectiveMode, transitionExecutionType: null, flowExecutionType: null);
        }

        return new WorkflowExecutionContext
        {
            Domain = input.Domain,
            InstanceId = snapshot.Id.ToString(),
            // The instance's OWN bound flow, never the request's — same rule as before, now read
            // from the projection that resolved the identifier.
            WorkflowKey = snapshot.Flow!,
            WorkflowVersion = snapshot.FlowVersion,
            // Carried, not re-resolved downstream: this is the very definition the layers below
            // would look up with the three coordinates above.
            ResolvedWorkflow = workflow,
            TransitionKey = transitionKey,
            TriggerType = TriggerType.Manual,
            Actor = input.Actor,
            Mode = effectiveMode,
            CallerMode = callerMode,
            CorrelationId = Guid.NewGuid().ToString("N"),
            RequestedAt = DateTimeOffset.UtcNow,
            Headers = input.Headers,
            RouteValues = input.RouteValues,
            Data = new TransitionDataInfo(input.Data?.Key, input.Data?.Attributes)
            {
                Stage = input.Data?.Stage,
                Tags = input.Data?.Tags,
            },
            IsReentry = false,
            IdentityOnlyResponse = input.SuppressResponseEnrichment,
            // The requests whose response re-reads the row (see the start path).
            ResponseRereadsInstance = effectiveMode == ExecMode.Sync && !input.SuppressResponseEnrichment,

            // A relayed subflow transition whose chain the accept already reserved re-enters as
            // the owner: admission classifies it OwnerReentry, so it neither 409s on the Busy the
            // accept pre-set nor reserves a second time — and it still settles the status at the
            // end, because OwnerReentry sets OwnsStatus.
            IsPreReserved = input.ChainReserved,
            SubflowChainReserved = input.ChainReserved,

            // ...but its body is still an unswapped client payload: the older parent's accept left
            // the x-storage swap to the leaf. Tells the pipeline to swap it despite IsPreReserved.
            ChainReservedRelay = input.ChainReserved,

            // Server-only (never bound from a request): a DirectTrigger transition carries a body the
            // flow authored, so its x-storage references are kept as is instead of echo-checked.
            TrustedPayload = input.TrustedPayload
        };
    }

    /// <summary>
    /// Records the requested vs effective execution mode on the current trace span (vnext#1003), so an
    /// operator can see when a flow/transition <c>executionType</c> definition overrode the caller's
    /// <c>sync</c> query parameter. Uses the existing telemetry span; no new persistence.
    /// </summary>
    internal static void TagExecutionMode(
        ExecMode requested,
        ExecMode effective,
        Definitions.ExecutionType? transitionExecutionType,
        Definitions.ExecutionType? flowExecutionType)
        => TransitionRequestMode.Tag(requested, effective, transitionExecutionType, flowExecutionType);

    /// <summary>
    /// Adds workflow header to the transition response using instance flow and version.
    /// </summary>
    private void AddTransitionHeader(TransitionOutput output, string flow, string? version)
    {
        headerService.AddHeader(
            WorkflowInfo.Name,
            WorkflowInfo.Generate(runtimeInfoProvider.Domain, flow, version, output.Id)
        );
    }

    /// <summary>
    /// Enriches a sync=true StartInstanceOutput with attributes (schema-filtered), etag, entityEtag and key.
    /// The instance is reloaded from the repository to ensure post-execution state is reflected.
    /// <paramref name="input"/> is the start request: its actor and headers back a declarative output block's
    /// <c>user</c> and <c>headers</c>; <paramref name="hopInput"/> is its <c>input</c> — the admitted (swapped)
    /// payload of the hop this process ran, or null when none ran here.
    /// </summary>
    private Task<Result<StartInstanceOutput>> EnrichSyncOutputAsync(
        StartInstanceOutput output,
        Guid instanceId,
        Definitions.Workflow? workflow,
        StartInstanceInput input,
        object? hopInput,
        CancellationToken cancellationToken)
        => EnrichOutputCoreAsync(output, instanceId, workflow, new AuthorizationRequestContext(input.Headers),
            // A start is always a user hop (the start transition's actor).
            new WorkflowOutputHop(hopInput, Shared.ExecutionActor.User, input.Headers),
            cancellationToken);

    /// <summary>
    /// Enriches a sync=true TransitionOutput with attributes (schema-filtered), etag, entityEtag and key.
    /// The instance is reloaded from the repository to ensure post-execution state is reflected.
    /// <paramref name="input"/> is the transition request: its actor and headers back a declarative output block's
    /// <c>user</c> and <c>headers</c>; <paramref name="hopInput"/> is its <c>input</c> — the admitted (swapped)
    /// payload of the hop this process ran, or null when none ran here.
    /// </summary>
    private Task<Result<TransitionOutput>> EnrichSyncOutputAsync(
        TransitionOutput output,
        Guid instanceId,
        Definitions.Workflow? workflow,
        TransitionInput input,
        object? hopInput,
        CancellationToken cancellationToken)
        => EnrichOutputCoreAsync(output, instanceId, workflow, new AuthorizationRequestContext(input.Headers),
            new WorkflowOutputHop(hopInput, input.Actor, input.Headers),
            cancellationToken);

    private async Task<Result<TOutput>> EnrichOutputCoreAsync<TOutput>(
        TOutput output,
        Guid instanceId,
        Definitions.Workflow? workflow,
        AuthorizationRequestContext? requestContext,
        WorkflowOutputHop? hop,
        CancellationToken cancellationToken)
        where TOutput : class
    {
        // The sync response projection is one phase: reload (or reuse), schema field filter and —
        // only when a workflow output script is configured — script context plus output mapping.
        // It ran unnamed, so its children — Instance.Query.*, the schema Cache.Get, ScriptContext.*
        // — landed on whatever span was ambient (SubFlow.Start, SubFlow.Forward, the server span)
        // as unrelated siblings.
        using var activity = PipelineStepActivityHelper.StartOperationActivity("Instance.EnrichResponse");
        activity?.SetTag(TelemetryConstants.TagNames.InstanceId, instanceId.ToString());
        activity?.SetTag(TelemetryConstants.TagNames.Flow, workflow?.Key);

        // Use pipeline instance if available (already committed, avoids redundant DB read).
        // A Busy snapshot may be stale — a sync subflow completion resumes and finalizes the
        // parent in its own scope — so re-read as no-tracking (this scope may already track the
        // row with pre-resume values) to reflect the settled state. Also falls back to the DB
        // read when PipelineInstance is not set (e.g. the idempotent existing-instance path, which
        // ran no pipeline).
        var pipelineInstance = (output as InstanceOutputBase)?.PipelineInstance;
        var reusePipelineInstance = pipelineInstance is not null && !pipelineInstance.Status.Equals(InstanceStatus.Busy);
        activity?.SetTag(TelemetryConstants.TagNames.EnrichSource, reusePipelineInstance ? "pipeline" : "reload");
        var instance = reusePipelineInstance
            ? pipelineInstance
            : await instanceRepository.FindByIdentifierAsReadOnlyAsync(instanceId.ToString(), cancellationToken)
              ?? pipelineInstance;

        if (instance is null)
            return Result<TOutput>.Ok(output);

        if (output is InstanceOutputBase outputBase)
        {
            // The run skipped a settlement that could not write (TransitionRunner.IsSettleFreeClientHandoff): its Status is a
            // placeholder, and this read is the authoritative one — the very read the settlement would have
            // made, here instead of under the status lock. Scoped to that output only.
            if (outputBase.StatusFromResponseRead)
            {
                outputBase.Status = instance.Status;
            }
            // The pipeline reported Busy but the chain has settled to a terminal status meanwhile
            // (subflow resume finalized the parent in another scope) — surface the settled status.
            else if (outputBase.Status?.Equals(InstanceStatus.Busy) == true && instance.IsCompleted)
            {
                outputBase.Status = instance.Status;
            }

            // Sync only, by construction: this method runs on the sync path. An async accept answers
            // {id, status} from the admission decision with no instance in hand, and its caller polls
            // the state function anyway.
            outputBase.EffectiveStatus = instance.GetEffectiveStatus;
            ApplySyncState(outputBase, instance);
        }

        var latestData = instance.LatestData;
        var attributes = await instanceDataReadService.ExposeAsync(
            workflow, instance, latestData, requestContext, cancellationToken);

        var key = instance.Key;
        var entityEtag = latestData?.ETag;

        WorkflowOutputResult? outputResponse = null;

        // Extensions are NOT evaluated here. They are enrichment, not data: the client workflow
        // manager never reads them off a start/transition response, and a service-to-service
        // caller already gets `attributes`. Anyone who needs them asks a READ surface for them
        // (GET instance, GET instances, functions/data, the extensions endpoint) — which is where
        // IInstanceExtensionService is still called from. Running them here cost an extension task
        // pass (HTTP calls included) per sync transition for a response field nobody read.
        //
        // Workflow output mapping bypasses the standard envelope, but NEVER for subflow instances:
        // correlation forward (sub start) and subflow transitions rely on the standard model, so
        // output is ignored even when configured. With extensions gone it is the only consumer of
        // the ScriptContext here, so building one is now gated on an output (script or declarative
        // block) actually existing — ScriptContext construction serializes the instance's whole latest data.
        if (workflow is not null && !instance.IsSubFlow
            && (workflow.Output is { HasMappingCode: true } || workflow.OutputBlock is not null))
        {
            var builder = scriptContextFactory.NewBuilder(instanceRepository)
                .WithWorkflow(workflow)
                .WithInstance(instance)
                .WithRuntime(runtimeInfoProvider)
                .WithTransition(string.Empty)
                .WithBody(latestData?.Data ?? new JsonData("{}"));

            // A block reads the request headers as `headers`; the script's context stays as it always was.
            if (workflow.OutputBlock is not null && hop?.Headers is { } hopHeaders)
                builder = builder.WithHeaders(new Dictionary<string, string?>(hopHeaders));

            var scriptContext = await builder.BuildAsync(cancellationToken);

            var outputResult = await workflowOutputMappingService.ApplyAsync(workflow, scriptContext, hop, cancellationToken);
            if (outputResult.IsSuccess && outputResult.Value is { } wo)
                outputResponse = wo;
        }

        if (output is StartInstanceOutput start)
        {
            start.Key = key;
            start.Attributes = attributes;
            start.EntityEtag = entityEtag;
            start.Extensions = new Dictionary<string, object>();
            start.PipelineInstance = null;
            start.ETag = representationEtagService.Generate(start);
            ApplyOutputResponse(start, outputResponse);
        }
        else if (output is TransitionOutput transition)
        {
            transition.Key = key;
            transition.Attributes = attributes;
            transition.EntityEtag = entityEtag;
            transition.Extensions = new Dictionary<string, object>();
            transition.PipelineInstance = null;
            transition.ETag = representationEtagService.Generate(transition);
            ApplyOutputResponse(transition, outputResponse);
        }

        return Result<TOutput>.Ok(output);
    }

    /// <summary>
    /// Copies the instance's own and effective state onto a sync response (vnext#1182). Columns only —
    /// the same values the instance GET serves as <c>currentState</c> / <c>effectiveState</c>, with no
    /// SubFlow descent, so it never costs a query. A null instance leaves both fields null.
    /// </summary>
    private static void ApplySyncState(InstanceOutputBase output, Instance? instance)
    {
        if (instance is null)
            return;

        output.CurrentState = instance.CurrentState;
        output.EffectiveState = instance.EffectiveState;
    }

    /// <summary>
    /// Copies the workflow output mapping result onto the output DTO. When set, the controller
    /// mapper returns the payload directly (bypassing the standard envelope), even if Data is null.
    /// </summary>
    private static void ApplyOutputResponse(InstanceOutputBase output, WorkflowOutputResult? outputResponse)
    {
        if (outputResponse is null)
            return;

        output.HasOutputResponse = true;
        output.OutputData = outputResponse.Data;
        output.OutputStatusCode = outputResponse.StatusCode;
        output.OutputHeaders = outputResponse.Headers;
    }

    /// <summary>
    /// Creates and prepares a new instance with the provided parameters.
    /// Note: Existing instance check is done in CheckExistingInstanceAsync (idempotent behavior).
    /// </summary>
    private static Task<Result<Instance>> CreateAndPrepareInstanceAsync(
        Definitions.Workflow workflow,
        Guid instanceId,
        string? instanceKey,
        List<string>? tags,
        string? stage,
        ExtraPropertyDictionary metadata,
        bool isSync,
        string? callback,
        CancellationToken cancellationToken = default)
    {
        // Get initial state and create instance
        return Task.FromResult(workflow.GetInitialState()
            .Map(initialState =>
            {
                var instance = Instance.Create(instanceId, workflow.Key, workflow.Version, instanceKey);
                instance.SetInfoMetadata(isSync, callback, workflow.Type.Code, metadata);
                instance.ChangeState(initialState);

                // Creation commits in its own unit of work, with no settlement to coalesce into, so
                // the pre-positioned initial state is flushed here. Load-bearing for a child whose
                // start transition targets its own initial state: nothing moves afterwards, so the
                // pipeline's rest point has nothing to publish and this is the parent's ONLY
                // notification for it.
                instance.PublishPendingSubStateChange();

                if (instance.IsSubItem)
                    instance.Busy();

                if (tags?.Any() == true)
                    instance.AddTags(tags.ToArray());

                if (!string.IsNullOrWhiteSpace(stage))
                    instance.SetStage(stage);

                return instance;
            }));
    }
}
