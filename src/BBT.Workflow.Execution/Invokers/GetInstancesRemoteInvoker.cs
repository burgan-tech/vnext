using System.Diagnostics;
using System.Text.Json;
using BBT.Workflow.Execution.Bindings;
using BBT.Workflow.Execution.Metrics;
using BBT.Workflow.Execution.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Execution.Invokers;

/// <summary>
/// Remote invoker for GetInstances tasks.
/// Supports both Dapr service invocation and direct HTTP calls.
/// Calls the data function endpoint to retrieve a list of instance data.
/// </summary>
public sealed class GetInstancesRemoteInvoker : ITaskInvoker<GetInstancesBinding>
{
    private readonly DaprServiceInvocationClient _daprInvocation;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<GetInstancesRemoteInvoker> _logger;
    private readonly ITaskMetrics _metrics;
    private const string FailureOutcome = "failure";

    private readonly string _orchestrationAppId;

    public GetInstancesRemoteInvoker(
        DaprServiceInvocationClient daprInvocation,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<GetInstancesRemoteInvoker> logger,
        ITaskMetrics? metrics = null)
    {
        _daprInvocation = daprInvocation;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _metrics = metrics ?? NullTaskMetrics.Instance;
        _orchestrationAppId = VNextAppIds.OrchestratorOrDefault(
            configuration[VNextAppIds.ConfigKeys.Orchestrator],
            configuration[VNextAppIds.ConfigKeys.AppDomain]);
    }

    /// <inheritdoc />
    public string TaskType => TaskTypes.GetInstances;

    /// <inheritdoc />
    public Type BindingType => typeof(GetInstancesBinding);

    /// <inheritdoc />
    public async Task<TaskInvocationResult> InvokeAsync(
        TaskDescriptor<GetInstancesBinding> descriptor,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteAsync(descriptor.TaskKey, descriptor.Binding, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<TaskInvocationResult> InvokeAsync(
        string? taskKey,
        JsonElement binding,
        CancellationToken cancellationToken = default)
    {
        var typedBinding = binding.Deserialize<GetInstancesBinding>()
            ?? throw new InvalidOperationException("Failed to deserialize GetInstancesBinding");

        return await ExecuteAsync(taskKey, typedBinding, cancellationToken);
    }

    private async Task<TaskInvocationResult> ExecuteAsync(
        string? taskKey,
        GetInstancesBinding binding,
        CancellationToken cancellationToken)
    {
        // Route to Dapr or HttpClient based on binding
        if (binding.UseDapr && !string.IsNullOrEmpty(binding.DaprAppId))
        {
            return await ExecuteWithDaprAsync(taskKey, binding, cancellationToken);
        }

        return await ExecuteWithHttpClientAsync(taskKey, binding, cancellationToken);
    }

    private async Task<TaskInvocationResult> ExecuteWithDaprAsync(
        string? taskKey,
        GetInstancesBinding binding,
        CancellationToken cancellationToken)
    {
        var startTimestamp = Stopwatch.GetTimestamp();

        try
        {
            var request = PrepareDaprRequest(taskKey, binding);

            using var response = await _daprInvocation.SendAsync(request, cancellationToken);

            return await ProcessResponseAsync(binding, response, (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, cancellationToken);
        }
        catch (TaskCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _metrics.RecordTaskExecution(TaskType, "cancelled");
            _logger.LogWarning("GetInstances Dapr invocation was cancelled for task {TaskKey}: {Domain}/{Workflow}",
                taskKey, binding.Domain, binding.Workflow);

            return TaskInvocationResult.Failure(
                error: "GetInstances remote invocation was cancelled",
                executionDurationMs: (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                taskType: TaskType,
                metadata: CreateMetadata(binding, cancelled: true));
        }
        catch (Exception ex)
        {
            _metrics.RecordTaskExecution(TaskType, FailureOutcome);
            _logger.LogError(TaskInvocationWithholding.Exception(ex), "GetInstances Dapr invocation failed for task {TaskKey}: {Domain}/{Workflow}",
                taskKey, binding.Domain, binding.Workflow);

            return TaskInvocationResult.Failure(
                error: TaskInvocationWithholding.Text(ex.Message),
                executionDurationMs: (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                taskType: TaskType,
                metadata: CreateMetadata(binding, exceptionType: ex.GetType().Name));
        }
    }

    private async Task<TaskInvocationResult> ExecuteWithHttpClientAsync(
        string? taskKey,
        GetInstancesBinding binding,
        CancellationToken cancellationToken)
    {
        var startTimestamp = Stopwatch.GetTimestamp();

        try
        {
            var (httpClient, request) = PrepareHttpRequest(taskKey, binding);

            using var response = await httpClient.SendAsync(request, cancellationToken);

            return await ProcessResponseAsync(binding, response, (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds, cancellationToken);
        }
        catch (TaskCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _metrics.RecordTaskExecution(TaskType, "cancelled");
            _logger.LogWarning("GetInstances HTTP invocation was cancelled for task {TaskKey}: {Domain}/{Workflow}",
                taskKey, binding.Domain, binding.Workflow);

            return TaskInvocationResult.Failure(
                error: "GetInstances remote invocation was cancelled",
                executionDurationMs: (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                taskType: TaskType,
                metadata: CreateMetadata(binding, cancelled: true));
        }
        catch (HttpRequestException ex)
        {
            _metrics.RecordTaskExecution(TaskType, FailureOutcome);
            _logger.LogError(TaskInvocationWithholding.Exception(ex), "GetInstances HTTP invocation failed for task {TaskKey}: {Domain}/{Workflow}",
                taskKey, binding.Domain, binding.Workflow);

            return TaskInvocationResult.Failure(
                error: TaskInvocationWithholding.Text(ex.Message),
                executionDurationMs: (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                taskType: TaskType,
                metadata: CreateMetadata(binding, exceptionType: ex.GetType().Name));
        }
        catch (Exception ex)
        {
            _metrics.RecordTaskExecution(TaskType, FailureOutcome);
            _logger.LogError(TaskInvocationWithholding.Exception(ex), "GetInstances HTTP invocation failed for task {TaskKey}: {Domain}/{Workflow}",
                taskKey, binding.Domain, binding.Workflow);

            return TaskInvocationResult.Failure(
                error: TaskInvocationWithholding.Text(ex.Message),
                executionDurationMs: (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                taskType: TaskType,
                metadata: CreateMetadata(binding, exceptionType: ex.GetType().Name));
        }
    }

    private async Task<TaskInvocationResult> ProcessResponseAsync(
        GetInstancesBinding binding,
        HttpResponseMessage response,
        long executionDurationMs,
        CancellationToken cancellationToken)
    {
        var responseHeaders = InvokerHelpers.MergeHeaders(response.Headers, response.Content.Headers);
        var content = await response.ReadDecompressedContentAsync(cancellationToken);
        var responseData = InvokerHelpers.TryParseJson(content);
        var metadata = CreateMetadata(binding, reasonPhrase: response.ReasonPhrase);
        var isSuccess = response.IsSuccessStatusCode
            || AcceptedStatusCodeMatcher.IsAccepted((int)response.StatusCode, binding.AcceptedStatusCodes);

        _metrics.RecordTaskExecution(TaskType, isSuccess ? "success" : FailureOutcome);

        return isSuccess
            ? TaskInvocationResult.Success(
                data: responseData,
                body: content,
                statusCode: (int)response.StatusCode,
                executionDurationMs: executionDurationMs,
                taskType: TaskType,
                headers: responseHeaders,
                metadata: metadata)
            : TaskInvocationResult.Failure(
                error: $"HTTP {(int)response.StatusCode}: {response.ReasonPhrase}",
                statusCode: (int)response.StatusCode,
                body: content,
                executionDurationMs: executionDurationMs,
                taskType: TaskType,
                headers: responseHeaders,
                data: responseData,
                metadata: metadata);
    }

    private static string BuildPath(GetInstancesBinding binding)
    {
        // Build the path: /api/v1/{domain}/workflows/{workflow}/instances
        var path = $"/api/v1/{binding.Domain}/workflows/{binding.Workflow}/instances";

        var queryParams = new List<string>();

        if (binding.Page > 0)
            queryParams.Add($"page={binding.Page}");

        if (binding.PageSize > 0)
            queryParams.Add($"pageSize={binding.PageSize}");

        if (!string.IsNullOrEmpty(binding.Sort))
            queryParams.Add($"sort={Uri.EscapeDataString(binding.Sort)}");

        if (!string.IsNullOrWhiteSpace(binding.Filter))
        {
            queryParams.Add($"filter={Uri.EscapeDataString(binding.Filter)}");
        }

        if (queryParams.Count > 0)
            path += "?" + string.Join("&", queryParams);

        return path;
    }

    private HttpRequestMessage PrepareDaprRequest(string? taskKey, GetInstancesBinding binding)
    {
        using (InvokerActivityHelper.StartPrepareActivity(TaskType, taskKey ?? string.Empty))
        {
            var appId = binding.DaprAppId ?? _orchestrationAppId;
            return CreateDaprRequest(binding, appId);
        }
    }

    private (HttpClient Client, HttpRequestMessage Request) PrepareHttpRequest(string? taskKey, GetInstancesBinding binding)
    {
        using (InvokerActivityHelper.StartPrepareActivity(TaskType, taskKey ?? string.Empty))
        {
            var httpClient = CreateHttpClient(binding, taskKey);
            var request = CreateHttpRequest(binding);
            return (httpClient, request);
        }
    }

    private static HttpRequestMessage CreateDaprRequest(GetInstancesBinding binding, string appId)
    {
        var path = BuildPath(binding);

        var request = DaprServiceInvocationClient.CreateRequest(
            HttpMethod.Get,
            appId,
            path);

        // The task's own credential, the same header set as every other task invoker: the target domain exposes
        // the data (x-roles, x-masking, x-encryption) for this caller — a same-domain read evaluates the same set.
        InvokerHelpers.AddBindingHeaders(request, binding.Headers);
        InvokerHelpers.ApplyTrustedCorrelationHeaders(request, fillIdentity: false);
        // The orchestrator resolved the credential (HttpTaskInvocation.ResolveInstanceCallCredential); this host adds no
        // identity, and blank credential markers are removed before the request leaves. The orchestrator still keeps the
        // marker in the binding because an OLDER execution host fills an absent sub / act_sub from the trace.
        InvokerHelpers.DropBlankCredentialHeaders(request);
        return request;
    }

    private static HttpRequestMessage CreateHttpRequest(GetInstancesBinding binding)
    {
        var path = BuildPath(binding);

        if (string.IsNullOrEmpty(binding.BaseUrl))
            throw new InvalidOperationException("BaseUrl is required for HTTP execution");

        var baseUrl = binding.BaseUrl.TrimEnd('/') + "/";
        var requestUri = new Uri(new Uri(baseUrl), path.TrimStart('/'));

        var request = new HttpRequestMessage(HttpMethod.Get, requestUri);

        // The task's own credential, the same header set as every other task invoker: the target domain exposes
        // the data (x-roles, x-masking, x-encryption) for this caller — a same-domain read evaluates the same set.
        InvokerHelpers.AddBindingHeaders(request, binding.Headers);
        InvokerHelpers.ApplyTrustedCorrelationHeaders(request, fillIdentity: false);
        // The orchestrator resolved the credential (HttpTaskInvocation.ResolveInstanceCallCredential); this host adds no
        // identity, and blank credential markers are removed before the request leaves. The orchestrator still keeps the
        // marker in the binding because an OLDER execution host fills an absent sub / act_sub from the trace.
        InvokerHelpers.DropBlankCredentialHeaders(request);
        return request;
    }

    private Dictionary<string, object> CreateMetadata(
        GetInstancesBinding binding,
        bool cancelled = false,
        string? reasonPhrase = null,
        string? exceptionType = null)
    {
        var metadata = new Dictionary<string, object>
        {
            ["Domain"] = binding.Domain,
            ["Workflow"] = binding.Workflow,
            ["Page"] = binding.Page,
            ["PageSize"] = binding.PageSize,
            ["OrchestrationAppId"] = _orchestrationAppId
        };

        if (cancelled)
            metadata["Cancelled"] = true;

        if (!string.IsNullOrEmpty(reasonPhrase))
            metadata["ReasonPhrase"] = reasonPhrase;

        if (!string.IsNullOrEmpty(exceptionType))
            metadata["ExceptionType"] = exceptionType;

        return metadata;
    }

    private HttpClient CreateHttpClient(GetInstancesBinding binding, string? taskKey)
    {
        var clientName = binding.ValidateSSL
            ? WorkflowHttpClientNames.Default
            : WorkflowHttpClientNames.NoSslValidation;

        if (!binding.ValidateSSL)
        {
            _logger.LogDebug(
                "SSL certificate validation is disabled for {TaskType} task {TaskKey}",
                TaskType, taskKey);
        }

        var client = _httpClientFactory.CreateClient(clientName);
        client.Timeout = TimeSpan.FromSeconds(binding.TimeoutSeconds);
        
        return client;
    }
}
