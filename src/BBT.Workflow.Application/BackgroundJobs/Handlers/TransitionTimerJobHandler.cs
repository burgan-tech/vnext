using BBT.Workflow.Runtime;
using System.Diagnostics;
using BBT.Aether.BackgroundJob;
using BBT.Aether.MultiSchema;
using BBT.Workflow.BackgroundJobs.Payloads;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.Services;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using BBT.Workflow.Shared;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.BackgroundJobs.Handlers;

/// <summary>
/// Handles transition timer background jobs that are triggered after a configured time delay.
/// This handler is responsible for processing scheduled transition events for workflow instances.
/// </summary>
public sealed class TransitionTimerJobHandler(
    IWorkflowExecutionService workflowExecutionService,
    IInstanceJobRepository jobRepository,
    ICurrentSchema currentSchema,
    ILogger<TransitionTimerJobHandler> logger) : IBackgroundJobHandler<TransitionTimerPayload>
{
    public const string HandlerName = "flow.transition.schedule";

    public async Task HandleAsync(TransitionTimerPayload args, CancellationToken cancellationToken)
    {
        // Serve the job as the domain that scheduled it (multi-domain hosting).
        using var domainScope = DomainScope.Begin(args.Domain);
        // Restore trace context from the original request for distributed tracing correlation
        using var activity =
            BackgroundJobActivityHelper.StartDeferredActivity("TransitionTimerJob.Execute", args);
        // A timer firing opens its OWN activation episode (this trace is deliberately separate from
        // the request that armed it): the client's question here is "fire → Active".
        using var episode = WorkflowTraceLane.UseEpisode(TelemetryConstants.ActivationTriggers.Scheduled, args.TransitionKey);
        // This job's own row stays active until the finally below closes it; a completion reached from
        // here must not count it as a job left to cancel (TerminalCleanupDecider).
        using var runningJob = RunningJobScope.Set(args.JobName);
        using (currentSchema.Change(args.FlowName))
        {
            using (logger.BeginScope(new Dictionary<string, object>
                   {
                       [TelemetryConstants.TagNames.InstanceId] = args.InstanceId,
                       [TelemetryConstants.TagNames.Flow] = args.FlowName,
                       [TelemetryConstants.TagNames.FlowVersion] = args.Version,
                       [TelemetryConstants.TagNames.Domain] = args.Domain,
                       [TelemetryConstants.TagNames.TransitionKey] = args.TransitionKey,
                       [TelemetryConstants.TagNames.JobName] = args.JobName
                   }))
                try
                {
                    BackgroundJobActivityHelper.EnrichActivity(activity, args);
                    BackgroundJobActivityHelper.EnrichActivityWithTransition(activity, args.TransitionKey);

                    var input = new TransitionInput(args.Domain, args.FlowName)
                    {
                        Sync = true
                    };
                    // Convert TransitionInput to WorkflowExecutionContext
                    var executionContext = input.ToExecutionContext(
                        args.InstanceId.ToString(),
                        args.Version,
                        args.TransitionKey);

                    // Override trigger type to Scheduled for timer-based transitions
                    executionContext.TriggerType = TriggerType.Scheduled;
                    executionContext.Actor = ExecutionActor.System;
                    executionContext.CallerMode = ExecMode.Async;
                    executionContext.IsReentry = true; // Timer transitions are re-entry executions
                    var result = await workflowExecutionService.ExecuteTransitionAsync(
                        executionContext,
                        cancellationToken
                    );

                    if (result.IsSuccess)
                    {
                        activity.SetOkUnlessError();
                        logger.JobCompleted(args.JobName, args.TransitionKey, args.InstanceId);
                    }
                    else
                    {
                        // Was discarded: a timer whose transition failed closed its span Ok.
                        activity.SetResultError(result.Error.Code, result.Error.Message);
                        logger.JobFailed(args.JobName, args.InstanceId, result.Error.Message ?? "Unknown error");
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    activity?.SetStatus(ActivityStatusCode.Error, "Job cancelled");
                    logger.JobCancelled(args.JobName, args.TransitionKey, args.InstanceId);
                }
                catch (Exception e)
                {
                    activity.SetError(e);
                    logger.JobFailed(e, args.JobName, args.InstanceId);
                }
                finally
                {
                    await jobRepository.MarkAsProcessedAsync(args.InstanceId, args.JobName, CancellationToken.None);
                }
        }
    }
}
