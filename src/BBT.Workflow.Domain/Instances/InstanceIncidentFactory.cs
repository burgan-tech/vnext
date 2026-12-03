using System.Diagnostics;
using BBT.Workflow.Execution;

namespace BBT.Workflow.Instances;

/// <summary>
/// Factory methods for creating <see cref="InstanceIncident"/> from pipeline error context.
/// Placed in the Domain layer so both Application pipeline steps and the Instance aggregate
/// can reference it without circular dependencies.
/// </summary>
public static class InstanceIncidentFactory
{
    /// <summary>
    /// Creates an incident from structured error information available during pipeline execution.
    /// </summary>
    /// <param name="state">State where the error occurred.</param>
    /// <param name="transition">Transition that was executing.</param>
    /// <param name="taskKey">Failed task key (null for pipeline-level errors).</param>
    /// <param name="message">Error message.</param>
    /// <param name="errorCode">Normalized error code.</param>
    /// <param name="errorLayer">Error layer name (Transport/Task/Pipeline).</param>
    /// <param name="statusCode">HTTP status code if applicable.</param>
    /// <param name="stackTrace">Exception stack trace if available.</param>
    /// <param name="boundaryAction">Error boundary action taken.</param>
    /// <param name="boundaryLevel">Error boundary level that matched.</param>
    /// <param name="retryCount">Number of retry attempts.</param>
    /// <param name="traceId">Optional OpenTelemetry trace ID override. Defaults to <see cref="Activity.Current"/>.</param>
    public static InstanceIncident Create(
        string state,
        string transition,
        string? taskKey,
        string message,
        string errorCode,
        string errorLayer,
        int? statusCode = null,
        string? stackTrace = null,
        string? boundaryAction = null,
        string? boundaryLevel = null,
        int retryCount = 0,
        string? traceId = null)
    {
        return new InstanceIncident(Guid.NewGuid())
        {
            CreatedAt = DateTime.UtcNow,
            State = state,
            Transition = transition,
            Task = taskKey,
            // transientInput (vnext#1237): inside a hop that admitted transient values the free text is withheld — the
            // message entirely, the stack trace down to its exception types and frames. Code, layer, status and task stay.
            Message = TruncateMessage(TransientInputDiagnostics.Text(message)),
            ErrorCode = errorCode,
            ErrorLayer = errorLayer,
            StatusCode = statusCode,
            StackTrace = TruncateStackTrace(TransientInputDiagnostics.StackTrace(stackTrace)),
            BoundaryAction = boundaryAction,
            BoundaryLevel = boundaryLevel,
            RetryCount = retryCount,
            TraceId = traceId ?? Activity.Current?.TraceId.ToString()
        };
    }

    private const int MaxMessageLength = InstanceIncidentConstants.MaxMessageLength;
    private const int MaxStackTraceLength = InstanceIncidentConstants.MaxStackTraceLength;

    private static string TruncateMessage(string? message)
        => message?.Length > MaxMessageLength ? message[..MaxMessageLength] : message ?? string.Empty;

    private static string? TruncateStackTrace(string? stackTrace)
        => stackTrace?.Length > MaxStackTraceLength ? stackTrace[..MaxStackTraceLength] : stackTrace;
}
