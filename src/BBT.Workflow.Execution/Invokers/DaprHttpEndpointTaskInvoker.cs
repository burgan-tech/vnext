using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BBT.Workflow.Execution.Bindings;
using BBT.Workflow.Execution.Metrics;
using BBT.Workflow.Execution.Services;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Execution.Invokers;

/// <summary>
/// Pure Dapr HTTP endpoint task invoker - stateless execution with strongly-typed binding.
/// Receives prepared EndpointName, Path, Method and Body.
/// </summary>
public sealed class DaprHttpEndpointTaskInvoker(
    DaprServiceInvocationClient daprInvocation,
    ILogger<DaprHttpEndpointTaskInvoker> logger,
    ITaskMetrics? metrics = null)
    : ITaskInvoker<DaprHttpEndpointBinding>
{
    private readonly ITaskMetrics _metrics = metrics ?? NullTaskMetrics.Instance;

    /// <inheritdoc />
    public string TaskType => TaskTypes.DaprHttpEndpoint;

    /// <inheritdoc />
    public Type BindingType => typeof(DaprHttpEndpointBinding);

    /// <inheritdoc />
    public async Task<TaskInvocationResult> InvokeAsync(
        TaskDescriptor<DaprHttpEndpointBinding> descriptor,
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
        var typedBinding = binding.Deserialize<DaprHttpEndpointBinding>()
            ?? throw new InvalidOperationException("Failed to deserialize DaprHttpEndpointBinding");
        
        return await ExecuteAsync(taskKey, typedBinding, cancellationToken);
    }

    private async Task<TaskInvocationResult> ExecuteAsync(
        string? taskKey,
        DaprHttpEndpointBinding binding,
        CancellationToken cancellationToken)
    {
        var startTimestamp = Stopwatch.GetTimestamp();
        var prepareActivity = InvokerActivityHelper.StartPrepareActivity(TaskType, taskKey ?? string.Empty);

        try
        {
            var request = DaprServiceInvocationClient.CreateRequest(
                new HttpMethod(binding.Method),
                binding.EndpointName,
                binding.Path);

            // Add body for non-GET requests
            if (request.Method != HttpMethod.Get && !string.IsNullOrEmpty(binding.Body))
            {
                request.Content = new StringContent(binding.Body, Encoding.UTF8, "application/json");
            }

            InvokerHelpers.AddBindingHeaders(request, binding.Headers);
            InvokerHelpers.ApplyTrustedCorrelationHeaders(request);

            // SendAsync performs no status validation: every 2xx/4xx/5xx comes back as a response, so
            // status codes reach output mapping (parity with the obsolete InvokeMethodWithResponseAsync)
            prepareActivity?.Dispose();
            using var response = await daprInvocation.SendAsync(request, cancellationToken);

            var responseHeaders = InvokerHelpers.MergeHeaders(response.Headers, response.Content.Headers);

            var content = await response.Content.ReadAsStringAsync(cancellationToken);
            var responseData = InvokerHelpers.TryParseJson(content);
            
            var metadata = new Dictionary<string, object>
            {
                ["EndpointName"] = binding.EndpointName,
                ["Path"] = binding.Path,
                ["Method"] = binding.Method,
                ["ReasonPhrase"] = response.ReasonPhrase ?? string.Empty
            };

            // Record metrics based on success/failure
            _metrics.RecordDaprServiceInvocation(
                binding.EndpointName,
                TaskInvocationWithholding.Url(binding.Path),
                response.IsSuccessStatusCode ? "success" : "failure");

            // Always return result with full response details - let output mapping handle error scenarios
            // All HTTP responses (2xx, 4xx, 5xx) include headers, body, and parsed data
            return response.IsSuccessStatusCode
                ? TaskInvocationResult.Success(
                    data: responseData,
                    body: content,
                    statusCode: (int)response.StatusCode,
                    executionDurationMs: (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                    taskType: TaskType,
                    headers: responseHeaders,
                    metadata: metadata)
                : TaskInvocationResult.Failure(
                    error: $"HTTP {(int)response.StatusCode}: {response.ReasonPhrase}",
                    statusCode: (int)response.StatusCode,
                    body: content,
                    executionDurationMs: (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                    taskType: TaskType,
                    headers: responseHeaders,
                    data: responseData,
                    metadata: metadata);
        }
        catch (TaskCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            prepareActivity?.Dispose();
            _metrics.RecordDaprServiceInvocation(binding.EndpointName, TaskInvocationWithholding.Url(binding.Path), "cancelled");
            logger.LogWarning("Dapr HTTP endpoint invocation was cancelled: {EndpointName}/{Path}",
                binding.EndpointName, TaskInvocationWithholding.Url(binding.Path));

            return TaskInvocationResult.Failure(
                error: "Dapr HTTP endpoint invocation was cancelled",
                executionDurationMs: (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                taskType: TaskType,
                metadata: new Dictionary<string, object>
                {
                    ["EndpointName"] = binding.EndpointName,
                    ["Path"] = binding.Path,
                    ["Cancelled"] = true,
                    ["ExceptionType"] = ex.GetType().Name
                });
        }
        catch (Exception ex)
        {
            prepareActivity?.Dispose();
            _metrics.RecordDaprServiceInvocation(binding.EndpointName, TaskInvocationWithholding.Url(binding.Path), "failure");
            logger.LogError(TaskInvocationWithholding.Exception(ex), "Dapr HTTP endpoint invocation failed: {EndpointName}/{Path}",
                binding.EndpointName, TaskInvocationWithholding.Url(binding.Path));

            return TaskInvocationResult.Failure(
                error: TaskInvocationWithholding.Text(ex.Message),
                executionDurationMs: (long)Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds,
                taskType: TaskType,
                metadata: new Dictionary<string, object>
                {
                    ["EndpointName"] = binding.EndpointName,
                    ["Path"] = binding.Path,
                    ["ExceptionType"] = ex.GetType().Name,
                    ["StackTrace"] = ex.StackTrace ?? string.Empty
                });
        }
    }
}
