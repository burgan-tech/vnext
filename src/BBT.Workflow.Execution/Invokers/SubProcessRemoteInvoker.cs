using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BBT.Workflow.Execution.Bindings;
using BBT.Workflow.Execution.Metrics;
using BBT.Workflow.Execution.RuntimeCaller;
using BBT.Workflow.Execution.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Execution.Invokers;

/// <summary>
/// Remote invoker for SubProcess tasks.
/// Supports both Dapr service invocation and direct HTTP calls.
/// Used for cross-domain subprocess workflow instance creation.
/// Note: This invoker ONLY starts the subprocess. Correlation management is handled
/// by the orchestration layer (SubProcessTaskInvoker in Application).
/// </summary>
public sealed class SubProcessRemoteInvoker : ITaskInvoker<SubProcessBinding>
{
    private readonly DaprServiceInvocationClient _daprInvocation;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<SubProcessRemoteInvoker> _logger;
    private readonly ITaskMetrics _metrics;
    private readonly IRuntimeCallerSigner _runtimeCallerSigner;
    private const string FailureOutcome = "failure";

    private readonly string _orchestrationAppId;

    public SubProcessRemoteInvoker(
        DaprServiceInvocationClient daprInvocation,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<SubProcessRemoteInvoker> logger,
        ITaskMetrics? metrics = null,
        IRuntimeCallerSigner? runtimeCallerSigner = null)
    {
        _daprInvocation = daprInvocation;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _metrics = metrics ?? NullTaskMetrics.Instance;
        _runtimeCallerSigner = runtimeCallerSigner ?? NullRuntimeCallerSigner.Instance;
        _orchestrationAppId = VNextAppIds.OrchestratorOrDefault(
            configuration[VNextAppIds.ConfigKeys.Orchestrator],
            configuration[VNextAppIds.ConfigKeys.AppDomain]);
    }

    /// <inheritdoc />
    public string TaskType => TaskTypes.SubProcess;

    /// <inheritdoc />
    public Type BindingType => typeof(SubProcessBinding);

    /// <inheritdoc />
    public async Task<TaskInvocationResult> InvokeAsync(
        TaskDescriptor<SubProcessBinding> descriptor,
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
        var typedBinding = binding.Deserialize<SubProcessBinding>()
            ?? throw new InvalidOperationException("Failed to deserialize SubProcessBinding");

        return await ExecuteAsync(taskKey, typedBinding, cancellationToken);
    }

    private async Task<TaskInvocationResult> ExecuteAsync(
        string? taskKey,
        SubProcessBinding binding,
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
        SubProcessBinding binding,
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
            _logger.LogWarning("SubProcess Dapr invocation was cancelled for task {TaskKey}: {Domain}/{Workflow}",
                taskKey, binding.Domain, binding.Workflow);

            return TaskInvocationResult.Failure(
                error: "SubProcess remote invocation was cancelled",
                executionDurationMs: (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                taskType: TaskType,
                metadata: CreateMetadata(binding, cancelled: true));
        }
        catch (Exception ex)
        {
            _metrics.RecordTaskExecution(TaskType, FailureOutcome);
            _logger.LogError(TaskInvocationWithholding.Exception(ex), "SubProcess Dapr invocation failed for task {TaskKey}: {Domain}/{Workflow}",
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
        SubProcessBinding binding,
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
            _logger.LogWarning("SubProcess HTTP invocation was cancelled for task {TaskKey}: {Domain}/{Workflow}",
                taskKey, binding.Domain, binding.Workflow);

            return TaskInvocationResult.Failure(
                error: "SubProcess remote invocation was cancelled",
                executionDurationMs: (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                taskType: TaskType,
                metadata: CreateMetadata(binding, cancelled: true));
        }
        catch (HttpRequestException ex)
        {
            _metrics.RecordTaskExecution(TaskType, FailureOutcome);
            _logger.LogError(TaskInvocationWithholding.Exception(ex), "SubProcess HTTP invocation failed for task {TaskKey}: {Domain}/{Workflow}",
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
            _logger.LogError(TaskInvocationWithholding.Exception(ex), "SubProcess HTTP invocation failed for task {TaskKey}: {Domain}/{Workflow}",
                taskKey, binding.Domain, binding.Workflow);

            return TaskInvocationResult.Failure(
                error: TaskInvocationWithholding.Text(ex.Message),
                executionDurationMs: (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                taskType: TaskType,
                metadata: CreateMetadata(binding, exceptionType: ex.GetType().Name));
        }
    }

    private async Task<TaskInvocationResult> ProcessResponseAsync(
        SubProcessBinding binding,
        HttpResponseMessage response,
        long executionDurationMs,
        CancellationToken cancellationToken)
        {
        var responseHeaders = InvokerHelpers.MergeHeaders(response.Headers, response.Content.Headers);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);
        var responseData = InvokerHelpers.TryParseJson(content);
        var metadata = CreateMetadata(binding, reasonPhrase: response.ReasonPhrase);
        var isSuccess = response.IsSuccessStatusCode
            || AcceptedStatusCodeMatcher.IsAccepted((int)response.StatusCode, binding.AcceptedStatusCodes);

        // The child may have resolved a floating reference ("1", default pointer) to a full version;
        // report it so the parent's correlation pins to it. Older runtimes send none.
        if (isSuccess && TryReadFlowVersion(content) is { } flowVersion)
            metadata[SubProcessMetadataKeys.ResolvedFlowVersion] = flowVersion;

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

    private static string? TryReadFlowVersion(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return null;

        try
        {
            using var document = JsonDocument.Parse(content);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("flowVersion", out var value)
                   && value.ValueKind == JsonValueKind.String
                   && !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string BuildPath(SubProcessBinding binding)
    {
        var path = $"/api/v1/{binding.Domain}/workflows/{binding.Workflow}/sub/instances/start";

        var queryParams = new List<string>();
        if (!string.IsNullOrEmpty(binding.Version))
            queryParams.Add($"version={Uri.EscapeDataString(binding.Version)}");
        if (binding.Sync)
            queryParams.Add("sync=true");
        else
            queryParams.Add("sync=false");

        queryParams.Add("strictIdempotency=true");

        if (queryParams.Count > 0)
            path += "?" + string.Join("&", queryParams);

        return path;
    }

    private static object CreateRequestBody(SubProcessBinding binding)
    {
        return new
        {
            id = binding.InstanceId,
            key = binding.Key,
            tags = binding.Tags,
            attributes = binding.Body,
            callback = binding.Callback,
            extraProperties = binding.ExtraProperties
        };
    }

    private HttpRequestMessage PrepareDaprRequest(string? taskKey, SubProcessBinding binding)
    {
        using (InvokerActivityHelper.StartPrepareActivity(TaskType, taskKey ?? string.Empty))
        {
            var appId = binding.DaprAppId ?? _orchestrationAppId;
            return CreateDaprRequest(binding, appId);
        }
    }

    private (HttpClient Client, HttpRequestMessage Request) PrepareHttpRequest(string? taskKey, SubProcessBinding binding)
    {
        using (InvokerActivityHelper.StartPrepareActivity(TaskType, taskKey ?? string.Empty))
        {
            var httpClient = CreateHttpClient(binding, taskKey);
            var request = CreateHttpRequest(binding);
            return (httpClient, request);
        }
    }

    private HttpRequestMessage CreateDaprRequest(SubProcessBinding binding, string appId)
    {
        var path = BuildPath(binding);
        var requestBody = CreateRequestBody(binding);

        var request = DaprServiceInvocationClient.CreateRequest(
            HttpMethod.Post,
            appId,
            path);

        request.Content = new StringContent(
            JsonSerializer.Serialize(requestBody),
            Encoding.UTF8,
            "application/json");

        AddHeaders(request, binding.Headers);
        InvokerHelpers.ApplyRequestId(request);
        // Blank credential markers are removed before the request leaves. See HttpTaskInvocation.ResolveInstanceCallCredential.
        InvokerHelpers.DropBlankCredentialHeaders(request);
        // Last, so a mapping header cannot replace the runtime-caller token (vnext#1265).
        _runtimeCallerSigner.Stamp(request, RuntimeCallTarget.SubStart(binding.Domain, binding.Workflow),
            RuntimeCallerClasses.SubProcess);
        return request;
    }

    private HttpRequestMessage CreateHttpRequest(SubProcessBinding binding)
    {
        var path = BuildPath(binding);

        if (string.IsNullOrEmpty(binding.BaseUrl))
            throw new InvalidOperationException("BaseUrl is required for HTTP execution");

        var baseUrl = binding.BaseUrl.TrimEnd('/') + "/";
        var requestUri = new Uri(new Uri(baseUrl), path.TrimStart('/'));
        var requestBody = CreateRequestBody(binding);

        var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(requestBody),
                Encoding.UTF8,
                "application/json")
        };

        AddHeaders(request, binding.Headers);
        InvokerHelpers.ApplyRequestId(request);
        // Blank credential markers are removed before the request leaves. See HttpTaskInvocation.ResolveInstanceCallCredential.
        InvokerHelpers.DropBlankCredentialHeaders(request);
        // Last, so a mapping header cannot replace the runtime-caller token (vnext#1265).
        _runtimeCallerSigner.Stamp(request, RuntimeCallTarget.SubStart(binding.Domain, binding.Workflow),
            RuntimeCallerClasses.SubProcess);
        return request;
    }

    private static void AddHeaders(HttpRequestMessage request, string? headersJson)
    {
        if (string.IsNullOrEmpty(headersJson))
            return;

        var headers = JsonSerializer.Deserialize<Dictionary<string, string>>(headersJson);
        if (headers != null)
        {
            foreach (var header in headers.Where(h => h.Value != null))
            {
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }
    }

    private Dictionary<string, object> CreateMetadata(
        SubProcessBinding binding,
        bool cancelled = false,
        string? reasonPhrase = null,
        string? exceptionType = null)
    {
        var metadata = new Dictionary<string, object>
        {
            ["Domain"] = binding.Domain,
            ["Workflow"] = binding.Workflow,
            ["SubProcessInstanceId"] = binding.InstanceId.ToString(),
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

    private HttpClient CreateHttpClient(SubProcessBinding binding, string? taskKey)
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
