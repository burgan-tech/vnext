using BBT.Workflow.Execution.Evaluation;
using System.Diagnostics;
using BBT.Aether.BackgroundJob;
using BBT.Aether.Guids;
using BBT.Aether.Results;
using BBT.Workflow.BackgroundJobs.Handlers;
using BBT.Workflow.BackgroundJobs.Payloads;
using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.Timer;
using BBT.Workflow.Instances;
using BBT.Workflow.Scripting;
using BBT.Workflow.Logging;
using BBT.Workflow.Runtime;
using BBT.Workflow.Tasks.Coordinator;
using Dapr.Jobs.Models;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Execution.Pipeline.Steps;

/// <summary>
/// Pipeline step that schedules future transitions based on timers.
/// Enqueues scheduled transitions for later execution.
/// Uses Result pattern for exception-free error handling.
/// Runs after RunAutomaticTransitionsStep; when an auto winner was selected
/// (Directives.NextTransition set) it arms nothing.
/// </summary>
public sealed class ScheduleTransitionsStep(
    IBackgroundJobService backgroundJobService,
    ICallerScopedTimerEvaluator timerEvaluator,
    IScriptContextFactory scriptContextFactory,
    IInstanceJobRepository jobRepository,
    IGuidGenerator guidGenerator,
    IInstanceRepository instanceRepository,
    ILogger<ScheduleTransitionsStep> logger,
    IRuntimeInfoProvider runtimeInfoProvider) : ITransitionStep
{
    /// <inheritdoc />
    public int Order => LifecycleOrder.Schedule;

    /// <inheritdoc />
    public async Task<Result<StepOutcome>> ExecuteAsync(TransitionExecutionContext context,
        CancellationToken cancellationToken)
    {
        // Skip if no scheduled transitions. Runs before the NextTransition guard below so a
        // state with nothing to arm never logs the chained-next skip — there would be nothing
        // scheduled either way, and the log would be misleading noise on every auto-win hop
        // into a state with zero scheduled transitions.
        if (!HasScheduledTransitions(context))
        {
            return Result<StepOutcome>.Ok(StepOutcome.ContinueNoWork());
        }

        // The Auto step (LifecycleOrder.Auto, runs just before this step) may have selected
        // a winner: the instance is leaving this state immediately, so arming its timers
        // would be pure churn — the chained hop's CancelScheduledJobsStep would tear them
        // down right away. Skip arming entirely. (updateData never reaches here: its +Self
        // profile excludes Schedule by name.)
        if (context.Directives.NextTransition is { } chainedNext)
        {
            logger.ScheduledTransitionsSkippedForChainedNext(
                context.Target?.Key ?? context.Current.Key, context.InstanceId, chainedNext.TransitionKey);
            return Result<StepOutcome>.Ok(StepOutcome.ContinueNoWork());
        }

        // ONE context build for the whole step: the build materializes the instance snapshot and
        // latest data, which used to be paid once PER scheduled transition. Each timer evaluation
        // gets a cheap copy-on-write branch retargeted to its own transition instead.
        var scheduledTransitions = context.Target!.ScheduledTransitions.ToList();
        var baseScriptContext = await BuildScriptContextAsync(context, scheduledTransitions[0], cancellationToken);

        // Process each scheduled transition
        foreach (var scheduledTransition in scheduledTransitions)
        {
            var result = await ScheduleTransitionAsync(
                context, baseScriptContext, scheduledTransition, cancellationToken);
            if (!result.IsSuccess)
            {
                return Result<StepOutcome>.Fail(result.Error);
            }
        }

        return Result<StepOutcome>.Ok(StepOutcome.Continue());
    }

    /// <summary>
    /// Checks if context has scheduled transitions.
    /// </summary>
    private static bool HasScheduledTransitions(TransitionExecutionContext context)
        => context.Target?.ScheduledTransitions != null && context.Target.ScheduledTransitions.Any();

    /// <summary>
    /// Schedules a single transition for future execution using Railway chain.
    /// </summary>
    private async Task<Result> ScheduleTransitionAsync(
        TransitionExecutionContext context,
        ScriptContext baseScriptContext,
        Transition scheduledTransition,
        CancellationToken cancellationToken)
    {
        // Validate timer exists
        if (scheduledTransition.Timer == null)
        {
            logger.TransitionTimerSkipped(scheduledTransition.Key);
            return Result.Ok(); // Skip, not an error
        }

        // Railway chain: Branch context -> Evaluate timer -> Build payload -> Stage row + defer enqueue.
        // The branch is a copy-on-write view of the step's single build, retargeted so the timer
        // script sees ITS transition — not a fresh (expensive) context per timer.
        return await Result.Ok(baseScriptContext.CreateBranchFor(scheduledTransition))
            .BindAsync(scriptContext => timerEvaluator.EvaluateAsync(context, scheduledTransition, scriptContext, cancellationToken))
            .Map(timerSchedule => BuildSchedulingInfo(context, scheduledTransition, timerSchedule))
            .ThenAsync(info => StageAsync(info, cancellationToken));
    }

    /// <summary>
    /// Builds script context for timer evaluation.
    /// </summary>
    private async Task<ScriptContext> BuildScriptContextAsync(
        TransitionExecutionContext context,
        Transition scheduledTransition,
        CancellationToken cancellationToken)
    {
        return await scriptContextFactory
            .NewBuilder(instanceRepository)
            .WithWorkflow(context.Workflow)
            .WithInstance(context.Instance)
            .WithRuntime(runtimeInfoProvider)
            .WithTransition(scheduledTransition)
            .WithHeaders(context.Headers.ToDictionary(kvp => kvp.Key, kvp => kvp.Value))
            .WithRouteValues(context.RouteValues.ToDictionary(kvp => kvp.Key, kvp => kvp.Value))
            .BuildAsync(cancellationToken)
            // A timer armed by this hop reads this hop's `input` (the hop that fires it later has none).
            .WithHopInputAsync(context.HopInput);
    }

    /// <summary>
    /// Builds scheduling info from context and timer schedule.
    /// </summary>
    private TransitionSchedulingInfo BuildSchedulingInfo(
        TransitionExecutionContext context,
        Transition scheduledTransition,
        TimerSchedule timerSchedule)
    {
        // Scope by the owning state (the state just entered, whose timer this is). The state is
        // matched from the structured InstanceJob columns when CancelScheduledJobsStep later cancels
        // it, so the source-state key lines up. The invocation segment additionally makes the name
        // unique per arming: re-entering the same state re-arms the same timer, and a scheduler
        // entry is deleted BY NAME once the previous one-shot fires — a shared name would let the
        // firing timer delete the freshly armed one. It is a uniquifier only; nothing looks it up.
        var jobName = JobName.ForScheduledTransition(
            context.InstanceId, context.Target!.Key, scheduledTransition.Key, Guid.NewGuid(),
            runtimeInfoProvider.JobDomain(context.Domain));
        var activity = Activity.Current;

        var payload = new TransitionTimerPayload
        {
            JobName = jobName.Value,
            Domain = context.Domain,
            FlowName = context.WorkflowKey,
            Version = context.Workflow.Version,
            TransitionKey = scheduledTransition.Key,
            InstanceId = context.InstanceId,
            TraceParent = activity?.Id,
            TraceState = activity?.TraceStateString
        };

        var metadata = new Dictionary<string, object>
        {
            ["domain"] = context.Domain,
            ["flowName"] = context.WorkflowKey,
            ["instanceId"] = context.InstanceId.ToString()
        };

        // One instant feeds both the scheduler arming and the persisted ExecuteAt: the state
        // function exposes the row's ExecuteAt as the transition's execution time, so it must be
        // exactly what the scheduler was armed with, not a second clock read.
        var executeAt = timerSchedule.ResolveExecuteAt(DateTimeOffset.UtcNow);

        return new TransitionSchedulingInfo(
            context,
            jobName,
            payload,
            DaprJobSchedule.FromDateTime(executeAt).ExpressionValue,
            metadata,
            executeAt);
    }

    /// <summary>
    /// Stages the timer's tracking row on the hop's change set and defers its scheduler enqueue until the hop's
    /// flush has committed (<see cref="PipelineDirectives.DeferJobArmUntilFlushed"/>). A discarded hop thus leaves
    /// neither the row nor a scheduler job; the job id is chosen here so both carry the same one.
    /// </summary>
    private async Task<Result> StageAsync(
        TransitionSchedulingInfo info,
        CancellationToken cancellationToken)
    {
        var jobId = guidGenerator.Create();

        await jobRepository.InsertAsync(
            InstanceJob.Create(
                jobId,
                info.JobName,
                jobId,
                info.Context.Domain,
                info.Context.WorkflowKey,
                info.Context.InstanceId,
                info.ExecuteAt),
            false,
            cancellationToken);

        info.Context.Directives.DeferJobArmUntilFlushed(ct => backgroundJobService.EnqueueAsync(
            TransitionTimerJobHandler.HandlerName,
            info.JobName.Value,
            info.Payload,
            info.ScheduleExpression,
            metadata: info.Metadata,
            directly: true,
            jobId: jobId,
            cancellationToken: ct));

        return Result.Ok();
    }

    /// <summary>
    /// Encapsulates transition scheduling information.
    /// </summary>
    private sealed record TransitionSchedulingInfo(
        TransitionExecutionContext Context,
        JobName JobName,
        TransitionTimerPayload Payload,
        string ScheduleExpression,
        Dictionary<string, object> Metadata,
        DateTimeOffset ExecuteAt);
}
