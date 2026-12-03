using System.Text.Json;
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
using BBT.Workflow.Tasks.Mapping;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Tasks.Executors;

/// <summary>
/// Executor for GetInstance tasks that retrieve a full instance projection (metadata + data)
/// from workflow instances. Domain-aware: uses the local IInstanceQueryGateway for the same domain,
/// RemoteInvokerService for cross-domain execution. Both paths surface an identical
/// <see cref="GetInstanceOutput"/> shape to the script context.
/// </summary>
public sealed class GetInstanceTaskExecutor : TriggerTaskExecutorBase<GetInstanceTask>
{
    private readonly IInstanceQueryGateway _instanceQueryGateway;
    private readonly IDomainDiscoveryResolver _endpointResolver;
    private readonly ICurrentUser _currentUser;

    /// <summary>
    /// Initializes a new instance of GetInstanceTaskExecutor.
    /// </summary>
    public GetInstanceTaskExecutor(
        IScriptEngine scriptEngine,
        IRuntimeInfoProvider runtimeInfoProvider,
        IRemoteInvokerService remoteInvoker,
        IInstanceQueryGateway instanceQueryGateway,
        IDomainDiscoveryResolver endpointResolver,
        ICurrentUser currentUser,
        ILogger<GetInstanceTaskExecutor> logger,
        ITaskMappingRunner? mappingRunner = null)
        : base(scriptEngine, runtimeInfoProvider, remoteInvoker, logger, mappingRunner)
    {
        _instanceQueryGateway = instanceQueryGateway;
        _endpointResolver = endpointResolver;
        _currentUser = currentUser;
    }

    /// <inheritdoc />
    public override TaskType TaskType => TaskType.GetInstance;

    /// <inheritdoc />
    protected override string GetTargetDomain(GetInstanceTask task) => task.TriggerDomain;

    /// <inheritdoc />
    protected override async Task<Result<TaskInvocationResult>> InvokeAsync(
        GetInstanceTask task,
        TaskExecutorContext context,
        CancellationToken cancellationToken)
    {
        // Resolve instance identifier
        var instanceIdResult = ResolveInstanceIdentifier(task);
        if (!instanceIdResult.IsSuccess)
        {
            Logger.TaskInstanceResolutionFailed(
                task.Key,
                TaskType.ToString(),
                context.ScriptContext?.Instance?.Id ?? Guid.Empty,
                TransientInputDiagnostics.Text(instanceIdResult.Error.Message ?? "Unknown error"));
            return Result<TaskInvocationResult>.Fail(instanceIdResult.Error);
        }

        var instanceIdentifier = instanceIdResult.Value!;
        var isSameDomain = IsSameDomain(task);

        Logger.LogDebug(
            "GetInstance task {TaskKey} targeting domain {TargetDomain}, instance {InstanceId}, same domain: {IsSameDomain}",
            task.Key, task.TriggerDomain, instanceIdentifier, isSameDomain);

        if (isSameDomain)
        {
            return await RunLocalScopedAsync(
                task,
                targetFlow: task.TriggerFlow,
                targetInstance: instanceIdentifier,
                ct => ExecuteLocalAsync(task, instanceIdentifier, context, ct),
                cancellationToken);
        }

        return await ExecuteRemoteAsync(task, instanceIdentifier, context, cancellationToken);
    }

    private static Result<string> ResolveInstanceIdentifier(GetInstanceTask task)
    {
        if (!string.IsNullOrEmpty(task.Identifier))
        {
            return Result<string>.Ok(task.Identifier);
        }

        return Result<string>.Fail(Error.Validation(
            WorkflowErrorCodes.TaskExecution,
            "GetInstance task requires either instanceId or key to be specified"));
    }

    private async Task<Result<TaskInvocationResult>> ExecuteLocalAsync(
        GetInstanceTask task,
        string instanceIdentifier,
        TaskExecutorContext context,
        CancellationToken cancellationToken)
    {
        Logger.LogDebug("Using local IInstanceQueryGateway for GetInstance task {TaskKey}", task.Key);

        try
        {
            // Read as the task's own credential, exactly as the remote invoker would send it cross-domain.
            var headers = BuildReadCredential(task.Headers, context.ScriptContext);
            var input = new GetInstanceInput
            {
                Domain = task.TriggerDomain,
                Workflow = task.TriggerFlow,
                Instance = instanceIdentifier,
                Extensions = task.Extensions,
                Headers = headers,
                // Row security (vnext#1107) applies to the GetInstance task exactly as to the GET endpoint.
                ApplyRowSecurity = true
            };

            ConditionalResult<GetInstanceOutput> result;
            using (ReadAs(_currentUser, headers))
                result = await _instanceQueryGateway.GetInstanceAsync(input, cancellationToken);
            if (!result.Result.IsSuccess)
            {
                Logger.TaskLocalExecutionFailed(
                    task.Key,
                    TaskType.ToString(),
                    instanceIdentifier,
                    TransientInputDiagnostics.Text(result.Result.Error.Message ?? "GetInstance failed"));
                return Result<TaskInvocationResult>.Ok(TaskInvocationResult.Failure(
                    error: result.Result.Error.Message ?? "GetInstance failed",
                    statusCode: MapErrorToStatusCode(result.Result.Error),
                    taskType: TaskType.ToString()));
            }

            // Handle not modified (304) scenario
            if (result.IsNotModified)
            {
                return Result<TaskInvocationResult>.Ok(TaskInvocationResult.Success(
                    data: null,
                    statusCode: 304,
                    taskType: TaskType.ToString(),
                    metadata: new Dictionary<string, object>
                    {
                        ["NotModified"] = true
                    }));
            }

            return Result<TaskInvocationResult>.Ok(TaskInvocationResult.Success(
                data: result.Result.Value,
                statusCode: 200,
                taskType: TaskType.ToString()));
        }
        catch (Exception ex)
        {
            Logger.TaskLocalExecutionFailed(
                task.Key,
                TaskType.ToString(),
                instanceIdentifier,
                TransientInputDiagnostics.Text(ex.Message));

            return Result<TaskInvocationResult>.Fail(
                Error.Failure(
                    WorkflowErrorCodes.TaskExecution,
                    $"GetInstance execution failed: {ex.Message}",
                    detail: ex.GetType().Name));
        }
    }

    private async Task<Result<TaskInvocationResult>> ExecuteRemoteAsync(
        GetInstanceTask task,
        string instanceIdentifier,
        TaskExecutorContext context,
        CancellationToken cancellationToken)
    {
        Logger.LogDebug("Using RemoteInvokerService for GetInstance task {TaskKey}", task.Key);
        try
        {
            // Create envelope from task using TaskBindingMapper
            var envelopeResult = TaskBindingMapper.CreateEnvelope(task);
            if (!envelopeResult.IsSuccess)
            {
                Logger.TaskEnvelopeCreationFailed(
                    task.Key,
                    TaskType.ToString(),
                    context.ScriptContext?.Instance?.Id ?? Guid.Empty,
                    TransientInputDiagnostics.Text(envelopeResult.Error.Message ?? "Failed to create envelope"));
                return Result<TaskInvocationResult>.Fail(envelopeResult.Error);
            }

            // Enrich binding with runtime context (endpoint, headers, resolved instance)
            var enrichResult = await EnrichBindingAsync(
                envelopeResult.Value!,
                task.TriggerDomain,
                task.UseDapr,
                instanceIdentifier,
                context.ScriptContext,
                cancellationToken);

            if (!enrichResult.IsSuccess)
            {
                Logger.TaskRemoteExecutionFailed(
                    task.Key,
                    TaskType.ToString(),
                    context.ScriptContext?.Instance?.Id ?? Guid.Empty,
                    TransientInputDiagnostics.Text(enrichResult.Error.Message ?? "Failed to resolve endpoint"));
                return Result<TaskInvocationResult>.Fail(enrichResult.Error);
            }

            var traceContext = RemoteInvoker.CreateTraceContext(context.ScriptContext);
            var result = await RemoteInvoker.InvokeAsync(
                TaskTypes.GetInstance,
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
                    TransientInputDiagnostics.Text(result.Error.Message ?? "Unknown error"));
            }

            return result;
        }
        catch (Exception ex)
        {
            Logger.TaskRemoteExecutionFailed(
                task.Key,
                TaskType.ToString(),
                context.ScriptContext?.Instance?.Id ?? Guid.Empty,
                TransientInputDiagnostics.Text(ex.Message));

            return Result<TaskInvocationResult>.Fail(
                Error.Failure(
                    WorkflowErrorCodes.TaskExecution,
                    $"GetInstance remote execution failed: {ex.Message}",
                    detail: ex.GetType().Name));
        }
    }

    private async Task<Result<TaskEnvelope>> EnrichBindingAsync(
        TaskEnvelope envelope,
        string targetDomain,
        bool useDapr,
        string instanceIdentifier,
        ScriptContext? scriptContext,
        CancellationToken cancellationToken)
    {
        // Deserialize binding
        var binding = envelope.Binding.Deserialize<GetInstanceBinding>();
        if (binding == null)
        {
            return Result<TaskEnvelope>.Fail(Error.Failure(
                WorkflowErrorCodes.TaskBindingMappingFailed,
                "Failed to deserialize GetInstanceBinding"));
        }

        // Resolve endpoint
        var preferredKind = useDapr ? EndpointKind.Dapr : EndpointKind.Url;
        var endpointResult = await _endpointResolver.GetEndpointAsync(
            targetDomain, preferredKind, cancellationToken);

        if (!endpointResult.IsSuccess)
        {
            return Result<TaskEnvelope>.Fail(endpointResult.Error);
        }

        var endpoint = endpointResult.Value!;

        // Create enriched binding with runtime context
        var enrichedBinding = new GetInstanceBinding
        {
            Domain = binding.Domain,
            Workflow = binding.Workflow,
            Instance = instanceIdentifier,
            Extensions = binding.Extensions,
            ETag = binding.ETag,
            UseDapr = binding.UseDapr,
            ValidateSSL = binding.ValidateSSL,
            TimeoutSeconds = binding.TimeoutSeconds,
            Headers = SerializeReadCredential(binding.Headers, scriptContext),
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
}