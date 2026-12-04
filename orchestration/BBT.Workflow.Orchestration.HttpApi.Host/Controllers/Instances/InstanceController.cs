using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Text.Json;
using BBT.Aether;
using BBT.Aether.AspNetCore.Controllers;
using BBT.Aether.AspNetCore.Results;
using BBT.Aether.Results;
using BBT.Aether.Users;
using BBT.Workflow.BackgroundJobs;
using BBT.Workflow.BackgroundJobs.Payloads;
using BBT.Workflow.CurrentUser;
using BBT.Workflow.Definitions.Events;
using BBT.Workflow.Domain.Shared;
using BBT.Workflow.Events;
using BBT.Workflow.Execution.Cancellation;
using BBT.Workflow.Execution.Events;
using BBT.Workflow.Execution.RuntimeCaller;
using BBT.Workflow.Gateway;
using BBT.Workflow.HttpApi.Results;
using BBT.Workflow.Instances;
using BBT.Workflow.Instances.Events;
using BBT.Workflow.Instances.Related;
using BBT.Workflow.Scripting.Related;
using BBT.Workflow.Shared;
using BBT.Workflow.SubFlow;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using BBT.Workflow.Authorization;
using BBT.Workflow.Logging;
using BBT.Workflow.Middlewares;
using BBT.Workflow.Schedule;

using BBT.Workflow.Instances.HumanTask;

namespace BBT.Workflow.Orchestration.Controllers.Instances;

[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}")]
[ServiceFilter(typeof(ResponseHeaderFilter))]
public sealed class InstanceController(
    IInstanceCommandAppService commandAppService,
    IInstanceQueryAppService queryAppService,
    IInstanceRetryAppService retryAppService,
    IHttpContextAccessor httpContextAccessor,
    ISubflowCompletionService subflowCompletionService,
    ISubflowStateService subflowStateService,
    ISubflowFaultService subflowFaultService,
    ISubflowCancellationService subflowCancellationService,
    IInstanceCancellationService cancellationService,
    IChildSubflowCancellationService childSubflowCancellationService,
    IChildSubflowFaultService childSubflowFaultService,
    ITransitionJobEnqueuer transitionJobEnqueuer,
    IInstanceCommandGateway instanceCommandGateway,
    IEventAppService eventAppService,
    IInstanceScheduleAppService scheduleAppService,
    IRelatedInstanceQueryAppService relatedInstanceQueryAppService,
    BBT.Workflow.Instances.HumanTask.IHumanTaskLeafResolver humanTaskLeafResolver,
    BBT.Workflow.Instances.Correlation.IInstanceCorrelationResolver instanceCorrelationResolver,
    ICallerRoleResolver callerRoleResolver,
    IRunCancellation runCancellation) : AetherControllerBase
{
    /// <summary>
    /// Runs a start/transition entry on a run token instead of the request token (vnext#1258). A client
    /// that disconnects (closed tab, client-side timeout) cancels the request token; once the run has
    /// committed its Busy reservation that must not cancel the pipeline, the inline auto-chain or the
    /// post-commit work, or the instance is stranded Busy. Only host shutdown or the
    /// <c>WorkflowExecution:TransitionJobTimeoutSeconds</c> budget cancels the run token. Detaching
    /// happens HERE, at the HTTP boundary, and nowhere deeper: in-process callers of the app services
    /// (tasks, event delivery, a TransitionJob) keep their own token and budget.
    /// </summary>
    /// <param name="run">The entry to run; receives the run token.</param>
    /// <param name="onClientAborted">
    /// Writes the entry's WorkflowLogs record when the client disconnected; receives the result, or
    /// <c>default</c> when the entry threw.
    /// </param>
    /// <param name="requestToken">The HTTP request token; only read to detect a disconnect.</param>
    private async Task<TResult> RunDetachedFromClientAsync<TResult>(
        Func<CancellationToken, Task<TResult>> run,
        Action<TResult?> onClientAborted,
        CancellationToken requestToken)
    {
        using var lease = runCancellation.Begin(requestToken);
        TResult? result = default;
        try
        {
            result = await run(lease.Token);
            return result;
        }
        finally
        {
            if (lease.CallerAborted)
            {
                onClientAborted(result);
                Activity.Current?.SetTag(TelemetryConstants.TagNames.ClientAborted, true);
            }
        }
    }

    /// <summary>
    /// <see cref="RunDetachedFromClientAsync{TResult}"/> for an entry with no result (the SubFlow relay
    /// callbacks), logged with the generic <c>RunContinuedAfterClientDisconnect</c> entry.
    /// </summary>
    private Task RunDetachedFromClientAsync(
        Func<CancellationToken, Task> run,
        string action,
        string flow,
        string? instance,
        CancellationToken requestToken)
        => RunDetachedFromClientAsync<bool>(
            async ct =>
            {
                await run(ct);
                return true;
            },
            _ => Logger.RunContinuedAfterClientDisconnect(action, flow, instance),
            requestToken);

    /// <summary>
    /// The id of the started instance for the disconnect log, or <see cref="Guid.Empty"/> when the start
    /// failed or threw.
    /// </summary>
    private static Guid StartedInstanceId(Result<StartInstanceOutput>? result)
        => result is { IsSuccess: true, Value: { } output } ? output.Id : Guid.Empty;

    /// <summary>
    /// The id of the transitioned instance for the disconnect log: the result's id, else the route value
    /// when it is an id (it may be a key), else <see cref="Guid.Empty"/>.
    /// </summary>
    private static Guid TransitionedInstanceId(Result<TransitionOutput>? result, string instance)
    {
        if (result is { IsSuccess: true, Value: { } output })
            return output.Id;

        return Guid.TryParse(instance, out var parsed) ? parsed : Guid.Empty;
    }

    /// <summary>
    /// Starts a new workflow instance.
    /// </summary>
    /// <response code="200">Instance started synchronously (sync=true)</response>
    /// <response code="202">Instance accepted for durable background processing (sync=false)</response>
    /// <response code="400">Validation failed</response>
    /// <response code="404">Workflow or state not found</response>
    /// <response code="409">Instance with same key already exists</response>
    [HttpPost("{domain}/workflows/{workflow}/instances/start")]
    [ProducesResponseType(typeof(StartInstanceOutput), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(StartInstanceOutput), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> StartAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromBody] JsonElement? body,
        [FromQuery] string? version = null,
        [FromQuery] bool sync = false,
        CancellationToken cancellationToken = default
    )
    {
        var httpContext = httpContextAccessor.HttpContext;
        var headers = httpContext?.Request.Headers ?? new HeaderDictionary();

        if (UnbindableBody(headers, body) is { } refusedBody)
            return InstanceResponseActionResultMapper.ToActionResult(Result<StartInstanceOutput>.Fail(refusedBody), HttpContext);

        CreateInstanceDto request;
        if (PayloadModeDetector.IsStandard(headers, body))
        {
            request = body is null
                ? new CreateInstanceDto()
                : JsonSerializer.Deserialize<CreateInstanceDto>(body.Value, JsonSerializerOptions.Web) ?? new CreateInstanceDto();
        }
        else
        {
            request = new CreateInstanceDto { Attributes = body };
        }

        var input = new StartInstanceInput(domain, workflow, version, sync)
        {
            Instance = new CreateInstanceInput
            {
                Key = request.Key,
                Tags = request.Tags,
                Attributes = request.Attributes,
                Stage = request.Stage
            }
        };
        if (httpContext is not null)
        {
            input.Headers = httpContext.Request.Headers.ToDictionary(s => s.Key.ToLower(), s => s.Value.FirstOrDefault()?.ToString());
            input.RouteValues = httpContext.Request.RouteValues.ToDictionary(s => s.Key, s => s.Value?.ToString());
        }

        var result = await RunDetachedFromClientAsync(
            ct => commandAppService.StartAsync(input, ct),
            r =>
            {
                var startedId = StartedInstanceId(r);
                Logger.InstanceStartContinuedAfterClientDisconnect(workflow, startedId);
            },
            cancellationToken);
        // Shape 200 vs 202 by the EFFECTIVE mode (#1003): a flow/transition executionType definition may
        // have overridden the caller's sync query parameter. When the execution path did not determine it
        // (null — e.g. an idempotent early return that ran no pipeline) or on failure, fall back to the query param.
        return InstanceResponseActionResultMapper.ToActionResult(
            result, HttpContext, async: (result.IsSuccess ? result.Value?.ExecutedAsync : null) ?? !sync);
    }

    /// <summary>
    /// A body that is not a JSON object and is read as a standard payload — no <c>x-vnext-payload-mode: raw</c> header
    /// says it is free-form — cannot be bound to the envelope: an array or a scalar is neither <c>{ "attributes": … }</c>
    /// nor business data. Answered as a 400 here instead of failing in the binder as a 500. A raw-mode non-object body
    /// goes on to intake, where a transition without a mapping refuses it (it would replace the whole instance data).
    /// </summary>
    internal static Error? UnbindableBody(IHeaderDictionary headers, JsonElement? body)
        => InstanceDataShape.NonObjectKind(body) is { } kind && PayloadModeDetector.IsStandard(headers, body)
            ? WorkflowErrors.RequestBodyNotAnObject(kind)
            : null;

    /// <summary>
    /// The body is a JSON array read as a standard payload — no <c>x-vnext-payload-mode: raw</c> header — the one shape a
    /// JSON Patch document is accepted in (vnext#1233). A raw-mode array is business data, never a patch.
    /// </summary>
    internal static bool IsJsonPatchBody(IHeaderDictionary headers, JsonElement? body)
        => body is { ValueKind: JsonValueKind.Array } && PayloadModeDetector.IsStandard(headers, body);

    /// <summary>The request declares <c>application/json-patch+json</c> (parameters ignored).</summary>
    internal static bool IsJsonPatchMedia(string? contentType)
        => Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(contentType, out var mediaType)
           && mediaType.MediaType.Equals("application/json-patch+json", StringComparison.OrdinalIgnoreCase);

    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPost("{domain}/workflows/{workflow}/sub/instances/start")]
    [SubEndpointGate(RuntimeCallOperations.SubStart)]
    public async Task<IActionResult> StartSubAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromBody] CreateSubInstanceDto request,
        [FromQuery] string? version = null,
        [FromQuery] bool sync = false,
        CancellationToken cancellationToken = default
    )
    {
        // Preserve the child request's own server-span anchor, but inherit the activation episode
        // that began in the parent domain. Older callers carry no episode and retain the episode
        // seeded by request middleware, which keeps this change backward compatible.
        using var episode = WorkflowTraceLane.Use(
            anchor: null,
            episode: ActivationEpisode.FromCarrier(
                request.EpisodeStartedAt,
                request.EpisodeTrigger,
                request.EpisodeTransitionKey,
                request.EpisodeTraceRoot));

        var input = new StartInstanceInput(domain, workflow, version, sync)
        {
            Instance = new CreateInstanceInput
            {
                Id = request.Id,
                Key = request.Key,
                Tags = request.Tags,
                Attributes = request.Attributes,
                Stage = request.Stage,
                Callback = request.Callback,
                ExtraProperties = new ExtraPropertyDictionary(request.ExtraProperties)
            },
            StrictIdempotency = true,
            // This surface is called only by a parent runtime, which reads IsSuccess from the
            // response and nothing else — never project attributes here.
            SuppressResponseEnrichment = true,
            // Cross-domain child start from a parent runtime (subflow input mapping): runtime-produced.
            TrustedPayload = true
        };
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext is not null)
        {
            input.Headers = httpContext.Request.Headers.ToDictionary(s => s.Key.ToLower(), s => s.Value.FirstOrDefault()?.ToString());
            input.RouteValues = httpContext.Request.RouteValues.ToDictionary(s => s.Key, s => s.Value?.ToString());
        }

        var result = await RunDetachedFromClientAsync(
            ct => commandAppService.StartAsync(input, ct),
            r => Logger.InstanceStartContinuedAfterClientDisconnect(
                workflow, r is { IsSuccess: true, Value: { } o } ? o.Id : request.Id ?? Guid.Empty),
            cancellationToken);
        return WorkflowResultActionResultMapper.ToActionResult(result, HttpContext);
    }

    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPost("{domain}/workflows/{workflow}/instances/{instance}/complete")]
    [SubEndpointGate(RuntimeCallOperations.Complete)]
    public async Task<IActionResult> CompleteSubAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromBody] FlowCompletedInput request,
        CancellationToken cancellationToken = default
    )
    {
        // Adopt the completing subflow's lane, overriding the anchor the request middleware set to
        // this relay endpoint's server span. ParentTraceRoot is what puts the resume back at the
        // parent instance's level in the originating request's trace.
        using var lane = WorkflowTraceLane.Reset(
            request.TraceRoot,
            request.ParentTraceRoot,
            episode: ActivationEpisode.FromCarrier(
                request.EpisodeStartedAt,
                request.EpisodeTrigger,
                request.EpisodeTransitionKey,
                request.EpisodeTraceRoot));

        // Runs the parent's resume pipeline and inline chain: detach it from the caller (vnext#1258).
        await RunDetachedFromClientAsync(
            ct => subflowCompletionService.CompletionAsync(request, ct),
            "SubFlow completion", workflow, instance,
            cancellationToken);
        return Ok();
    }

    /// <summary>
    /// Updates parent instance with SubFlow's state change.
    /// Internal endpoint for cross-domain SubFlow state synchronization.
    /// </summary>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPost("{domain}/workflows/{workflow}/instances/{instance}/sub/state")]
    public async Task<IActionResult> UpdateSubFlowStateAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromBody] SubFlowStateChangedInput request,
        CancellationToken cancellationToken = default
    )
    {
        // Adopt the child's lane, exactly as /complete, /sub/fault and /sub/cancel do. This was the
        // only sub/* relay endpoint without it: the parent write, its upward relay to the
        // grandparent and every Db/Cache span underneath parented to THIS endpoint's server span
        // instead of the business trace, so a cross-domain sub-state change was detached from the
        // request that caused it. Reset (not Use) is the entry policy here — a Dapr/HTTP relay
        // callback is its own request, and inheriting its span would anchor the lane on transport.
        using var lane = WorkflowTraceLane.Reset(
            request.TraceRoot,
            request.ParentTraceRoot,
            episode: ActivationEpisode.FromCarrier(
                request.EpisodeStartedAt, request.EpisodeTrigger, request.EpisodeTransitionKey,
                request.EpisodeTraceRoot));

        await RunDetachedFromClientAsync(
            ct => subflowStateService.UpdateParentStateAsync(request, ct),
            "SubFlow state change", workflow, instance,
            cancellationToken);
        return Ok();
    }

    /// <summary>
    /// Propagates SubFlow fault to parent instance.
    /// Internal endpoint for cross-domain SubFlow fault propagation.
    /// </summary>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPost("{domain}/workflows/{workflow}/instances/{instance}/sub/fault")]
    public async Task<IActionResult> FaultSubAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromBody] SubFlowFaultedInput request,
        CancellationToken cancellationToken = default
    )
    {
        // Adopt the faulting subflow's lane so the parent resume lands at the parent instance's
        // level, not nested under this relay endpoint's server span.
        using var lane = WorkflowTraceLane.Reset(
            request.TraceRoot,
            request.ParentTraceRoot,
            episode: ActivationEpisode.FromCarrier(
                request.EpisodeStartedAt, request.EpisodeTrigger, request.EpisodeTransitionKey,
                request.EpisodeTraceRoot));

        await RunDetachedFromClientAsync(
            ct => subflowFaultService.FaultAsync(request, ct),
            "SubFlow fault", workflow, instance,
            cancellationToken);
        return Ok();
    }

    /// <summary>
    /// Propagates a canceled SubItem outcome to its parent instance.
    /// Internal endpoint for cross-domain cancellation propagation.
    /// </summary>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPost("{domain}/workflows/{workflow}/instances/{instance}/sub/cancel")]
    public async Task<IActionResult> CancelSubAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromBody] SubItemCanceledInput request,
        CancellationToken cancellationToken = default)
    {
        // Adopt the canceling subflow's lane, overriding the anchor the request middleware set to
        // this relay endpoint's server span — same as CompleteSubAsync/FaultSubAsync above, and for
        // the same reason: without it, a genuine backup-settled cancel resume detaches from the
        // parent instance's level in the originating request's trace.
        using var lane = WorkflowTraceLane.Reset(
            request.TraceRoot,
            request.ParentTraceRoot,
            episode: ActivationEpisode.FromCarrier(
                request.EpisodeStartedAt, request.EpisodeTrigger, request.EpisodeTransitionKey,
                request.EpisodeTraceRoot));

        await RunDetachedFromClientAsync(
            ct => subflowCancellationService.CancellationAsync(request, ct),
            "SubFlow cancel", workflow, instance,
            cancellationToken);
        return Ok();
    }

    /// <summary>
    /// Marks an instance Busy and recursively propagates to nested SubFlows.
    /// Internal endpoint for cross-domain SubFlow busy propagation.
    /// <para>
    /// LEGACY receiving side: this runtime's accepts no longer reserve a SubFlow chain, so only an
    /// older-version parent still calls it. Kept until the <c>subflow-chain-reserve-claim</c>
    /// deprecation (vnext-meta) is removed.
    /// </para>
    /// </summary>
    /// <param name="domain">Target workflow domain.</param>
    /// <param name="workflow">Target workflow definition key.</param>
    /// <param name="instance">Instance identifier (GUID).</param>
    /// <param name="version">Optional workflow version for schema resolution.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <response code="200">Operation completed successfully or instance was absent (no-op).</response>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPut("{domain}/workflows/{workflow}/instances/{instance}/busy")]
    public async Task<IActionResult> MarkBusyAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] Guid instance,
        [FromQuery] string? version = null,
        CancellationToken cancellationToken = default)
    {
        var result = await instanceCommandGateway.MarkBusyAsync(
            new MarkBusyInput
            {
                Domain = domain,
                Workflow = workflow,
                InstanceId = instance,
                Version = version
            },
            cancellationToken);

        // The body carries the status at the bottom of this side's chain so the CALLING side can
        // stamp its own ancestors' EffectiveStatus. A caller that predates it simply ignores it.
        return FromResult(result);
    }

    /// <summary>
    /// Relays a transition from a parent instance to an active SubFlow in this domain.
    /// Internal-only counterpart of the public transition endpoint: the chain-reserve claim
    /// travels in the request body, because the public endpoint copies caller headers unfiltered
    /// and a header-borne claim would let any client bypass the Busy 409. Protected by network
    /// isolation, like the related-data endpoints.
    /// </summary>
    /// <param name="domain">Target workflow domain.</param>
    /// <param name="workflow">Target workflow definition key.</param>
    /// <param name="instance">Target SubFlow instance identifier (GUID).</param>
    /// <param name="transitionKey">Transition key to relay.</param>
    /// <param name="input">Forwarded transition payload and the chain-reserve claim.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <response code="200">Relay executed (sync) or accepted (async).</response>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPost("{domain}/workflows/{workflow}/instances/{instance}/internal/subflow-forward")]
    public async Task<IActionResult> SubflowForwardAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] Guid instance,
        [FromQuery] string transitionKey,
        [FromBody] SubflowForwardInput input,
        CancellationToken cancellationToken = default)
    {
        var transitionInput = new TransitionInput(
            domain,
            workflow,
            new TransitionDataInput(input.Attributes)
            {
                Key = input.Key,
                Tags = input.Tags,
                Stage = input.Stage
            },
            input.Sync)
        {
            RouteValues = input.RouteValues,
            CorrelationId = input.CorrelationId,
            ChainReserved = input.ChainReserved,
            // Internal relay: the forwarding parent reads only Status — see TransitionInput.
            SuppressResponseEnrichment = true
        };

        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext is not null)
        {
            transitionInput.Headers = httpContext.Request.Headers
                .ToDictionary(s => s.Key.ToLower(), s => s.Value.FirstOrDefault()?.ToString());
        }

        // Adopt the forwarding parent's lane for this relay, overriding the anchor the request
        // middleware set to THIS endpoint's server span. Without it the subflow's hops would anchor
        // on the relay endpoint and detach from the originating request's trace tree.
        using var lane = WorkflowTraceLane.Reset(
            input.TraceRoot,
            input.ParentTraceRoot,
            episode: ActivationEpisode.FromCarrier(
                input.EpisodeStartedAt, input.EpisodeTrigger, input.EpisodeTransitionKey,
                input.EpisodeTraceRoot));

        var result = await RunDetachedFromClientAsync(
            ct => commandAppService.TransitionAsync(instance.ToString(), transitionKey, transitionInput, ct),
            _ => Logger.TransitionContinuedAfterClientDisconnect(instance, transitionKey),
            cancellationToken);

        return InstanceResponseActionResultMapper.ToActionResult(result, HttpContext, async: !input.Sync);
    }

    /// <summary>
    /// Releases an accept-time SubFlow chain reserve, recursively propagating to nested SubFlows.
    /// Internal-only compensation endpoint — the mirror of <see cref="MarkBusyAsync"/>. Levels
    /// holding an open SubFlow correlation are Busy by design and are recursed past, not released.
    /// LEGACY receiving side, like <see cref="MarkBusyAsync"/>: reached only by the compensation of a
    /// chain reserve an older-version runtime took (<c>subflow-chain-reserve-claim</c> deprecation).
    /// </summary>
    /// <param name="domain">Target workflow domain.</param>
    /// <param name="workflow">Target workflow definition key.</param>
    /// <param name="instance">Instance identifier (GUID).</param>
    /// <param name="version">Optional workflow version for schema resolution.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <response code="200">Operation completed successfully or instance was absent (no-op).</response>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPut("{domain}/workflows/{workflow}/instances/{instance}/internal/busy-release")]
    public async Task<IActionResult> ReleaseBusyAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] Guid instance,
        [FromQuery] string? version = null,
        CancellationToken cancellationToken = default)
    {
        var result = await instanceCommandGateway.ReleaseBusyAsync(
            new MarkBusyInput
            {
                Domain = domain,
                Workflow = workflow,
                InstanceId = instance,
                Version = version
            },
            cancellationToken);

        return FromResult(result);
    }

    /// <summary>
    /// Cancels scheduled jobs when an instance is canceled/completed/faulted.
    /// Internal endpoint the Inbox forwards canceled/completed-cleanup/faulted-cleanup events to.
    /// A faulted-cleanup carries the fault's <c>faultedAt</c> and cleans up only while the instance still rests
    /// in that fault (vnext#1252); a body without it (the other two events, an older Inbox) cleans up as before.
    /// </summary>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPost("{domain}/workflows/{workflow}/instances/{instance}/cancel-cleanup")]
    public async Task<IActionResult> CancelCleanupAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] Guid instance,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] InstanceCleanupInput? input = null,
        CancellationToken cancellationToken = default)
    {
        var result = input?.FaultedAt is { } faultedAt
            ? await cancellationService.ProcessFaultCleanupAsync(instance, faultedAt, cancellationToken)
            : await cancellationService.ProcessCancellationAsync(instance, cancellationToken);
        return FromResult(result);
    }

    /// <summary>
    /// Cancels a child subflow on request from its parent.
    /// Internal endpoint the Inbox forwards child-subflow-cancel events to.
    /// </summary>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPost("{domain}/workflows/{workflow}/instances/{instance}/child-cancel")]
    public async Task<IActionResult> ChildCancelAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] Guid instance,
        [FromBody] ChildSubflowCancelInput request,
        CancellationToken cancellationToken = default)
    {
        // Runs the child's cancel transition: detach it from the caller (vnext#1258).
        var result = await RunDetachedFromClientAsync(
            ct => childSubflowCancellationService.CancelChildSubflowAsync(
                instance, domain, workflow, request.Version, request.Termination, ct),
            _ =>
            {
                var childId = instance.ToString();
                Logger.RunContinuedAfterClientDisconnect("Child cancel", workflow, childId);
            },
            cancellationToken);
        return FromResult(result);
    }

    /// <summary>
    /// Faults a child subflow on request from its parent.
    /// Internal endpoint the Inbox forwards child-subflow-fault events to.
    /// </summary>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPost("{domain}/workflows/{workflow}/instances/{instance}/child-fault")]
    public async Task<IActionResult> ChildFaultAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] Guid instance,
        [FromBody] ChildSubflowFaultInput request,
        CancellationToken cancellationToken = default)
    {
        var result = await childSubflowFaultService.FaultChildAsync(
            instance, domain, workflow, request.ParentInstanceId, request.Termination, cancellationToken);
        return FromResult(result);
    }

    /// <summary>
    /// Reads a single instance's raw data for related-instance access from another runtime.
    /// Internal-to-internal: no caller identity, no query-role check, no x-roles field filtering and
    /// no extensions. Never expose this route publicly.
    /// </summary>
    /// <response code="200">The instance snapshot.</response>
    /// <response code="204">No such instance — absence, not an error.</response>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpGet("{domain}/workflows/{workflow}/instances/{instance}/internal/related-data")]
    public async Task<IActionResult> GetRelatedDataAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] Guid instance,
        [FromQuery] string? version,
        CancellationToken cancellationToken = default)
    {
        var result = await relatedInstanceQueryAppService.ReadAsync(
            new RelatedInstanceRef(instance, domain, workflow, version),
            cancellationToken);

        // FromResult is the house pattern for this controller. A successful read of a nonexistent
        // instance maps to 204 No Content — deliberately NOT 404, which would be indistinguishable
        // from a misrouted request or a wrong app id. Absence is data; a wrong route is a fault.
        return FromResult(result);
    }

    /// <summary>
    /// Reads an x-storage file of one instance for <c>ScriptBase.GetFileAsync</c> in another domain.
    /// Internal-to-internal, same posture as <c>internal/related-data</c>: no caller identity, no queryRoles and no
    /// x-roles check (trusted network; service authentication is on the security roadmap — see
    /// docs/contracts/api-and-service-contracts.md). Never expose this route publicly. The handle is still looked up in
    /// the instance's latest data, so the binding and object key never come from the caller.
    /// </summary>
    /// <response code="200">The raw bytes; <c>ETag</c> and <c>X-File-Handle</c> (base64 UTF-8 JSON of the handle) set.</response>
    /// <response code="404">The file is not referenced by the instance's latest data, or the instance does not exist.</response>
    /// <response code="503">The file store is unavailable.</response>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpGet("{domain}/workflows/{workflow}/instances/{instance}/internal/file")]
    public async Task<IActionResult> GetInternalFileAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromQuery, Required] string file,
        [FromServices] BBT.Workflow.Files.IInstanceFileAppService fileAppService,
        CancellationToken cancellationToken = default)
    {
        var result = await fileAppService.OpenAsync(
            new BBT.Workflow.Files.InstanceFileRequest(domain, workflow, instance, file, IfNoneMatch: null, Authorization: null),
            cancellationToken);
        if (!result.IsSuccess)
            return FromResult(result);

        var content = result.Value!;
        Response.Headers[HeadersConstants.ETag] = $"\"{content.Handle.ETag}\"";
        Response.Headers[HeadersConstants.XFileHandle] = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes(content.Handle.ToJsonNode().ToJsonString()));
        // The stored mimeType is client-supplied; an unparseable one is served as opaque bytes.
        var contentType = Microsoft.Net.Http.Headers.MediaTypeHeaderValue.TryParse(content.Handle.MimeType, out _)
            ? content.Handle.MimeType!
            : "application/octet-stream";
        return File(content.Content!, contentType);
    }

    /// <summary>
    /// Reads several instances' raw data in one call for related-instance access from another runtime.
    /// Internal-to-internal, same caveats as the single read. Ids that do not resolve are omitted.
    /// </summary>
    /// <response code="200">The resolved instance snapshots (possibly an empty array).</response>
    /// <response code="400">More ids were requested than <see cref="RelatedDataBatchInput.MaxInstanceIds"/> allows.</response>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPost("{domain}/workflows/{workflow}/internal/related-data/batch")]
    public async Task<IActionResult> GetRelatedDataBatchAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromBody] RelatedDataBatchInput input,
        [FromQuery] string? version,
        CancellationToken cancellationToken = default)
    {
        // Defence in depth: this endpoint carries no authorization, so it must not trust the caller's
        // batch size. The real cap lives in the calling runtime and cannot be enforced from here.
        if (input.InstanceIds.Count > RelatedDataBatchInput.MaxInstanceIds)
            return BadRequest(
                $"At most {RelatedDataBatchInput.MaxInstanceIds} instance ids may be read in one batch.");

        var references = input.InstanceIds
            .Select(id => new RelatedInstanceRef(id, domain, workflow, version))
            .ToList();

        var result = await relatedInstanceQueryAppService.ReadManyAsync(references, cancellationToken);

        return FromResult(result);
    }

    /// <summary>
    /// Resolves a batch of this flow's instances down to the human task actually waiting on each,
    /// recursing into deeper SubFlow levels locally, and answers whether the named caller may act
    /// on the leaf plus the leaf's own humanTask text.
    ///
    /// Internal-to-internal, same caveats as the related-data endpoints: no caller identity of its
    /// own, no query-role check, no field filtering. Never expose this route publicly. The caller's
    /// roles arrive in the body because authorization can only happen where the leaf's workflow
    /// definition resolves, which is the domain that owns it.
    /// </summary>
    /// <response code="200">One result per requested id, including the ones that could not resolve.</response>
    /// <response code="400">More ids were requested than <see cref="HumanTaskLeafRequest.MaxInstanceIds"/> allows.</response>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPost("{domain}/workflows/{workflow}/internal/human-task-leaf/batch")]
    public async Task<IActionResult> ResolveHumanTaskLeavesAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromBody] HumanTaskLeafRequest input,
        CancellationToken cancellationToken = default)
    {
        // Defence in depth: this endpoint carries no authorization, so it must not trust the
        // caller's batch size. The real bound is the per-schema limit in the calling runtime.
        if (input.InstanceIds.Count > HumanTaskLeafRequest.MaxInstanceIds)
        {
            return BadRequest(
                $"At most {HumanTaskLeafRequest.MaxInstanceIds} instance ids may be resolved in one batch.");
        }

        var result = await humanTaskLeafResolver.ResolveAsync(domain, workflow, input, cancellationToken);

        return FromResult(result);
    }

    /// <summary>
    /// Internal-only: expands a batch of this flow's instances into their correlated children,
    /// recursing locally so one call covers a whole branch that lives in this domain.
    /// </summary>
    /// <remarks>
    /// The counterpart of the public <c>…/functions/instance-correlation</c> read, for the hop a
    /// parent domain cannot perform itself: correlation rows name a child's domain, but only that
    /// domain's runtime can read the child's schema. Carries no authorization — like the other
    /// <c>internal/</c> routes it is protected by network isolation, and the public function it
    /// serves has no gate of its own either.
    /// </remarks>
    /// <response code="200">One result per requested id, including the ones that could not resolve.</response>
    /// <response code="400">More ids were requested than <see cref="CorrelationBatchRequest.MaxInstanceIds"/> allows.</response>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPost("{domain}/workflows/{workflow}/internal/correlations/batch")]
    public async Task<IActionResult> ExpandCorrelationsAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromBody] CorrelationBatchRequest input,
        CancellationToken cancellationToken = default)
    {
        // Defence in depth: this endpoint carries no authorization, so it must not trust the
        // caller's batch size.
        if (input.InstanceIds.Count > CorrelationBatchRequest.MaxInstanceIds)
        {
            return BadRequest(
                $"At most {CorrelationBatchRequest.MaxInstanceIds} instance ids may be expanded in one batch.");
        }

        var result = await instanceCorrelationResolver.ResolveAsync(domain, workflow, input, cancellationToken);

        return FromResult(result);
    }

    /// <summary>
    /// Enqueues a (chained) transition as a background job. Internal endpoint the Inbox forwards
    /// <c>TransitionContinuationRequested</c> events to when outbox continuations are enabled, so
    /// the Dapr job is enqueued in the Orchestration process (never in the Inbox). Preserves the
    /// chain token for the chain-ownership gate.
    /// </summary>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPost("{domain}/workflows/{workflow}/instances/{instance}/transitions/{transitionKey}/enqueue")]
    public async Task<IActionResult> EnqueueTransitionAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] Guid instance,
        [FromRoute] string transitionKey,
        [FromBody] TransitionContinuationRequested continuation,
        CancellationToken cancellationToken = default)
    {
        var actor = Enum.TryParse<ExecutionActor>(continuation.ExecutionActor, ignoreCase: true, out var parsed)
            ? parsed
            : ExecutionActor.System;

        var payload = new TransitionJobPayload
        {
            JobName = continuation.JobName,
            InstanceId = continuation.InstanceId,
            TransitionKey = continuation.TransitionKey,
            Domain = continuation.Domain,
            Workflow = continuation.Flow,
            Version = continuation.Version,
            Data = continuation.Data,
            // Reference-only relay (AB-17): the accept stored the body in the job row; the flag and
            // the row's JobId must survive this rebuild or the handler would run the transition
            // bodyless.
            JobId = continuation.JobId,
            InstanceKey = continuation.InstanceKey,
            Tags = continuation.Tags,
            Stage = continuation.Stage,
            Headers = continuation.Headers,
            RouteValues = continuation.RouteValues,
            ExecutionActor = actor,
            // #1003: relay the caller's sync/async intent from the outbox event rather than hardcoding
            // false. An event written before this field existed deserializes to false — the pre-#1003
            // behaviour — so callers with no executionType are unaffected.
            CallerSync = continuation.CallerSync,
            TraceParent = continuation.TraceParent,
            TraceState = continuation.TraceState,
            // Pure transport hop: relay the lane verbatim, never re-anchor. Re-anchoring here would
            // make this endpoint's server span the parent and pull the hop out of the originating
            // request's lane.
            TraceRoot = continuation.TraceRoot,
            ParentTraceRoot = continuation.ParentTraceRoot,
            ChainDepth = continuation.ChainDepth,
            LaneSeq = continuation.LaneSeq,
            EpisodeStartedAt = continuation.EpisodeStartedAt,
            EpisodeTrigger = continuation.EpisodeTrigger,
            EpisodeTransitionKey = continuation.EpisodeTransitionKey,
            EpisodeTraceRoot = continuation.EpisodeTraceRoot,
            CorrelationId = continuation.CorrelationId,
            // The accept-time chain-reserve claim must survive this relay: the accept already
            // flipped the whole active SubFlow chain Busy, so a payload without the claim makes
            // the leaf reject its own forward as Busy (Instance:100031).
            SubflowChainReserved = continuation.SubflowChainReserved
        };

        await transitionJobEnqueuer.EnqueueAsync(payload, continuation.JobId, cancellationToken);
        return Ok();
    }

    /// <summary>
    /// Executes a transition on a workflow instance.
    /// </summary>
    /// <response code="200">Transition executed synchronously (sync=true)</response>
    /// <response code="202">Transition accepted for durable background processing (sync=false)</response>
    /// <response code="400">Validation or state transition rule failed</response>
    /// <response code="403">Transition not authorized for current context</response>
    /// <response code="404">Instance, workflow, or transition not found</response>
    /// <response code="409">Transition already in progress (locked) or SubFlow blocking</response>
    /// <response code="503">Service temporarily unavailable</response>
    [HttpPatch("{domain}/workflows/{workflow}/instances/{instance}/transitions/{transitionKey}")]
    [ProducesResponseType(typeof(TransitionOutput), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(TransitionOutput), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> TransitionAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromRoute] string transitionKey,
        [FromBody] JsonElement? body = null,
        [FromQuery] bool sync = false,
        CancellationToken cancellationToken = default
    )
    {
        var httpContext = httpContextAccessor.HttpContext;
        var headers = httpContext?.Request.Headers ?? new HeaderDictionary();

        // vnext#1233: a top-level array read as a standard payload is the one shape a JSON Patch document is accepted in.
        // It goes on to intake marked as such, which refuses it for any transition that does not take JSON Patch
        // (Instance:100058, as before) — only the transition's definition can tell.
        var jsonPatchBody = IsJsonPatchBody(headers, body);
        if (!jsonPatchBody && UnbindableBody(headers, body) is { } refusedBody)
            return InstanceResponseActionResultMapper.ToActionResult(Result<TransitionOutput>.Fail(refusedBody), HttpContext);

        TransitionDataInput? data;
        if (body is null)
        {
            data = null;
        }
        else if (PayloadModeDetector.IsStandard(headers, body) && !jsonPatchBody)
        {
            data = JsonSerializer.Deserialize<TransitionDataInput>(body.Value, JsonSerializerOptions.Web);
        }
        else
        {
            data = new TransitionDataInput(body);
        }

        var input = new TransitionInput(domain, workflow, data, sync)
        {
            JsonPatchBody = jsonPatchBody,
            JsonPatchMedia = IsJsonPatchMedia(httpContext?.Request.ContentType)
        };
        if (httpContext is not null)
        {
            input.Headers = httpContext.Request.Headers.ToDictionary(s => s.Key.ToLower(), s => s.Value.FirstOrDefault()?.ToString());
            input.RouteValues = httpContext.Request.RouteValues.ToDictionary(s => s.Key, s => s.Value?.ToString());
        }

        var result = await RunDetachedFromClientAsync(
            ct => commandAppService.TransitionAsync(instance, transitionKey, input, ct),
            r =>
            {
                var transitionedId = TransitionedInstanceId(r, instance);
                Logger.TransitionContinuedAfterClientDisconnect(transitionedId, transitionKey);
            },
            cancellationToken);

        // Shape 200 vs 202 by the EFFECTIVE mode (#1003): a flow/transition executionType definition may
        // have overridden the caller's sync query parameter. When the execution path did not determine it
        // (null) or on failure, fall back to the query param.
        return InstanceResponseActionResultMapper.ToActionResult(
            result, HttpContext, async: (result.IsSuccess ? result.Value?.ExecutedAsync : null) ?? !sync);
    }

    /// <summary>
    /// Acknowledges a long-poll termination signal and resumes the paused pipeline.
    /// The client calls this after it stops long polling and renders the entered-state screen.
    /// Idempotent: a no-op when the instance is not awaiting acknowledge (already resumed or the
    /// fallback timeout already fired).
    /// </summary>
    /// <response code="200">Acknowledge accepted (pipeline resumed or already resumed)</response>
    /// <response code="403">Acknowledge not permitted for the current roles</response>
    /// <response code="404">Instance or workflow not found</response>
    [HttpPost("{domain}/workflows/{workflow}/instances/{instance}/longpoll/ack")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> AcknowledgeLongPollAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromQuery] string? version = null,
        [FromQuery] string? role = null,
        CancellationToken cancellationToken = default)
    {
        var headers = httpContextAccessor.HttpContext?.Request.Headers
            .ToDictionary(s => s.Key.ToLower(), s => s.Value.FirstOrDefault()?.ToString()) ?? [];

        var input = new AcknowledgeLongPollInput
        {
            Domain = domain,
            Workflow = workflow,
            Instance = instance,
            Version = version,
            Role = role,
            Headers = headers
        };

        // Resumes the paused pipeline (clears Busy, runs the epilogue): detach it from the caller (vnext#1258).
        var result = await RunDetachedFromClientAsync(
            ct => commandAppService.AcknowledgeLongPollAsync(input, ct),
            _ => Logger.RunContinuedAfterClientDisconnect("Long-poll acknowledge", workflow, instance),
            cancellationToken);
        return FromResult(result);
    }

    /// <summary>
    /// Retries a faulted workflow instance by re-executing the incomplete transition.
    /// </summary>
    /// <param name="domain">The domain name.</param>
    /// <param name="workflow">The workflow name.</param>
    /// <param name="instance">The instance identifier (ID or key).</param>
    /// <param name="data">Optional transition data to pass during retry.</param>
    /// <param name="sync">Whether to execute synchronously.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <response code="200">Instance retry executed successfully</response>
    /// <response code="400">Instance is not in faulted state or validation failed</response>
    /// <response code="404">Instance or workflow not found</response>
    [HttpPost("{domain}/workflows/{workflow}/instances/{instance}/retry")]
    [ProducesResponseType(typeof(RetryInstanceOutput), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RetryAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromBody] TransitionDataInput? data = null,
        [FromQuery] bool sync = false,
        CancellationToken cancellationToken = default)
    {
        var httpContext = httpContextAccessor.HttpContext;
        var headers = httpContext?.Request.Headers.ToDictionary(
            s => s.Key.ToLower(),
            s => s.Value.FirstOrDefault()?.ToString()) ?? [];
        var routeValues = httpContext?.Request.RouteValues.ToDictionary(
            r => r.Key,
            r => r.Value?.ToString()) ?? [];

        var input = new RetryInstanceInput
        {
            Domain = domain,
            Workflow = workflow,
            Instance = instance,
            Data = data,
            Sync = sync,
            Headers = headers,
            RouteValues = routeValues
        };

        // Re-executes the incomplete transition: detach it from the caller (vnext#1258).
        var result = await RunDetachedFromClientAsync(
            ct => retryAppService.RetryAsync(input, ct),
            _ => Logger.RunContinuedAfterClientDisconnect("Retry", workflow, instance),
            cancellationToken);
        return WorkflowResultActionResultMapper.ToActionResult(result, HttpContext);
    }

    /// <summary>
    /// Receives an external event (delivered by a domain-owned subscription / input binding) and turns
    /// it into a workflow action: starting a new instance or advancing an existing one via a transition.
    /// Internal integration endpoint — hidden from the public API surface.
    /// </summary>
    /// <param name="domain">Target domain.</param>
    /// <param name="workflow">Target workflow key.</param>
    /// <param name="action">Either <c>start</c> (create a new instance) or <c>transition</c> (advance an existing one).</param>
    /// <param name="transitionKey">Transition to execute. Required when <paramref name="action"/> is <c>transition</c>.</param>
    /// <param name="sync">When true, blocks until the pipeline completes; otherwise accepted and run asynchronously.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <remarks>
    /// <para>
    /// The raw event payload is read directly from the request body and parsed as JSON, independent of the
    /// request <c>Content-Type</c>. Kafka / pub-sub sources routed through Dapr routinely deliver bodies with
    /// no content type or <c>application/octet-stream</c>; binding via <c>[FromBody]</c> would reject those with
    /// <c>415 Unsupported Media Type</c>, so the body is bound manually here instead.
    /// </para>
    /// <para>
    /// The response is an <see cref="EventDeliveryResponse"/> — a Dapr pub/sub protocol body, not an
    /// instance envelope. Dapr reads the top-level <c>status</c> field as its delivery signal, so
    /// returning an instance DTO here (whose <c>status</c> is an <see cref="InstanceStatus"/> code such
    /// as <c>"B"</c>) makes Dapr treat every delivery as failed and redeliver the same message forever,
    /// blocking the partition. Unprocessable messages are answered with <c>200 DROP</c> for the same
    /// reason; only transient failures return non-2xx so the broker retries them.
    /// </para>
    /// </remarks>
    /// <response code="200">Dapr signal: <c>SUCCESS</c> when processed (or intentionally ignored because no active instance matches), <c>DROP</c> when the message can never be processed.</response>
    /// <response code="500">Transient failure — the broker should redeliver.</response>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPost("{domain}/workflows/{workflow}/instances/events")]
    [DaprLocalDeliveryOnly]
    [ProducesResponseType(typeof(EventDeliveryResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> HandleEventAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromQuery] string action,
        [FromQuery] string? transitionKey = null,
        [FromQuery] bool sync = false,
        CancellationToken cancellationToken = default)
    {
        // A subscription routed at the wrong action, or a producer publishing a body that is not JSON,
        // is a permanent defect: retrying it can never succeed, so drop instead of wedging the topic.
        if (!Enum.TryParse<EventAction>(action, ignoreCase: true, out var eventAction))
            return EventDeliveryResultMapper.Drop(
                "InvalidEventAction",
                $"InvalidEventAction: action must be 'start' or 'transition'. Received: '{action}'.",
                domain, workflow, transitionKey, Logger);

        JsonElement payload;
        try
        {
            payload = await ReadEventPayloadAsync(HttpContext.Request, cancellationToken);
        }
        catch (JsonException exception)
        {
            return EventDeliveryResultMapper.Drop(
                "InvalidEventPayload",
                $"InvalidEventPayload: the request body could not be parsed as JSON: {exception.Message}",
                domain, workflow, transitionKey, Logger);
        }

        var input = new EventInput
        {
            Domain = domain,
            Workflow = workflow,
            Action = eventAction,
            TransitionKey = transitionKey,
            Payload = payload,
            Sync = sync,
            Headers = HttpContext.Request.Headers
                .ToDictionary(h => h.Key.ToLower(), h => h.Value.FirstOrDefault())
        };

        // Starts or transitions an instance: detach it from the caller (vnext#1258). A Dapr pub/sub
        // redelivery after a caller timeout then meets the still-running run (409 Busy), not a stranded Busy.
        var result = await RunDetachedFromClientAsync(
            ct => eventAppService.HandleAsync(input, ct),
            _ => Logger.RunContinuedAfterClientDisconnect(
                eventAction == EventAction.Start ? "Event start" : $"Event transition {transitionKey}",
                workflow, null),
            cancellationToken);
        return EventDeliveryResultMapper.ToActionResult(result, input, HttpContext, Logger);
    }

    /// <summary>
    /// Starts a new workflow instance because a schedule fired. Driven by a Dapr cron input binding
    /// whose <c>route</c> points here; any scheduler able to POST will do.
    /// Internal integration endpoint — hidden from the public API surface.
    /// </summary>
    /// <param name="domain">Target domain.</param>
    /// <param name="workflow">Target workflow key.</param>
    /// <param name="scheduleId">
    /// Identity of the schedule that fired. Keeps two components targeting the same workflow apart when
    /// their schedules coincide; omit it and coincident ticks of the same workflow collapse into one
    /// instance.
    /// </param>
    /// <param name="version">
    /// Pins the workflow version to start. Omit to start the latest published version, which is what a
    /// schedule normally wants; supply one to keep a schedule on a known version across a deployment
    /// that publishes a newer one. An unknown value is rejected by the start path.
    /// </param>
    /// <param name="sync">When true, blocks until the pipeline reaches a rest point.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <remarks>
    /// <para>
    /// Separate from <c>instances/events</c> by design. An event delivery carries a message a mapping
    /// script must interpret; a tick carries only "the time arrived". Routing schedules through the
    /// event path would force every schedulable workflow to ship an <c>event.mapping</c> script whose
    /// only job is to invent a key.
    /// </para>
    /// <para>
    /// <b>The body is ignored.</b> Dapr's cron binding sends none, and forwards none of the component's
    /// own metadata, so seed data travels as query parameters instead: every parameter other than
    /// <c>scheduleId</c>, <c>version</c> and <c>sync</c> becomes an instance attribute, always as a
    /// string.
    /// </para>
    /// <para>
    /// <b>Every replica fires.</b> The cron binding has no leader election, so an N-replica deployment
    /// calls this N times per tick. The instance key is derived from the tick instant carried in the
    /// <c>readtimeutc</c> header, so all N calls agree on it and the start path's key idempotency
    /// collapses them into one instance — each caller is answered <c>SUCCESS</c>.
    /// </para>
    /// <para>
    /// The response is an <see cref="EventDeliveryResponse"/>, not an instance envelope, for the same
    /// reason the event endpoint returns one: a Dapr-shaped body is safe for any Dapr caller. Dapr's
    /// cron binding discards the response entirely — a failed tick is never redelivered.
    /// </para>
    /// </remarks>
    /// <response code="200">Dapr signal: <c>SUCCESS</c> when the instance was started (or already existed for this tick), <c>DROP</c> when the tick can never be processed.</response>
    /// <response code="500">Transient failure.</response>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpPost("{domain}/workflows/{workflow}/instances/schedule")]
    [DaprLocalDeliveryOnly]
    [ProducesResponseType(typeof(EventDeliveryResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> ScheduleStartAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromQuery] string? scheduleId = null,
        [FromQuery] string? version = null,
        [FromQuery] bool sync = false,
        CancellationToken cancellationToken = default)
    {
        var input = new ScheduledStartInput
        {
            Domain = domain,
            Workflow = workflow,
            ScheduleId = scheduleId,
            Version = version,
            Sync = sync,
            Attributes = ReadScheduleAttributes(HttpContext.Request.Query),
            Headers = HttpContext.Request.Headers
                .ToDictionary(h => h.Key.ToLower(), h => h.Value.FirstOrDefault())
        };

        var result = await RunDetachedFromClientAsync(
            ct => scheduleAppService.StartAsync(input, ct),
            r => Logger.InstanceStartContinuedAfterClientDisconnect(
                workflow, r is { IsSuccess: true, Value: StartInstanceOutput o } ? o.Id : Guid.Empty),
            cancellationToken);
        return ScheduledStartResultMapper.ToActionResult(result, input, HttpContext, Logger);
    }

    /// <summary>
    /// Query parameters that steer the endpoint itself and must not leak into the started instance's
    /// data. Everything else in the query string is seed data.
    /// </summary>
    private static readonly HashSet<string> ReservedScheduleQueryKeys =
        new(StringComparer.OrdinalIgnoreCase) { "scheduleId", "version", "sync" };

    /// <summary>
    /// Projects the query string onto the new instance's initial attributes, dropping the reserved
    /// keys. A repeated parameter keeps its first value: a schedule's seed data is configuration, and
    /// silently concatenating duplicates would hide a typo in the component YAML.
    /// </summary>
    internal static Dictionary<string, string> ReadScheduleAttributes(IQueryCollection query)
    {
        var attributes = new Dictionary<string, string>();

        foreach (var parameter in query)
        {
            if (ReservedScheduleQueryKeys.Contains(parameter.Key))
                continue;

            var value = parameter.Value.FirstOrDefault();
            if (value is not null)
                attributes[parameter.Key] = value;
        }

        return attributes;
    }

    /// <summary>
    /// Reads the event request body as raw bytes and parses it into a <see cref="JsonElement"/>, ignoring the
    /// request <c>Content-Type</c>. An empty body yields a default (<see cref="JsonValueKind.Undefined"/>) element,
    /// preserving the previous <c>[FromBody]</c> optional-body behaviour. Malformed JSON surfaces as
    /// <see cref="JsonException"/> for the caller to translate into a 400 response.
    /// </summary>
    internal static async Task<JsonElement> ReadEventPayloadAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, cancellationToken);

        if (buffer.Length == 0)
            return default;

        buffer.Position = 0;
        using var document = await JsonDocument.ParseAsync(buffer, cancellationToken: cancellationToken);
        return document.RootElement.Clone();
    }

    /// <summary>
    /// Retrieves a workflow instance by key or ID.
    /// </summary>
    /// <response code="200">Instance retrieved successfully</response>
    /// <response code="304">Not modified (ETag match)</response>
    /// <response code="404">Instance not found</response>
    [HttpGet("{domain}/workflows/{workflow}/instances/{instance}")]
    [ProducesResponseType(typeof(GetInstanceOutput), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetInstanceAsync(
        [FromHeader(Name = "If-None-Match")] string? ifNoneMatch,
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromQuery] string[]? extensions = null,
        [FromQuery] string? version = null,
        CancellationToken cancellationToken = default)
    {
        var requestContext = HttpContext.GetRequestBindingContext();
        var rawValues = HttpContext.GetRawRequestValues();

        var input = new GetInstanceInput
        {
            Domain = domain,
            Workflow = workflow,
            Instance = instance,
            Extensions = extensions,
            IfNoneMatch = ifNoneMatch,
            Version = version,
            Headers = requestContext.Headers,
            QueryParameters = requestContext.QueryParameters,
            RawHeaders = rawValues.Headers,
            RawQueryParameters = rawValues.Query,
            ApplyRowSecurity = true
        };

        var result = await queryAppService.GetInstanceAsync(input, cancellationToken);

        if (result.IsNotModified)
            return StatusCode(304);

        if (result.Result.IsSuccess && result.Result.Value is { } value)
        {
            if (!string.IsNullOrEmpty(value.ETag))
                HttpContext.Response.Headers[HeadersConstants.ETag] = value.ETag;
            if (!string.IsNullOrEmpty(value.EntityEtag))
                HttpContext.Response.Headers[HeadersConstants.XEntityETag] = value.EntityEtag;
        }

        return FromResult(result.Result);
    }

    /// <summary>
    /// Gets a paged list of workflow instances with optional filter, groupBy, aggregations and orderBy.
    /// </summary>
    /// <param name="domain">Target domain (route).</param>
    /// <param name="workflow">Target workflow key (route).</param>
    /// <param name="filter">Filter JSON: a plain GraphQL node (e.g. {"attributes":{"status":{"eq":"active"}}}) or a request envelope embedding groupBy/aggregations. groupBy/aggregations may also arrive as separate query parameters.</param>
    /// <param name="extensions">Extensions requested for instance data enrichment.</param>
    /// <param name="page">Page number for pagination (1-based).</param>
    /// <param name="pageSize">Page size for pagination.</param>
    /// <param name="sort">OrderBy JSON: single {"field":"createdAt","direction":"desc"} or multiple {"fields":[{"field":"status","direction":"asc"},{"field":"createdAt","direction":"desc"}]}. Also accepted as orderBy.</param>
    /// <param name="orderBy">Alias for sort; same JSON format. If both provided, orderBy wins.</param>
    /// <param name="version">Optional instance data version; latest data is used when empty.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    [HttpGet("{domain}/workflows/{workflow}/instances")]
    public async Task<IActionResult> GetInstanceListAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromQuery] string? filter = null,
        [FromQuery] string[]? extensions = null,
        [FromQuery][Range(1, 1000)] int page = 1,
        [FromQuery][Range(1, 100)] int pageSize = 10,
        [FromQuery] string? sort = null,
        [FromQuery] string? orderBy = null,
        [FromQuery] string? version = null,
        CancellationToken cancellationToken = default)
    {
        var requestContext = HttpContext.GetRequestBindingContext();
        var rawValues = HttpContext.GetRawRequestValues();

        var input = new GetInstanceListInput
        {
            Domain = domain,
            Workflow = workflow,
            Extensions = extensions,
            Page = page,
            PageSize = pageSize,
            Filter = filter,
            Sort = orderBy ?? sort,
            Version = version,
            Headers = requestContext.Headers,
            QueryParameters = requestContext.QueryParameters,
            RawHeaders = rawValues.Headers,
            RawQueryParameters = rawValues.Query,
            ApplyRowSecurity = true
        };

        var response = await queryAppService.GetInstanceListAsync(input, cancellationToken);
        return response.ToActionResult(HttpContext);
    }

    [HttpGet("{domain}/workflows/{workflow}/instances/{instance}/transitions")]
    public async Task<IActionResult> GetInstanceHistoryAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        CancellationToken cancellationToken = default)
    {
        var requestContext = HttpContext.GetRequestBindingContext();

        var input = new GetInstanceHistoryInput
        {
            Domain = domain,
            Workflow = workflow,
            Instance = instance,
            Headers = requestContext.Headers,
            QueryParameters = requestContext.QueryParameters
        };

        var response = await queryAppService.GetInstanceHistoryAsync(input, cancellationToken);
        return response.ToActionResult(HttpContext);
    }

    /// <summary>
    /// Click-to-fetch execution metrics for one transition of an instance: every firing of that
    /// transition as an attempt, each carrying the tasks that ran under it (duration, status, hook).
    /// Read-only over the already-journaled transition/task rows (vnext-client-sdk-core#60).
    /// </summary>
    /// <param name="domain">Domain key</param>
    /// <param name="workflow">Workflow key</param>
    /// <param name="instance">Instance id or business key</param>
    /// <param name="transitionKey">Transition definition key to group firings by</param>
    /// <param name="cancellationToken">Cancellation token</param>
    [HttpGet("{domain}/workflows/{workflow}/instances/{instance}/transitions/{transitionKey}/metrics")]
    public async Task<IActionResult> GetTransitionMetricsAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromRoute] string transitionKey,
        CancellationToken cancellationToken = default)
    {
        var input = new GetTransitionMetricsInput
        {
            Domain = domain,
            Workflow = workflow,
            Instance = instance,
            TransitionKey = transitionKey
        };

        var response = await queryAppService.GetTransitionMetricsAsync(input, cancellationToken);
        return response.ToActionResult(HttpContext);
    }

    /// <summary>
    /// Click-to-fetch execution metrics for one state of an instance: every visit (entry→exit) as an
    /// attempt, each carrying the state's onEntry and onExit tasks. Read-only over the already-journaled
    /// transition/task rows (vnext-client-sdk-core#60).
    /// </summary>
    /// <param name="domain">Domain key</param>
    /// <param name="workflow">Workflow key</param>
    /// <param name="instance">Instance id or business key</param>
    /// <param name="stateKey">State key whose visits to return</param>
    /// <param name="cancellationToken">Cancellation token</param>
    [HttpGet("{domain}/workflows/{workflow}/instances/{instance}/states/{stateKey}/metrics")]
    public async Task<IActionResult> GetStateMetricsAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromRoute] string stateKey,
        CancellationToken cancellationToken = default)
    {
        var input = new GetStateMetricsInput
        {
            Domain = domain,
            Workflow = workflow,
            Instance = instance,
            StateKey = stateKey
        };

        var response = await queryAppService.GetStateMetricsAsync(input, cancellationToken);
        return response.ToActionResult(HttpContext);
    }

    /// <summary>
    /// Pages the error-boundary incident history of an instance, newest first. This is the target of
    /// the state function's <c>incident.history.href</c>. Not gated here: <c>queryRoles</c> is answered
    /// by <c>authorize?queryRoles=true</c>, which the gateway consults before forwarding. Stack traces are
    /// never returned here (operators use the Monitor API).
    /// </summary>
    /// <param name="domain">Domain key</param>
    /// <param name="workflow">Workflow key</param>
    /// <param name="instance">Instance id or business key</param>
    /// <param name="page">1-based page number (default 1)</param>
    /// <param name="pageSize">Page size (default 20, max 100)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    [HttpGet("{domain}/workflows/{workflow}/instances/{instance}/incidents")]
    public async Task<IActionResult> GetInstanceIncidentsAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        var requestContext = HttpContext.GetRequestBindingContext();

        // Same provider-resolved roles as the state/data functions; the read has no role gate of its own.
        var callerRoles = await callerRoleResolver.ResolveRolesAsync(requestContext.Headers, cancellationToken);
        if (!callerRoles.IsSuccess)
            return FromResult(BBT.Aether.Results.Result.Fail(callerRoles.Error));

        var input = new GetInstanceIncidentsInput
        {
            Domain = domain,
            Workflow = workflow,
            Instance = instance,
            Page = page,
            PageSize = pageSize,
            Headers = requestContext.Headers,
            QueryParameters = requestContext.QueryParameters,
            Roles = callerRoles.Value
        };

        var response = await queryAppService.GetInstanceIncidentsAsync(input, cancellationToken);
        return response.ToActionResult(HttpContext);
    }

    /// <summary>
    /// Pages the instance data history (one row per data write), newest first. Each row's data goes
    /// through the same per-caller exposure as the <c>data</c> function (field filtering and secret
    /// handling), never the raw stored form. Not gated here: <c>queryRoles</c> is answered by
    /// <c>authorize?queryRoles=true</c>, which the gateway consults before forwarding. Hidden from the
    /// public Swagger group: it serves local-development tooling (vNext Forge Instance Monitor).
    /// </summary>
    /// <param name="domain">Domain key</param>
    /// <param name="workflow">Workflow key</param>
    /// <param name="instance">Instance id or business key</param>
    /// <param name="page">1-based page number (default 1)</param>
    /// <param name="pageSize">Page size (default 20, max 100)</param>
    /// <param name="includeData">When false, rows carry metadata only and no data (default true)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpGet("{domain}/workflows/{workflow}/instances/{instance}/data/history")]
    public async Task<IActionResult> GetInstanceDataHistoryAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] bool includeData = true,
        CancellationToken cancellationToken = default)
    {
        var requestContext = HttpContext.GetRequestBindingContext();

        // Same provider-resolved roles as the state/data functions; the read has no role gate of its own.
        var callerRoles = await callerRoleResolver.ResolveRolesAsync(requestContext.Headers, cancellationToken);
        if (!callerRoles.IsSuccess)
            return FromResult(BBT.Aether.Results.Result.Fail(callerRoles.Error));

        var input = new GetInstanceDataHistoryInput
        {
            Domain = domain,
            Workflow = workflow,
            Instance = instance,
            Page = page,
            PageSize = pageSize,
            IncludeData = includeData,
            Headers = requestContext.Headers,
            QueryParameters = requestContext.QueryParameters,
            Roles = callerRoles.Value
        };

        var response = await queryAppService.GetInstanceDataHistoryAsync(input, cancellationToken);
        return response.ToActionResult(HttpContext);
    }

    /// <summary>
    /// Returns one row of the instance data history, with its data exposed per caller exactly like the
    /// <c>data</c> function. Answers 404 when the row does not exist or belongs to another instance.
    /// </summary>
    /// <param name="domain">Domain key</param>
    /// <param name="workflow">Workflow key</param>
    /// <param name="instance">Instance id or business key</param>
    /// <param name="rowId">Data history row id</param>
    /// <param name="cancellationToken">Cancellation token</param>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpGet("{domain}/workflows/{workflow}/instances/{instance}/data/history/{rowId:guid}")]
    public async Task<IActionResult> GetInstanceDataHistoryRowAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromRoute] Guid rowId,
        CancellationToken cancellationToken = default)
    {
        var requestContext = HttpContext.GetRequestBindingContext();

        var callerRoles = await callerRoleResolver.ResolveRolesAsync(requestContext.Headers, cancellationToken);
        if (!callerRoles.IsSuccess)
            return FromResult(BBT.Aether.Results.Result.Fail(callerRoles.Error));

        var input = new GetInstanceDataHistoryRowInput
        {
            Domain = domain,
            Workflow = workflow,
            Instance = instance,
            RowId = rowId,
            Headers = requestContext.Headers,
            QueryParameters = requestContext.QueryParameters,
            Roles = callerRoles.Value
        };

        var response = await queryAppService.GetInstanceDataHistoryRowAsync(input, cancellationToken);
        return response.ToActionResult(HttpContext);
    }

    /// <summary>
    /// Returns the newest unresolved error-boundary incident of an instance. This is the target of the
    /// <c>incident.active</c> link carried by the state function and by instance metadata. Not gated here:
    /// <c>queryRoles</c> is answered by <c>authorize?queryRoles=true</c>. Stack traces are never returned
    /// here (operators use the Monitor API).
    /// </summary>
    /// <remarks>
    /// Answers <c>404</c> when no incident is open, which is a normal outcome rather than a failure:
    /// the link is advertised while the flag is set, but a successful retry resolves the incident and
    /// a client may follow the link just after that. Treat a 404 as "re-read the state".
    /// </remarks>
    /// <param name="domain">Domain key</param>
    /// <param name="workflow">Workflow key</param>
    /// <param name="instance">Instance id or business key</param>
    /// <param name="cancellationToken">Cancellation token</param>
    [HttpGet("{domain}/workflows/{workflow}/instances/{instance}/incidents/active")]
    public async Task<IActionResult> GetActiveInstanceIncidentAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        CancellationToken cancellationToken = default)
    {
        var requestContext = HttpContext.GetRequestBindingContext();

        var callerRoles = await callerRoleResolver.ResolveRolesAsync(requestContext.Headers, cancellationToken);
        if (!callerRoles.IsSuccess)
            return FromResult(BBT.Aether.Results.Result.Fail(callerRoles.Error));

        var input = new GetActiveInstanceIncidentInput
        {
            Domain = domain,
            Workflow = workflow,
            Instance = instance,
            Headers = requestContext.Headers,
            QueryParameters = requestContext.QueryParameters,
            Roles = callerRoles.Value
        };

        var response = await queryAppService.GetActiveInstanceIncidentAsync(input, cancellationToken);
        return response.ToActionResult(HttpContext);
    }
    
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpGet("{domain}/workflows/{workflow}/instances/{instance}/data")]
    public async Task<IActionResult> GetInstanceDataAsync(
        [FromHeader(Name = "If-None-Match")] string? ifNoneMatch,
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromQuery] string? version = null,
        CancellationToken cancellationToken = default)
    {
        var requestContext = HttpContext.GetRequestBindingContext();

        // Resolved through the configured provider so this route and the `data` function handler prune
        // the same x-roles fields and share the same cache scope for the same caller.
        var callerRoles = await callerRoleResolver.ResolveRolesAsync(requestContext.Headers, cancellationToken);
        if (!callerRoles.IsSuccess)
            return FromResult(BBT.Aether.Results.Result.Fail(callerRoles.Error));

        var input = new GetInstanceDataInput
        {
            Domain = domain,
            Workflow = workflow,
            Instance = instance,
            IfNoneMatch = ifNoneMatch,
            Version = version,
            Headers = requestContext.Headers,
            QueryParameters = requestContext.QueryParameters,
            Roles = callerRoles.Value
        };

        var result = await queryAppService.GetInstanceDataAsync(input, cancellationToken);

        if (result.IsNotModified)
            return StatusCode(304);

        if (result.Result.IsSuccess && result.Result.Value is { } value)
        {
            if (!string.IsNullOrEmpty(value.ETag))
                HttpContext.Response.Headers[HeadersConstants.ETag] = value.ETag;
            if (!string.IsNullOrEmpty(value.EntityEtag))
                HttpContext.Response.Headers[HeadersConstants.XEntityETag] = value.EntityEtag;
        }

        return FromResult(result.Result);
    }
}

public sealed record ChildSubflowFaultInput(
    Guid ParentInstanceId,
    TerminationContext Termination);
