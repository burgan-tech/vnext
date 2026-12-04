using Microsoft.Extensions.DependencyInjection.Extensions;
using BBT.Workflow.Definitions.Policies;
using BBT.Workflow.Definitions.Specifications;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.Admission;
using BBT.Workflow.Execution.Cancellation;
using BBT.Workflow.Execution.Continuations;
using BBT.Workflow.Execution.ErrorHandling;
using BBT.Workflow.Execution.LongPoll;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.Pipeline.Steps;
using BBT.Workflow.Execution.PostCommit;
using BBT.Workflow.Execution.PostCommit.Handlers;
using BBT.Workflow.Execution.PostCommit.Relay;
using BBT.Workflow.Execution.Services;
using BBT.Workflow.Execution.Strategies;
using BBT.Workflow.Execution.Transitions.Factory;
using BBT.Workflow.Execution.Transitions.Services;
using BBT.Workflow.Execution.Validation;
using BBT.Workflow.Instances.Events;
using BBT.Workflow.SubFlow;

namespace Microsoft.Extensions.DependencyInjection;

public static class PipelineServiceCollectionExtensions
{
    /// <summary>
    /// Adds the new transition pipeline architecture services to the dependency injection container.
    /// </summary>
    /// <param name="services">The service collection to configure.</param>
    /// <returns>The service collection for method chaining.</returns>
    public static IServiceCollection AddPipelineServices(this IServiceCollection services)
    {
        // Core execution service (facade + core executor)
        services.AddScoped<IWorkflowExecutionService, WorkflowExecutionService>();
        services.AddScoped<IWorkflowExecutionCore>(sp => 
            (IWorkflowExecutionCore)sp.GetRequiredService<IWorkflowExecutionService>());
        
        // Transition Runner (owns chaining with isolated scope + UoW per hop)
        services.AddScoped<ITransitionRunner, TransitionRunner>();

        // Run token for HTTP-entered runs (vnext#1258): a client disconnect must not cancel committed
        // work; only host shutdown or the TransitionJobTimeoutSeconds budget can.
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IRunCancellation, RunCancellation>();

        // Post-commit COMMAND relay (Outbox + PostCommitRelay mode). The registration below IS the
        // per-event opt-in — the dispatcher resolves by the event's runtime type and needs no edit
        // when an event is added or removed. Deleting one line is that event's kill switch.
        services.AddScoped<IPostCommitRelayDispatcher, PostCommitRelayDispatcher>();
        services.AddScoped<IPostCommitEventRelay<InstanceSubCompletedEvent>, InstanceSubCompletedRelay>();
        services.AddScoped<IPostCommitEventRelay<InstanceSubFaultedEvent>, InstanceSubFaultedRelay>();
        services.AddScoped<IPostCommitEventRelay<InstanceSubCanceledEvent>, InstanceSubCanceledRelay>();
        services.AddScoped<IPostCommitEventRelay<InstanceSubStateChangedEvent>, InstanceSubStateChangedRelay>();

        // Execution Strategies
        services.AddScoped<IExecutionStrategyFactory, ExecutionStrategyFactory>();
        services.AddScoped<ITransitionStrategy, SyncTransitionStrategy>();
        services.AddScoped<ITransitionStrategy, AsyncTransitionStrategy>();
        
        // Context Factory
        services.AddScoped<ITransitionContextFactory, TransitionContextFactory>();

        // Transition Data Mapping Service
        services.AddScoped<ITransitionDataMapper, TransitionDataMapper>();

        // Validation Services
        services.AddScoped<ITransitionValidationService, TransitionValidationService>();

        // vnext#1233: JSON Patch input of updateData — read at validation, prepared again at the apply when the
        // hop re-enters from its job.
        services.AddScoped<IJsonPatchInputGate, JsonPatchInputGate>();

        // Busy-as-mutex admission gate: Busy pre-check + short-lock reserve
        services.AddScoped<ITransitionAdmissionService, TransitionAdmissionService>();

        services.AddSingleton<IPipelineProfileResolver, PipelineProfileResolver>();

        // State Machine Validation - Specification Pattern
        services.AddScoped<ITransitionSpecification, ResumeModeSpecification>();
        services.AddScoped<ITransitionSpecification, SubFlowBypassSpecification>();
        services.AddScoped<ITransitionSpecification, SharedTransitionTargetSelfWhenInSubFlowSpecification>();
        services.AddScoped<ITransitionSpecification, WellKnownTransitionSpecification>();
        services.AddScoped<ITransitionSpecification, ActorAuthorizationSpecification>();
        services.AddScoped<ITransitionSpecification, StateTransitionListSpecification>();
        services.AddScoped<ITransitionSpecification, SharedTransitionAvailabilitySpecification>();
        services.AddScoped<ITransitionSpecification, StartTransitionSpecification>();
        
        services.AddScoped<CompositeTransitionSpecification>();
        services.AddScoped<TransitionExecutionPolicy>();

        // Evaluation Services
        services.AddScoped<IAutoConditionEvaluator, AutoConditionEvaluator>();

        // Pipeline Steps (registered in execution order)
        services.AddScoped<ITransitionStep, HandleCancelPreflightStep>();
        services.AddScoped<ITransitionStep, ForwardToActiveSubflowStep>();
        services.AddScoped<ITransitionStep, SetBusyStep>();
        services.AddScoped<ITransitionStep, CreateTransitionRecordStep>();
        services.AddScoped<ITransitionStep, HandleUpdateDataDataOnlyStep>();
        services.AddScoped<ITransitionStep, ResourceLockStep>();
        services.AddScoped<ITransitionStep, RunOnExecuteTasksStep>();
        services.AddScoped<ITransitionStep, ApplyTimeoutStateStep>();
        services.AddScoped<ITransitionStep, CancelScheduledJobsStep>();
        services.AddScoped<ITransitionStep, RunOnExitTasksStep>();
        services.AddScoped<ITransitionStep, ChangeStateStep>();
        services.AddScoped<ITransitionStep, RunOnEntryTasksStep>();
        // AI agent states (issue #1105). The runtime and the MCP transport default to "unavailable";
        // the orchestration host replaces them through AddAgentsModule (modules/BBT.Workflow.Modules.Agents).
        services.AddOptions<BBT.Workflow.Agents.AiAgentOptions>()
            .BindConfiguration(BBT.Workflow.Agents.AiAgentOptions.Section)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<
            Microsoft.Extensions.Options.IValidateOptions<BBT.Workflow.Agents.AiAgentOptions>,
            BBT.Workflow.Agents.AiAgentOptionsValidator>());
        services.TryAddSingleton<BBT.Workflow.Agents.IAgentRuntime, BBT.Workflow.Agents.UnavailableAgentRuntime>();
        services.TryAddSingleton<BBT.Workflow.Agents.AgentRunLimiter>();
        services.TryAddScoped<BBT.Workflow.Agents.Tools.AgentToolCatalog>();
        services.TryAddScoped<BBT.Workflow.Agents.AgentStateRunner>();
        services.TryAddScoped<BBT.Workflow.Agents.IAgentRunQueryAppService, BBT.Workflow.Agents.AgentRunQueryAppService>();
        services.TryAddScoped<BBT.Workflow.Agents.IAgentDryRunAppService, BBT.Workflow.Agents.AgentDryRunAppService>();
        services.AddScoped<ITransitionStep, RunAgentStep>();
        services.AddScoped<ITransitionStep, HandleSubFlowStep>();
        services.AddScoped<ITransitionStep, HandleLongPollTerminationStep>();
        services.AddScoped<ITransitionStep, ClearBusyOnResumeStep>();
        services.AddScoped<BBT.Workflow.Execution.Evaluation.ICallerScopedTimerEvaluator, BBT.Workflow.Execution.Evaluation.CallerScopedTimerEvaluator>();
        services.AddScoped<ITransitionStep, ScheduleTransitionsStep>();
        services.AddScoped<ITransitionStep, RunAutomaticTransitionsStep>();
        services.AddScoped<ITransitionStep, HandleFinishStep>();
        services.AddScoped<ITransitionStep, VersionRegistryInvalidationStep>();
        services.AddScoped<ITransitionStep, FinalizeTransitionStep>();
        services.AddScoped<ITransitionStep, ResolveAvailableStep>();

        // Auto-chain runs inline; the enqueue gateway remains for async entry requests.
        services.AddScoped<ITransitionEnqueueGateway, TransitionEnqueueGateway>();
        services.AddScoped<IContinuationStrategy, InlineContinuationStrategy>();
        services.AddScoped<ContinuationDispatcher>();

        // Pipeline
        services.AddScoped<TransitionExecutor>();
        services.AddScoped<TransitionPipeline>();
        // x-storage swap at sync and async transition admission (spec §3).
        services.AddScoped<BBT.Workflow.Files.IFileAdmission, BBT.Workflow.Files.FileAdmission>();

        // Error Boundary Services (used by TaskCoordinator for task-level error handling)
        services.AddScoped<IErrorNormalizer, ErrorNormalizer>();
        
        // Post-Commit Execution (runner coordinates jobs after the lock/UoW barrier)
        services.AddScoped<IPostCommitExecutor, PostCommitExecutor>();
        services.AddScoped<IPostCommitTransitionCoordinator, PostCommitTransitionCoordinator>();
        services.AddScoped<IPostCommitParentMutationService, PostCommitParentMutationService>();
        services.AddScoped<IPostCommitHandler<StartSubflowJob>, StartSubflowJobHandler>();
        services.AddScoped<IPostCommitHandler<ForwardToSubflowJob>, ForwardToSubflowJobHandler>();
        services.AddScoped<IPostCommitHandler<InvalidateVersionPolicyJob>, InvalidateVersionPolicyJobHandler>();
        services.AddSingleton<IPostCommitFailurePolicy, DefaultPostCommitFailurePolicy>();

        // Long-poll termination resume (acknowledge endpoint + fallback timeout job)
        services.AddScoped<ILongPollAckResumeService, LongPollAckResumeService>();
        services.AddScoped<ILongPollInteractionGate, LongPollInteractionGate>();

        return services;
    }
}
