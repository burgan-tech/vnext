using BBT.Aether.MultiSchema;
using BBT.Workflow.Caching;
using BBT.Workflow.Data;
using BBT.Workflow.Execution.PostCommit;
using BBT.Workflow.Infrastructure.DataSink;
using BBT.Workflow.Infrastructure.Execution.PostCommit;
using BBT.Workflow.Infrastructure.Security;
using BBT.Workflow.Infrastructure.Scripting;
using BBT.Workflow.Instances;
using BBT.Workflow.Remote.Extensions;
using BBT.Workflow.Schemas;
using BBT.Workflow.Security;
using BBT.Workflow.Scripting;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using BBT.Workflow.Authorization.Extensions;
using BBT.Workflow.Tasks.Invocation;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Extension methods for setting up infrastructure services in an <see cref="IServiceCollection" />.
/// </summary>
public static class WorkflowInfrastructureModuleServiceCollectionExtensions
{
    /// <summary>
    /// Adds the infrastructure module services to the specified <see cref="IServiceCollection" />.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection" /> to add services to.</param>
    /// <param name="configuration">The configuration instance for service configuration.</param>
    /// <returns>The <see cref="IServiceCollection" /> so that additional calls can be chained.</returns>
    /// <remarks>
    /// Infrastructure module manages its own dependencies.
    /// If IDistributedCache is not registered, a fallback in-memory cache will be used.
    /// URL template services are configured for HATEOAS support.
    /// </remarks>
    public static IServiceCollection AddInfrastructureModule(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        return AddInfrastructureModuleCore(services, configuration);
    }

    /// <summary>
    /// Adds the infrastructure module services to the specified <see cref="IServiceCollection" />.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection" /> to add services to.</param>
    /// <returns>The <see cref="IServiceCollection" /> so that additional calls can be chained.</returns>
    /// <remarks>
    /// Infrastructure module manages its own dependencies.
    /// If IDistributedCache is not registered, a fallback in-memory cache will be used.
    /// This overload does not configure URL template services (used for testing).
    /// </remarks>
    public static IServiceCollection AddInfrastructureModule(
        this IServiceCollection services)
    {
        return AddInfrastructureModuleCore(services, configuration: null);
    }

    private static IServiceCollection AddInfrastructureModuleCore(
        IServiceCollection services,
        IConfiguration? configuration)
    {
        services.AddAetherInfrastructure();
        var queryOptions = services.AddOptions<InstanceQueryOptions>();
        if (configuration != null) queryOptions.Bind(configuration.GetSection(InstanceQueryOptions.SectionName));
        // Options only: the catalog implementation itself needs IDistributedCacheService and is
        // registered by AddInfrastructureRuntimeServices, so minimal hosts (DbMigrator) can still
        // call this module without a distributed cache.
        var attributeOptions = services.AddOptions<BBT.Workflow.Schemas.AttributeIndexOptions>();
        if (configuration != null) attributeOptions.Bind(configuration.GetSection(BBT.Workflow.Schemas.AttributeIndexOptions.SectionName));
        
        // Ensure IDistributedCache is available for SchemaValidator
        // If not registered by Application/API layer, use in-memory fallback
        if (!services.Any(sd => sd.ServiceType == typeof(IDistributedCache)))
        {
            services.AddDistributedMemoryCache();
        }
        
        // URL Template Services for HATEOAS (only if configuration is provided)
        if (configuration != null)
        {
            services.AddUrlTemplateServices(configuration);
        }
        
        // DbContext
        services.AddSingleton<SchemaAwareModelCacheKeyFactory>();
        services.AddScoped<IMultiSchemaMigrator<WorkflowDbContext>, MultiSchemaMigrator<WorkflowDbContext>>();

        // Schema migration tunables (command timeout + lock expiry). Defaults apply when the section
        // is absent; configuration binding only when a configuration root is available.
        var migrationOptions = services.AddOptions<SchemaMigrationOptions>();
        if (configuration != null)
            migrationOptions.Bind(configuration.GetSection(SchemaMigrationOptions.SectionName));
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<SchemaMigrationOptions>, SchemaMigrationOptionsValidator>());
        
        // Security - Schema Validation
        services.AddScoped<ISchemaValidator, SchemaValidator>();

        // x-masking engine (TasmanianDevil operator layer). Singleton: stateless and thread-safe; the only
        // place in the solution that references the SDK.
        services.TryAddSingleton<BBT.Workflow.Authorization.IFieldMaskingEngine, BBT.Workflow.Masking.TasmanianDevilFieldMaskingEngine>();

        // x-encryption (hash, encrypt): per-instance secrets in the flow schema's InstanceSecrets table, held in a
        // private in-process cache only (never Redis); the protector that opens values on demand and seals them on write;
        // the scoped preloader entry points call before opening rows. Rows are never decrypted on load.
        services.AddOptions<BBT.Workflow.Authorization.SchemaEncryptionOptions>();
        services.TryAddSingleton<BBT.Workflow.Encryption.InstanceSecretStore>();
        services.TryAddSingleton<BBT.Workflow.Encryption.InstanceDataProtector>();
        services.TryAddSingleton<IInstanceDataProtector>(
            sp => sp.GetRequiredService<BBT.Workflow.Encryption.InstanceDataProtector>());
        services.TryAddScoped<IInstanceSecretPreloader, BBT.Workflow.Encryption.InstanceSecretPreloader>();
        
        // x-storage blob store: always the Dapr output binding named by the component (no store SDK in the runtime).
        services.AddOptions<BBT.Workflow.Files.FileStorageOptions>()
            .BindConfiguration(BBT.Workflow.Files.FileStorageOptions.Section)
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<
            Microsoft.Extensions.Options.IValidateOptions<BBT.Workflow.Files.FileStorageOptions>,
            BBT.Workflow.Files.FileStorageOptionsValidator>());
        services.TryAddSingleton<BBT.Workflow.Files.IFileBlobStore, BBT.Workflow.Files.DaprBindingFileBlobStore>();

        // Explicit InstanceData persist path (per-instance FOR UPDATE lock + versioning).
        services.AddScoped<IInstanceDataWriteService, InstanceDataWriteService>();

        // AI agent journal, read side and session store (issue #1105).
        services.AddScoped<BBT.Workflow.Instances.Agents.IAgentRunJournal, BBT.Workflow.Agents.EfCoreAgentRunJournal>();
        services.AddScoped<BBT.Workflow.Instances.Agents.IAgentRunReadRepository, BBT.Workflow.Agents.EfCoreAgentRunReadRepository>();
        services.AddScoped<BBT.Workflow.Instances.Agents.IAgentSessionStore, BBT.Workflow.Agents.EfCoreAgentSessionStore>();
        services.AddScoped<BBT.Workflow.Execution.Persistence.IBookkeepingWriter, BookkeepingWriter>();
        services.AddScoped<BBT.Workflow.Execution.Persistence.IHopCommitter, HopCommitter>();

        // You can register your repositories here.
        services.AddScoped<IInstanceRepository, EfCoreInstanceRepository>();
        services.AddScoped<IInstanceCorrelationRepository, EfCoreInstanceCorrelationRepository>();
        services.AddScoped<IInstanceTransitionRepository, EfCoreInstanceTransitionRepository>();
        services.AddScoped<IInstanceTaskRepository, EfCoreInstanceTaskRepository>();
        services.AddScoped<IInstanceJobRepository, EfCoreInstanceJobRepository>();
        services.AddScoped<IInstanceActionRepository, EfCoreInstanceActionRepository>();
        services.AddScoped<IInstanceIncidentRepository, EfCoreInstanceIncidentRepository>();
        services.AddScoped<BBT.Workflow.Metrics.IFunctionExecutionRepository, BBT.Workflow.Metrics.EfCoreFunctionExecutionRepository>();

        // Named HTTP clients for the external HTTP task executor (issue #399) — concrete
        // transport, so it lives here rather than in the Application layer that consumes it.
        services.AddExternalHttpTaskClients();

        // Remote vnext api
        services.AddVNextApiServices();
        services.AddCallerRoleResolver(services.GetConfiguration());
        
        // Instance Gateways - route between local and remote execution
        services.AddInstanceGatewayServices();
        
        // DataSink Integration (no sinks are registered by default; concrete sinks plug in here)
        services.AddDataSinkServices();
        services.RegisterDataSinks();
        
        // Schema Migration Orchestration
        services.AddScoped<ISchemaMigrationOrchestrator, SchemaMigrationOrchestrator>();
        
        return services;
    }

    /// <summary>
    /// Registers runtime-only infrastructure services that require external dependencies:
    /// domain discovery (requires <see cref="BBT.Aether.DistributedCache.IDistributedCacheService"/>),
    /// embedded scripting (requires <see cref="BBT.Workflow.Caching.IComponentCacheStore"/> from Application layer),
    /// post-commit idempotency store and the attribute index catalog (both require
    /// <see cref="BBT.Aether.DistributedCache.IDistributedCacheService"/>).
    /// Call this only from hosts that register <c>AddApplicationModule()</c> and <c>AddDistributedCache()</c>.
    /// Do NOT call from DbMigrator or other minimal hosts.
    /// </summary>
    public static IServiceCollection AddInfrastructureRuntimeServices(this IServiceCollection services)
    {
        // Domain discovery (needs IDistributedCacheService and IDistributedLockService when
        // ServiceDiscovery:Cache is enabled)
        services.AddDomainDiscovery();

        // Post-Commit Idempotency Store (needs IDistributedCacheService)
        services.AddSingleton<IPostCommitIdempotencyStore, DistributedCacheIdempotencyStore>();

        // Attribute index catalog — read path only (InstanceQueryAppService); needs
        // IDistributedCacheService + IDistributedLockService.
        services.AddScoped<BBT.Workflow.Definitions.Schemas.IAttributeIndexCatalog, PostgresAttributeIndexService>();

        // Embedded Script Services (needs IComponentCacheStore from Application layer)
        services.AddEmbeddedScriptServices();

        // ScriptBase.PutFileAsync (needs IComponentCacheStore and IFileOffloadService from the Application
        // layer). ScriptServices takes the writer as an optional dependency, so a host without it simply gets
        // scripts whose PutFileAsync reports the writer as unavailable.
        services.TryAddScoped<BBT.Workflow.Scripting.Functions.IScriptFileWriter, BBT.Workflow.Files.ScriptFileWriter>();

        // Notification channel resolver (needed by NotificationTaskExecutor in Application layer)
        services.AddNotificationChannelResolver();

        return services;
    }

    /// <summary>
    /// Registers the named HTTP clients the external HTTP task executor
    /// (<c>BBT.Workflow.Tasks.Executors.ExternalHttpTaskInvoker</c>) and, since issue #1007, every
    /// in-process <c>http</c>/<c>soap</c> task invoker send through. Shares client names and the
    /// primary handler (<see cref="BBT.Workflow.Execution.Core.Http.WorkflowHttpMessageHandlerFactory"/>:
    /// decompression, cookie policy, SSL-bypass variant, pooled <c>SocketsHttpHandler</c>) with the
    /// Execution host's <c>AddWorkflowHttpClient</c> so a task behaves identically whichever host
    /// performs the call. The pool dials come from <c>Workflow:TaskInvocation</c>
    /// (<see cref="TaskInvocationOptions.MaxConnectionsPerServer"/>,
    /// <see cref="TaskInvocationOptions.PooledConnectionLifetimeSeconds"/>,
    /// <see cref="TaskInvocationOptions.PooledConnectionIdleTimeoutSeconds"/>); the Execution host
    /// reads the same three from its own <c>WorkflowHttpClient</c> section with equal defaults. The
    /// 30s base timeout is overridden per request from the task's <c>timeoutSeconds</c> by the
    /// shared <c>HttpTaskInvocation</c> core.
    /// </summary>
    private static void AddExternalHttpTaskClients(this IServiceCollection services)
    {
        // Orchestration is now the default egress host for HTTP and SOAP tasks (issue #1007), so
        // the pool shape bounds every outbound task call to a given target, not just the type-22
        // ones it was written for.
        //
        // Resolved from the bound TaskInvocationOptions (not a second raw-configuration read) so
        // TaskInvocationOptions is the single place the defaults and the [Range] guards live. It
        // has to be resolved lazily, through the handler-factory overload that takes
        // IServiceProvider, rather than read here directly: AddExternalHttpTaskClients runs while
        // the service collection is still being assembled (AddApplicationModule runs before
        // AddInfrastructureModule, but nothing has called BuildServiceProvider yet), so
        // IOptions<TaskInvocationOptions> cannot be resolved yet — only registered. The handler
        // factory below runs lazily, the first time IHttpClientFactory actually creates the
        // handler, by which point the container is built and options binding has happened.
        static BBT.Workflow.Execution.Core.Http.WorkflowHttpClientPoolSettings ResolvePoolSettings(IServiceProvider provider) =>
            provider.GetRequiredService<IOptions<TaskInvocationOptions>>().Value.ToHttpClientPoolSettings();

        // Default HTTP client with SSL validation enabled. The handler is never rotated by the
        // factory (infinite lifetime): PooledConnectionLifetime retires connections one by one
        // instead of dropping the whole warm pool every two minutes.
        services.AddHttpClient(BBT.Workflow.Execution.WorkflowHttpClientNames.Default, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
                client.MaxResponseContentBufferSize = int.MaxValue;
                client.DefaultRequestHeaders.Add("Accept", "application/json");
            })
            .SetHandlerLifetime(BBT.Workflow.Execution.Core.Http.WorkflowHttpMessageHandlerFactory.HandlerLifetime)
            .ConfigurePrimaryHttpMessageHandler(provider =>
                BBT.Workflow.Execution.Core.Http.WorkflowHttpMessageHandlerFactory.Create(
                    ResolvePoolSettings(provider), validateSsl: true));

        // HTTP client with SSL validation disabled (validateSsl: false tasks)
        services.AddHttpClient(BBT.Workflow.Execution.WorkflowHttpClientNames.NoSslValidation, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
                client.MaxResponseContentBufferSize = int.MaxValue;
                client.DefaultRequestHeaders.Add("Accept", "application/json");
            })
            .SetHandlerLifetime(BBT.Workflow.Execution.Core.Http.WorkflowHttpMessageHandlerFactory.HandlerLifetime)
            .ConfigurePrimaryHttpMessageHandler(provider =>
                BBT.Workflow.Execution.Core.Http.WorkflowHttpMessageHandlerFactory.Create(
                    ResolvePoolSettings(provider), validateSsl: false));
    }
}
