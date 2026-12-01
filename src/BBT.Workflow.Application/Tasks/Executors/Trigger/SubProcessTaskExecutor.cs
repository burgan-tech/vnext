using System.Text.Json;
using BBT.Aether;
using BBT.Aether.Guids;
using BBT.Aether.Results;
using BBT.Aether.Users;
using BBT.Workflow.Definitions;
using BBT.Workflow.Discovery;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.Bindings;
using BBT.Workflow.Gateway;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using BBT.Workflow.Runtime;
using BBT.Workflow.Scripting;
using BBT.Workflow.SubFlow;
using BBT.Workflow.Tasks.Mapping;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Tasks.Executors;

/// <summary>
/// Executor for SubProcess tasks that start new subprocess workflow instances.
/// Domain-aware: uses local IInstanceCommandAppService for same domain,
/// RemoteInvokerService for cross-domain execution.
/// Correlation is ALWAYS saved locally regardless of execution path, and BEFORE the child is started
/// (<see cref="ISubProcessCorrelationRecorder"/>).
/// </summary>
public sealed class SubProcessTaskExecutor : TriggerTaskExecutorBase<SubProcessTask>
{
    private readonly IInstanceCommandGateway _instanceCommandGateway;
    private readonly ISubProcessCorrelationRecorder _correlationRecorder;
    private readonly IGuidGenerator _guidGenerator;
    private readonly IConfiguration _configuration;
    private readonly IDomainDiscoveryResolver _endpointResolver;
    private readonly ICurrentUser _currentUser;

    /// <summary>
    /// Initializes a new instance of SubProcessTaskExecutor.
    /// </summary>
    public SubProcessTaskExecutor(
        IScriptEngine scriptEngine,
        IRuntimeInfoProvider runtimeInfoProvider,
        IRemoteInvokerService remoteInvoker,
        IInstanceCommandGateway instanceCommandGateway,
        ISubProcessCorrelationRecorder correlationRecorder,
        IGuidGenerator guidGenerator,
        IConfiguration configuration,
        IDomainDiscoveryResolver endpointResolver,
        ICurrentUser currentUser,
        ILogger<SubProcessTaskExecutor> logger,
        ITaskMappingRunner? mappingRunner = null)
        : base(scriptEngine, runtimeInfoProvider, remoteInvoker, logger, mappingRunner)
    {
        _instanceCommandGateway = instanceCommandGateway;
        _correlationRecorder = correlationRecorder;
        _guidGenerator = guidGenerator;
        _configuration = configuration;
        _endpointResolver = endpointResolver;
        _currentUser = currentUser;
    }

    /// <inheritdoc />
    public override TaskType TaskType => TaskType.SubProcess;

    /// <inheritdoc />
    protected override string GetTargetDomain(SubProcessTask task) => task.TriggerDomain;

    /// <inheritdoc />
    /// <remarks>
    /// The child is recorded on the parent BEFORE it is started (vnext#1259), as the SubFlow step records an <c>S</c>
    /// child: a child can end inside its own start (a sync start that runs straight to a final state) or before the start
    /// call answers, and its end must find the record on its first delivery — across domains the relay is its only one.
    /// A start that succeeded pins the record to the child's resolved version; a start that failed or threw withdraws it,
    /// unless an end already closed it.
    /// </remarks>
    protected override async Task<Result<TaskInvocationResult>> InvokeAsync(
        SubProcessTask task,
        TaskExecutorContext context,
        CancellationToken cancellationToken)
    {
        // Generate IDs for correlation tracking
        var subFlowInstanceId = _guidGenerator.Create();
        var correlationId = _guidGenerator.Create();
        var isSameDomain = IsSameDomain(task);

        Logger.LogDebug("SubProcess task {TaskKey} targeting domain {TargetDomain}, same domain: {IsSameDomain}",
            task.Key, task.TriggerDomain, isSameDomain);

        var correlation = ResultExtensions.Try(
            () => NewCorrelation(task, context, correlationId, subFlowInstanceId),
            ex => Error.Failure(
                WorkflowErrorCodes.TriggerSubProcessExecutionFailed,
                $"Failed to create correlation for SubProcess task: {ex.Message}"));
        var recorded = correlation.IsSuccess
            ? await _correlationRecorder.RecordAsync(correlation.Value!, cancellationToken)
            : Result<SubProcessCorrelationRecord>.Fail(correlation.Error);
        if (!recorded.IsSuccess)
        {
            // No child is started without its record.
            Logger.TaskCorrelationFailed(
                task.Key,
                TaskType.ToString(),
                context.ScriptContext?.Instance?.Id ?? Guid.Empty,
                recorded.Error.Message ?? "Unknown error");
            return Result<TaskInvocationResult>.Fail(recorded.Error);
        }

        TaskInvocationResult result;
        try
        {
            if (isSameDomain)
            {
                var scoped = await RunLocalScopedAsync(
                    task,
                    targetFlow: task.TriggerFlow,
                    targetInstance: subFlowInstanceId.ToString(),
                    async ct => Result<TaskInvocationResult>.Ok(
                        await ExecuteLocalAsync(task, context, subFlowInstanceId, correlationId, ct)),
                    cancellationToken);
                result = scoped.Value!;
            }
            else
            {
                result = await ExecuteRemoteAsync(task, context, subFlowInstanceId, correlationId, cancellationToken);
            }
        }
        catch
        {
            // Nothing tells whether the child started (a cancelled or timed-out call): a failed start leaves no record,
            // and an end that already closed it keeps it.
            await _correlationRecorder.WithdrawAsync(recorded.Value!);
            throw;
        }

        if (result.IsSuccess)
        {
            await _correlationRecorder.PinVersionAsync(
                recorded.Value!, ReadResolvedVersion(result.Metadata), cancellationToken);
        }
        else
        {
            await _correlationRecorder.WithdrawAsync(recorded.Value!);
        }

        return Result<TaskInvocationResult>.Ok(result);
    }

    /// <summary>
    /// The parent's record of the child, as the child is about to be started: the authored version until a start that
    /// succeeded reports the resolved one.
    /// </summary>
    private static InstanceCorrelation NewCorrelation(
        SubProcessTask task,
        TaskExecutorContext context,
        Guid correlationId,
        Guid subFlowInstanceId)
    {
        var parent = context.ScriptContext?.Instance
                     ?? throw new InvalidOperationException("A SubProcess task runs only on a parent instance.");
        return InstanceCorrelation.Create(
            correlationId,
            parent.Id,
            parent.GetCurrentState,
            subFlowInstanceId,
            SubFlowType.SubProcess.Code,
            task.TriggerDomain,
            task.TriggerFlow,
            task.TriggerVersion);
    }

    /// <summary>The child's resolved flow version from a start's metadata; null when an older runtime reported none.</summary>
    private static string? ReadResolvedVersion(IReadOnlyDictionary<string, object>? metadata) =>
        metadata is not null && metadata.TryGetValue(ResolvedVersionMetadataKey, out var version)
            ? ReadMetadataString(version)
            : null;

    private async Task<TaskInvocationResult> ExecuteLocalAsync(
        SubProcessTask task,
        TaskExecutorContext context,
        Guid subFlowInstanceId,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        Logger.LogDebug("Using local IInstanceCommandGateway for SubProcess task {TaskKey}", task.Key);

        try
        {
            var input = BuildStartInstanceInput(task, context.ScriptContext, subFlowInstanceId);
            // The call runs as the resolved header set's user, not as the ambient pipeline caller.
            var result = await RunAsResolvedUserAsync(
                _currentUser,
                input.Headers,
                () => _instanceCommandGateway.StartAsync(input, cancellationToken));

            if (!result.IsSuccess)
            {
                Logger.TaskLocalExecutionFailed(
                    task.Key,
                    TaskType.ToString(),
                    context.ScriptContext?.Instance?.Id.ToString() ?? string.Empty,
                    result.Error.Message ?? "SubProcess start failed");
                return TaskInvocationResult.Failure(
                    error: result.Error.Message ?? "SubProcess start failed",
                    statusCode: MapErrorToStatusCode(result.Error),
                    taskType: TaskType.ToString(),
                    metadata: new Dictionary<string, object>
                    {
                        ["SubFlowInstanceId"] = subFlowInstanceId,
                        ["CorrelationId"] = correlationId
                    });
            }

            return TaskInvocationResult.Success(
                data: new
                {
                    result.Value,
                    SubFlowInstanceId = subFlowInstanceId,
                    CorrelationId = correlationId
                },
                statusCode: 200,
                taskType: TaskType.ToString(),
                metadata: SuccessMetadata(subFlowInstanceId, correlationId, result.Value?.FlowVersion));
        }
        catch (Exception ex)
        {
            Logger.TaskLocalExecutionFailed(
                task.Key,
                TaskType.ToString(),
                context.ScriptContext?.Instance?.Id.ToString() ?? string.Empty,
                ex.Message);

            return TaskInvocationResult.Failure(
                error: $"SubProcess execution failed: {ex.Message}",
                statusCode: 500,
                taskType: TaskType.ToString(),
                metadata: new Dictionary<string, object>
                {
                    ["SubFlowInstanceId"] = subFlowInstanceId,
                    ["CorrelationId"] = correlationId,
                    ["ExceptionType"] = ex.GetType().Name
                });
        }
    }

    private async Task<TaskInvocationResult> ExecuteRemoteAsync(
        SubProcessTask task,
        TaskExecutorContext context,
        Guid subFlowInstanceId,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        Logger.LogDebug("Using RemoteInvokerService for SubProcess task {TaskKey}", task.Key);

        // Create envelope from task using TaskBindingMapper
        var envelopeResult = TaskBindingMapper.CreateEnvelope(task);
        if (!envelopeResult.IsSuccess)
        {
            Logger.TaskEnvelopeCreationFailed(
                task.Key,
                TaskType.ToString(),
                context.ScriptContext?.Instance?.Id ?? Guid.Empty,
                envelopeResult.Error.Message ?? "Failed to create envelope");
            return TaskInvocationResult.Failure(
                error: envelopeResult.Error.Message ?? "Failed to create envelope",
                statusCode: 500,
                taskType: TaskType.ToString(),
                metadata: new Dictionary<string, object>
                {
                    ["SubFlowInstanceId"] = subFlowInstanceId,
                    ["CorrelationId"] = correlationId
                });
        }

        // Enrich binding with runtime context (endpoint, headers, callback, instanceId, extraProperties)
        var enrichResult = await EnrichSubProcessBindingAsync(
            envelopeResult.Value!,
            task,
            context,
            subFlowInstanceId,
            cancellationToken);

        if (!enrichResult.IsSuccess)
        {
            Logger.TaskRemoteExecutionFailed(
                task.Key,
                TaskType.ToString(),
                context.ScriptContext?.Instance?.Id ?? Guid.Empty,
                enrichResult.Error.Message ?? "Failed to resolve endpoint");
            return TaskInvocationResult.Failure(
                error: enrichResult.Error.Message ?? "Failed to resolve endpoint",
                statusCode: 500,
                taskType: TaskType.ToString(),
                metadata: new Dictionary<string, object>
                {
                    ["SubFlowInstanceId"] = subFlowInstanceId,
                    ["CorrelationId"] = correlationId
                });
        }

        var traceContext = RemoteInvoker.CreateTraceContext(context.ScriptContext);
        var result = await RemoteInvoker.InvokeAsync(
            TaskTypes.SubProcess,
            task.Key,
            enrichResult.Value!,
            traceContext,
            cancellationToken);

        if (!result.IsSuccess)
        {
            Logger.TaskRemoteExecutionFailed(
                task.Key,
                TaskType.ToString(),
                context.ScriptContext?.Instance?.Id ?? Guid.Empty,
                result.Error.Message ?? "Remote SubProcess execution failed");
            return TaskInvocationResult.Failure(
                error: result.Error.Message ?? "Remote SubProcess execution failed",
                statusCode: 500,
                taskType: TaskType.ToString(),
                metadata: new Dictionary<string, object>
                {
                    ["SubFlowInstanceId"] = subFlowInstanceId,
                    ["CorrelationId"] = correlationId
                });
        }

        // Merge correlation metadata into result
        var remoteResult = result.Value!;
        var metadata = remoteResult.Metadata ?? new Dictionary<string, object>();
        metadata["SubFlowInstanceId"] = subFlowInstanceId;
        metadata["CorrelationId"] = correlationId;

        return new TaskInvocationResult
        {
            IsSuccess = remoteResult.IsSuccess,
            StatusCode = remoteResult.StatusCode,
            Data = remoteResult.Data ?? new
            {
                SubFlowInstanceId = subFlowInstanceId,
                CorrelationId = correlationId
            },
            Body = remoteResult.Body,
            ErrorMessage = remoteResult.ErrorMessage,
            ExecutionDurationMs = remoteResult.ExecutionDurationMs,
            TaskType = TaskType.ToString(),
            Headers = remoteResult.Headers,
            Metadata = metadata
        };
    }

    private async Task<Result<TaskEnvelope>> EnrichSubProcessBindingAsync(
        TaskEnvelope envelope,
        SubProcessTask task,
        TaskExecutorContext context,
        Guid subFlowInstanceId,
        CancellationToken cancellationToken)
    {
        // Deserialize binding
        var binding = envelope.Binding.Deserialize<SubProcessBinding>();
        if (binding == null)
        {
            return Result<TaskEnvelope>.Fail(Error.Failure(
                WorkflowErrorCodes.TaskBindingMappingFailed,
                "Failed to deserialize SubProcessBinding"));
        }

        // Resolve endpoint
        var preferredKind = task.UseDapr ? EndpointKind.Dapr : EndpointKind.Url;
        var endpointResult = await _endpointResolver.GetEndpointAsync(
            task.TriggerDomain, preferredKind, cancellationToken);

        if (!endpointResult.IsSuccess)
        {
            return Result<TaskEnvelope>.Fail(endpointResult.Error);
        }

        var endpoint = endpointResult.Value!;

        // Create enriched binding with runtime context
        var enrichedBinding = new SubProcessBinding
        {
            Domain = binding.Domain,
            Workflow = binding.Workflow,
            Version = binding.Version,
            Key = binding.Key,
            Body = binding.Body,
            Tags = binding.Tags,
            Sync = binding.Sync,
            UseDapr = binding.UseDapr,
            ValidateSSL = binding.ValidateSSL,
            TimeoutSeconds = binding.TimeoutSeconds,
            InstanceId = subFlowInstanceId,
            Callback = GetCallbackAppId(),
            ExtraProperties = BuildExtraPropertiesAsDictionary(context.ScriptContext),
            // Caller credential: the mapping decides, blank included — HttpTaskInvocation.ResolveInstanceCallCredential. A blank value is NOT filled from the caller.
            Headers = Execution.HttpTaskInvocation.ResolveInstanceCallCredentialJson(binding.Headers, CallerHeadersOf(context.ScriptContext)),
            BaseUrl = endpoint.BaseUrl.ToString(),
            DaprAppId = endpoint.DaprAppId,
            AcceptedStatusCodes = binding.AcceptedStatusCodes
        };

        return Result.Ok(new TaskEnvelope
        {
            TaskType = envelope.TaskType,
            TaskKey = envelope.TaskKey,
            Binding = JsonSerializer.SerializeToElement(enrichedBinding)
        });
    }

    private StartInstanceInput BuildStartInstanceInput(SubProcessTask task, ScriptContext context,
        Guid subFlowInstanceId)
    {
        // Caller credential: the mapping decides, blank included — HttpTaskInvocation.ResolveInstanceCallCredential. A blank value is NOT filled from the caller.
        var headers = Execution.HttpTaskInvocation.ResolveInstanceCallCredential(
            ConvertTaskHeadersToDictionary(task.Headers), CallerHeadersOf(context));

        return new StartInstanceInput(
                domain: task.TriggerDomain,
                workflow: task.TriggerFlow,
                version: task.TriggerVersion,
                sync: task.TriggerSync)
            {
                Instance = new CreateInstanceInput
                {
                    Id = subFlowInstanceId,
                    Key = task.TriggerKey,
                    Attributes = task.Body,
                    Tags = task.TriggerTags,
                    Callback = GetCallbackAppId(),
                    ExtraProperties = BuildExtraProperties(context)
                },
                Headers = headers,
                StrictIdempotency = true, // Service-to-service call: return 409 if active instance exists
                TrustedPayload = true // task body is authored by the flow, not a client
            };
    }

    private const string ResolvedVersionMetadataKey = SubProcessMetadataKeys.ResolvedFlowVersion;

    // A remote result's metadata is JSON-deserialized (values arrive as JsonElement); the local
    // path hands the in-memory string straight through.
    private static string? ReadMetadataString(object? value) => value switch
    {
        string text => text,
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } element => element.GetString(),
        _ => null
    };

    private static Dictionary<string, object> SuccessMetadata(
        Guid subFlowInstanceId, Guid correlationId, string? resolvedVersion)
    {
        var metadata = new Dictionary<string, object>
        {
            ["SubFlowInstanceId"] = subFlowInstanceId,
            ["CorrelationId"] = correlationId
        };
        if (!string.IsNullOrWhiteSpace(resolvedVersion))
        {
            metadata[ResolvedVersionMetadataKey] = resolvedVersion;
        }

        return metadata;
    }

    private string? GetCallbackAppId() => _configuration["DAPR_APP_ID"];

    /// <summary>
    /// The parent block of a SubProcess child, for the local start input. Same content as
    /// <see cref="BuildExtraPropertiesAsDictionary"/>, which is the single source of both.
    /// </summary>
    private static ExtraPropertyDictionary BuildExtraProperties(ScriptContext context) =>
        new(BuildExtraPropertiesAsDictionary(context).ToDictionary(kv => kv.Key, kv => (object?)kv.Value));

    /// <summary>
    /// The parent block of a SubProcess child: what the child reads to classify itself as a
    /// SubProcess (<c>parent.*</c>, flow type <c>P</c>) and to find its chain root.
    /// </summary>
    private static Dictionary<string, object> BuildExtraPropertiesAsDictionary(ScriptContext context)
    {
        var instance = context.Instance
                       ?? throw new InvalidOperationException("A SubProcess task runs only on a parent instance.");

        return new Dictionary<string, object>
        {
            [DomainConsts.MetaDataKeys.Id] = instance.Id,
            [DomainConsts.MetaDataKeys.Key] = instance.Key ?? string.Empty,
            [DomainConsts.MetaDataKeys.Domain] = context.Workflow.Domain,
            [DomainConsts.MetaDataKeys.Flow] = context.Workflow.Key,
            [DomainConsts.MetaDataKeys.Version] = context.Workflow.Version,
            [DomainConsts.MetaDataKeys.State] = instance.GetCurrentState,
            [DomainConsts.MetaDataKeys.Transition] = context.Transition.Key ?? string.Empty,
            [DomainConsts.MetaDataKeys.FlowType] = SubFlowType.SubProcess.Code,
            // The parent's root (the parent itself when it is a root), as SubflowStarter writes it.
            // Without it the child resolves itself as the root and the chain restarts there (#1267).
            [DomainConsts.MetaDataKeys.RootInstanceId] = instance.GetRootInstanceId()
        };
    }
}
