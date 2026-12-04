using BBT.Workflow.Application.Resilience;
using BBT.Workflow.Caching;
using BBT.Workflow.Components;
using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.CastHandlers;
using BBT.Workflow.Definitions.Validators;
using BBT.Workflow.Instances;
using BBT.Workflow.Instances.Caching;
using BBT.Workflow.Instances.HumanTask;
using BBT.Workflow.Instances.Related;
using BBT.Workflow.RepresentationEtag;
using BBT.Workflow.Resilience;
using BBT.Workflow.Runtime;
using BBT.Workflow.Scripting.Sandbox;
using BBT.Workflow.Extentions;
using BBT.Workflow.SubFlow;
using BBT.Workflow.Authorization;
using BBT.Workflow.Authorization.RowSecurity;
using BBT.Workflow.BackgroundJobs;
using BBT.Workflow.Events;
using BBT.Workflow.Schedule;
using BBT.Workflow.Functions;
using BBT.Workflow.Functions.Contracts;
using Microsoft.Extensions.Options;
using BBT.Workflow.Functions.Validation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using BBT.Workflow.Files;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for setting up application services in an <see cref="IServiceCollection" />.
/// </summary>
public static class WorkflowApplicationModuleServiceCollectionExtensions
{
    /// <summary>
    /// Adds the full application module: pipeline, app services, cache, task handlers, cast handlers, and validators.
    /// Used by hosts that run the workflow execution pipeline (Orchestration, Inbox, Outbox).
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection" /> to add services to.</param>
    /// <returns>The <see cref="IServiceCollection" /> so that additional calls can be chained.</returns>
    public static IServiceCollection AddApplicationModule(this IServiceCollection services)
    {
        services.AddAetherApplication();

        services.AddPipelineServices();
        services.AddApplicationServices();
        services.AddApplicationCacheModule();
        services.AddTaskHandlers();
        services.AddComponentCacheHandlers();
        services.AddComponentValidators();

        return services;
    }

    /// <summary>
    /// Adds only the component cache infrastructure (cache store, cache backends, domain cache context)
    /// and component cast handlers/validators -- without the transition pipeline or app services.
    /// Use this for read-only hosts (e.g. Monitor) that need <see cref="IComponentCacheStore"/>
    /// but do not execute workflow transitions.
    /// </summary>
    public static IServiceCollection AddApplicationCacheModule(this IServiceCollection services)
    {
        services.AddCacheServices();
        services.AddComponentCacheHandlers();
        services.AddComponentValidators();
        return services;
    }

    /// <summary>
    /// Configures core application services (app services, instance services, runtime services).
    /// </summary>
    private static void AddApplicationServices(this IServiceCollection services)
    {
           services.AddOptions<InstanceFilteringOptions>()
            .BindConfiguration(InstanceFilteringOptions.SectionName);
        // Bounds for the human-task fan-out. Separate from any cache options: these apply whether
        // or not a cache is enabled, and an unbounded query there is unbounded end to end.
        // Validated at startup, not at first use. Every bound here is a positive-integer loop or
        // semaphore bound: FlowsPerScanStatement is the batching loop's stride and a configured 0
        // would spin forever, MaxConcurrentDescents sizes a semaphore that 0 would deadlock, and
        // FanoutParallelism reaches Parallel.ForEachAsync, which treats a negative as UNBOUNDED.
        // Each of those is a hang or a connection storm discovered in production; a boot failure is
        // the only acceptable way for a bad value to surface.
        services.AddOptions<HumanTaskFunctionOptions>()
            .BindConfiguration(HumanTaskFunctionOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddScoped<IHumanTaskLeafResolver, HumanTaskLeafResolver>();
        // Singleton on purpose: a per-request ceiling caps nothing across requests, and it is the
        // product of the two that meets the connection pool.
        services.AddSingleton<HumanTaskDescentLimiter>();

        // Bounds for the correlation-tree walk. Same posture as the human-task fan-out above and
        // for the same reason: FanoutParallelism reaches Parallel.ForEachAsync (negative =
        // UNBOUNDED), MaxConcurrentHops sizes a semaphore that 0 would deadlock, and
        // MaxDescentDepth is the walk's only protection against a cyclic correlation graph.
        services.AddOptions<BBT.Workflow.Instances.Correlation.InstanceCorrelationOptions>()
            .BindConfiguration(BBT.Workflow.Instances.Correlation.InstanceCorrelationOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddScoped<BBT.Workflow.Instances.Correlation.IInstanceCorrelationResolver,
            BBT.Workflow.Instances.Correlation.InstanceCorrelationResolver>();
        // Singleton for the same reason as the human-task limiter: a per-request ceiling caps
        // nothing across requests, and it is their product that meets the connection pool.
        services.AddSingleton<BBT.Workflow.Instances.Correlation.CorrelationHopLimiter>();
        services.AddOptions<HumanTaskFunctionCacheOptions>()
            .BindConfiguration(HumanTaskFunctionCacheOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddScoped<IHumanTaskFunctionCache, HumanTaskFunctionCache>();

        services.AddOptions<StateFunctionCacheOptions>()
            .BindConfiguration(StateFunctionCacheOptions.SectionName);
        services.AddScoped<IStateFunctionCache, StateFunctionCache>();
        services.AddOptions<InstanceFunctionCacheOptions>()
            .BindConfiguration(InstanceFunctionCacheOptions.SectionName);
        services.AddOptions<BBT.Workflow.Authorization.RowSecurity.RowSecurityOptions>()
            .BindConfiguration(BBT.Workflow.Authorization.RowSecurity.RowSecurityOptions.Section);
        // x-masking kill switch. Folded into the data-function cache generation (key AND ETag).
        services.AddOptions<BBT.Workflow.Authorization.SchemaMaskingOptions>()
            .BindConfiguration(BBT.Workflow.Authorization.SchemaMaskingOptions.SectionName);
        // x-encryption read-path transforms (type "hash") and the host-wide hash salt. Also in the cache generation.
        services.AddOptions<BBT.Workflow.Authorization.SchemaEncryptionOptions>()
            .BindConfiguration(BBT.Workflow.Authorization.SchemaEncryptionOptions.SectionName);
        services.TryAddSingleton<BBT.Workflow.Authorization.IFieldEncryptionStatus, BBT.Workflow.Authorization.FieldEncryptionStatus>();
        services.AddScoped<IDataFunctionCache, DataFunctionCache>();
        services.AddScoped<IInstanceSchemaFunctionCache, InstanceSchemaFunctionCache>();
        // Application Services
        services.TryAddScoped<IFileOffloadService, FileOffloadService>();
        services.TryAddScoped<IInstanceFileAppService, InstanceFileAppService>();
        services.TryAddScoped<IFileStagingStore, DistributedFileStagingStore>();
        services.TryAddScoped<IFileUploadAppService, FileUploadAppService>();
        services.AddScoped<IDefinitionAppService, DefinitionAppService>();
        services.AddScoped<RowSecurityPublishCheck>();
        services.AddScoped<MappingBlockValidator>();
        services.AddScoped<BBT.Workflow.Authorization.RowSecurity.IRowSecurityService, BBT.Workflow.Authorization.RowSecurity.RowSecurityService>();
        services.AddScoped<IPublishCompletedAppService, PublishCompletedAppService>();
        services.AddScoped<IInstanceCommandAppService, InstanceCommandAppService>();
        services.AddScoped<IInstanceQueryAppService, InstanceQueryAppService>();
        services.AddScoped<IRelatedInstanceQueryAppService, RelatedInstanceQueryAppService>();
        services.AddScoped<IViewContentResolutionService, ViewContentResolutionService>();
        services.AddScoped<IInstanceRetryAppService, InstanceRetryAppService>();
        services.AddScoped<BBT.Workflow.Contracts.IContractEntrySelector, BBT.Workflow.Contracts.ContractEntrySelector>();
        services.AddScoped<IFunctionContractResolver, FunctionContractResolver>();
        services.AddScoped<BBT.Workflow.Execution.Validation.ITransitionSchemaResolver, BBT.Workflow.Execution.Validation.TransitionSchemaResolver>();
        services.AddScoped<IFunctionAccessPolicy, FunctionAccessPolicy>();
        services.AddScoped<IFunctionRequestValidationService, FunctionRequestValidationService>();
        services.AddScoped<IFunctionAppService, FunctionAppService>();
        // Carried-header policy (Workflow:SubFlow:CarriedHeaders): headers of the settling request ride the terminal event to the parent.
        services.AddOptions<BBT.Workflow.SubFlow.Headers.SubFlowCarriedHeadersOptions>()
            .BindConfiguration(BBT.Workflow.SubFlow.Headers.SubFlowCarriedHeadersOptions.SectionName)
            .Validate(o => o.AdditionalDenied is not null && o.MaxEntries > 0 && o.MaxValueLength > 0,
                "Workflow:SubFlow:CarriedHeaders requires a non-null AdditionalDenied and positive MaxEntries and MaxValueLength.")
            .ValidateOnStart();
        services.AddSingleton<BBT.Workflow.SubFlow.Headers.ICarriedHeaderPolicy, BBT.Workflow.SubFlow.Headers.CarriedHeaderPolicy>();
        // Header exposure deny list (Workflow:HeaderExposure:Deny): kept out of transition history and every script
        // context; the runtime's own role/identity/credential reads still see the request as it arrived. Empty = no change.
        services.AddOptions<BBT.Workflow.Headers.HeaderExposureOptions>()
            .BindConfiguration(BBT.Workflow.Headers.HeaderExposureOptions.SectionName)
            .Validate(o => o.Deny is not null, "Workflow:HeaderExposure requires a non-null Deny list.")
            .ValidateOnStart();
        services.AddSingleton<BBT.Workflow.Headers.IHeaderExposureDenyList, BBT.Workflow.Headers.HeaderExposureDenyList>();
        // Journal tunables (Workflow:FunctionExecutionJournal): QueueCapacity + BatchSize.
        services.AddOptions<FunctionExecutionJournalOptions>()
            .BindConfiguration(FunctionExecutionJournalOptions.SectionName);
        // Singleton: the journal is a process-wide bounded queue shared by the producer (the function
        // path, via IFunctionExecutionJournal) and the background writer (which reads the concrete type's
        // ChannelReader). Registering the concrete once and forwarding the interface keeps them one instance.
        // Capacity is read once here — a bounded channel's bound is fixed for the process's life.
        services.AddSingleton<FunctionExecutionJournal>(sp =>
            new FunctionExecutionJournal(
                sp.GetRequiredService<IOptions<FunctionExecutionJournalOptions>>().Value.QueueCapacity));
        services.AddSingleton<IFunctionExecutionJournal>(sp => sp.GetRequiredService<FunctionExecutionJournal>());
        services.AddScoped<IFunctionMetricsAppService, FunctionMetricsAppService>();
        services.AddScoped<IFunctionInfoAppService, FunctionInfoAppService>();
        services.AddScoped<IEventAppService, EventAppService>();
        services.AddScoped<IInstanceScheduleAppService, InstanceScheduleAppService>();
        services.AddScoped<IInstanceSelectorResolver, InstanceSelectorResolver>();
        services.AddScoped<IComponentDiscoveryAppService, ComponentDiscoveryAppService>();
        services.AddScoped<ITransitionAuthorizationManager, TransitionAuthorizationManager>();
        // Fallback, so a host wiring only this module still resolves it. Infrastructure registers the
        // configured provider afterwards and, being an explicit Add, wins over this.
        services.TryAddScoped<ICallerRoleResolver, DefaultCallerRoleResolver>();
        services.AddScoped<ICallerAccessorFactory, CallerAccessorFactory>();
        services.AddScoped<IAuthorizeAppService, AuthorizeAppService>();
        services.AddSingleton<IRepresentationEtagService, RepresentationEtagService>();
        services.AddScoped<ISchemaFieldFilterService, SchemaFieldFilterService>();
        services.AddScoped<BBT.Workflow.Instances.IInstanceDataReadService, BBT.Workflow.Instances.InstanceDataReadService>();
        services.AddScoped<BBT.Workflow.Instances.IComputedFieldReadService, BBT.Workflow.Instances.ComputedFieldReadService>();
        services.AddScoped<BBT.Workflow.Instances.ISubItemEventDataResolver, BBT.Workflow.Instances.SubItemEventDataResolver>();
        services.AddScoped<IInstanceExtensionService, InstanceExtensionService>();
        services.AddScoped<IWorkflowOutputMappingService, WorkflowOutputMappingService>();
        services.AddScoped<ISubflowOutputMappingService, SubflowOutputMappingService>();
        services.AddScoped<ISubItemTerminalGuard, SubItemTerminalGuard>();
        // SubProcess pending-relation record (Workflow:SubProcess:PendingCorrelationTtlSeconds, default 210 s): a
        // terminal delivery that outruns the parent's commit is redelivered while the record lives.
        services.AddOptions<BBT.Workflow.SubFlow.PendingCorrelation.SubProcessOptions>()
            .BindConfiguration(BBT.Workflow.SubFlow.PendingCorrelation.SubProcessOptions.SectionName)
            .Validate(o => o.PendingCorrelationTtlSeconds > 0,
                "Workflow:SubProcess:PendingCorrelationTtlSeconds must be positive.")
            .ValidateOnStart();
        services.AddScoped<BBT.Workflow.SubFlow.PendingCorrelation.IPendingSubItemCorrelationStore,
            BBT.Workflow.SubFlow.PendingCorrelation.PendingSubItemCorrelationStore>();
        services.AddScoped<ISubflowCompletionService, SubflowCompletionService>();
        services.AddScoped<ISubflowCancellationService, SubflowCancellationService>();
        services.AddScoped<ISubflowFaultService, SubflowFaultService>();
        services.AddScoped<ISubflowStateService, SubflowStateService>();
        services.AddScoped<ISubflowStarter, SubflowStarter>();
        services.AddScoped<ISubflowForwardingService, SubflowForwardingService>();
        services.AddScoped<ISubflowProxyService, SubflowProxyService>();
        services.AddScoped<IInstanceBusyManager, InstanceBusyManager>();
        services.AddScoped<IChildSubflowCancellationService, ChildSubflowCancellationService>();
        services.AddScoped<IChildSubflowFaultService, ChildSubflowFaultService>();
        services.AddScoped<ITransitionJobEnqueuer, TransitionJobEnqueuer>();
        services.AddScoped<IStateNotificationScheduler, StateNotificationScheduler>();

        // Instance Services
        services.AddScoped<IInstanceCancellationService, InstanceCancellationService>();
        services.AddScoped<ITerminalCleanupDecider, TerminalCleanupDecider>();
        
        // Runtime Services
        services.AddScoped<IRuntimeService, RuntimeService>();
    }

    /// <summary>
    /// Configures the component cache store.
    /// </summary>
    private static void AddCacheServices(this IServiceCollection services)
    {
        services.AddSingleton<ComponentCacheStore>();
        services.AddSingleton<IComponentCacheStore>(serviceProvider =>
            serviceProvider.GetRequiredService<ComponentCacheStore>());
        
        // Cache Backend Services
        services.AddSingleton<ICacheBackend<Workflow>, RuntimeCacheBackend<Workflow>>();
        services.AddSingleton<ICacheBackend<WorkflowTask>, RuntimeCacheBackend<WorkflowTask>>();
        services.AddSingleton<ICacheBackend<SchemaDefinition>, RuntimeCacheBackend<SchemaDefinition>>();
        services.AddSingleton<ICacheBackend<Function>, RuntimeCacheBackend<Function>>();
        services.AddSingleton<ICacheBackend<View>, RuntimeCacheBackend<View>>();
        services.AddSingleton<ICacheBackend<Extension>, RuntimeCacheBackend<Extension>>();
        services.AddSingleton<ICacheBackend<Mapping>, RuntimeCacheBackend<Mapping>>();
        services.AddSingleton<ICacheBackend<Agent>, RuntimeCacheBackend<Agent>>();

        // Registered here rather than with the other application options so read-only hosts, which wire
        // only the cache module, still bind configuration instead of silently falling back to defaults.
        services.AddOptions<ComponentCacheOptions>()
            .BindConfiguration(ComponentCacheOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        // Scopes cached version resolutions so a publish invalidates them all at once.
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IComponentGenerationProvider, ComponentGenerationProvider>();

        // In-process envelope cache in front of the distributed store. Resolution entries are keyed
        // by generation, so publish invalidation applies to L1 exactly as it does to L2.
        services.AddSingleton<IComponentL1Cache, ComponentL1Cache>();

        // Default-version pointer source for workflow resolution (read from the sys-version-registry flow).
        services.AddSingleton<IVersionPolicySource, VersionRegistryPolicySource>();
        services.AddSingleton<BBT.Workflow.Versions.IVersionRegistryWriteGuard, BBT.Workflow.Versions.VersionRegistryWriteGuard>();

        // Domain Cache Context
        services.AddSingleton<DomainCacheContext>();
        services.AddSingleton<IDomainCacheContext>(serviceProvider => serviceProvider.GetRequiredService<DomainCacheContext>());
    }

    /// <summary>
    /// Configures workflow cast handlers.
    /// </summary>
    private static void AddComponentCacheHandlers(this IServiceCollection services)
    {
        services.AddSingleton<IWorkflowCastHandler, FlowCastHandler>();
        services.AddSingleton<IWorkflowCastHandler, TaskWorkflowCastHandler>();
        services.AddSingleton<IWorkflowCastHandler, FunctionWorkflowCastHandler>();
        services.AddSingleton<IWorkflowCastHandler, ViewWorkflowCastHandler>();
        services.AddSingleton<IWorkflowCastHandler, SchemaWorkflowCastHandler>();
        services.AddSingleton<IWorkflowCastHandler, ExtensionWorkflowCastHandler>();
        services.AddSingleton<IWorkflowCastHandler, MappingWorkflowCastHandler>();
        services.AddSingleton<IWorkflowCastHandler, AgentWorkflowCastHandler>();
        services.AddSingleton<WorkflowCastProcessor>();
    }

    /// <summary>
    /// Configures component validators for all component types.
    /// </summary>
    private static void AddComponentValidators(this IServiceCollection services)
    {
        services.AddSingleton<IComponentValidator, FlowComponentValidator>();
        services.AddSingleton<IComponentValidator, TaskComponentValidator>();
        services.AddSingleton<IComponentValidator, ViewComponentValidator>();
        services.AddSingleton<IComponentValidator, FunctionComponentValidator>();
        services.AddSingleton<IComponentValidator, SchemaComponentValidator>();
        services.AddSingleton<IComponentValidator, ExtensionComponentValidator>();
        services.AddSingleton<IComponentValidator, MappingComponentValidator>();
        services.AddSingleton<IComponentValidator, AgentComponentValidator>();
        // Publish-time allowedAssemblies check. Factory + GetService because read-only hosts
        // (AddApplicationCacheModule) register validators without AddTaskHandlers, i.e. without
        // ScriptSandboxOptions; they never publish, so the defaults are enough there.
        services.TryAddSingleton<IScriptAssemblyCatalog>(sp =>
            new SandboxScriptAssemblyCatalog(sp.GetService<ScriptSandboxOptions>() ?? new ScriptSandboxOptions()));
        services.AddSingleton<ComponentValidatorProcessor>();
    }

    /// <summary>
    /// Adds Result-based resilience pipeline services for retry logic.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">Optional configuration for retry options.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddResultResilience(
        this IServiceCollection services,
        IConfiguration? configuration = null)
    {
        if (configuration != null)
        {
            services.Configure<ResultRetryOptions>(
                configuration.GetSection(ResultRetryOptions.SectionName));
        }
        else
        {
            services.Configure<ResultRetryOptions>(_ => { });
        }

        services.AddSingleton<IResultResiliencePipelineFactory, ResultResiliencePipelineFactory>();

        return services;
    }
}
