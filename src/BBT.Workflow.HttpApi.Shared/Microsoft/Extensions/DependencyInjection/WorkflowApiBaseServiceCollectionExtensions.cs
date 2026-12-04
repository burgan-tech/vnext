using System.Net;
using BBT.Aether.AspNetCore.ExceptionHandling;
using BBT.Aether.AspNetCore.MultiSchema;
using BBT.Aether.Domain.Services;
using BBT.Aether.Events;
using BBT.Aether.Tracing;
using BBT.Aether.Uow.EntityFrameworkCore;
using BBT.Workflow;
using BBT.Workflow.BackgroundJobs.Handlers;
using BBT.Workflow.Data;
using BBT.Workflow.Headers;
using BBT.Workflow.HttpApi.Shared.Events;
using BBT.Workflow.HttpApi.Shared.Telemetry;
using BBT.Workflow.Runtime;
using BBT.Workflow.Schemas;
using Dapr.Jobs.Extensions;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Base service collection extensions shared across all Workflow APIs
/// </summary>
public static class WorkflowApiBaseServiceCollectionExtensions
{
    /// <summary>
    /// Configuration section bound onto the Aether background-job options
    /// (Schema, MaxRetryCount, RetryBaseDelay, ArmingInterval, ArmingBatchSize, VisibilityTimeout).
    /// </summary>
    private const string BackgroundJobConfigurationSection = "BackgroundJob";

    /// <summary>
    /// Registers the centralized JsonSerializerOptions as a singleton in DI.
    /// This allows services to inject JsonSerializerOptions for consistent JSON handling.
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <returns>The service collection for chaining</returns>
    public static IServiceCollection AddJsonSerializerOptions(this IServiceCollection services)
    {
        services.AddSingleton(JsonSerializerConstants.JsonOptions);
        return services;
    }

    /// <summary>
    /// Adds Dapr client services
    /// </summary>
    /// <param name="services">The service collection</param>
    /// <returns>The service collection for chaining</returns>
    public static IServiceCollection AddDaprClients(this IServiceCollection services)
    {
        // No client-side receive cap: gRPC's 4 MB default refused every binding answer above it (an x-storage file read
        // back through its Dapr binding). The sidecar's --max-body-size bounds what it sends.
        services.AddDaprClient(builder => builder.UseGrpcChannelOptions(new Grpc.Net.Client.GrpcChannelOptions
        {
            ThrowOperationCanceledOnCancellation = true,
            MaxReceiveMessageSize = null,
        }));
        services.AddDaprJobsClient();
        return services;
    }

    public static IServiceCollection AddAspNetCoreModules(this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddAetherAmbientServiceProvider();
        services.AddJsonSerializerOptions();
        services.AddAetherCore(options =>
        {
            options.Environment ??= Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Development";
            options.ApplicationName ??= configuration.GetValue<string?>("ApplicationName") ?? "vNext";
        });
        services.AddAetherAspNetCore();

        services.AddEndpointsApiExplorer();
        services.AddAetherApiVersioning(apiTitle: "vNext API");

        // Raw request body capture for signature verification (JWS/mTLS): expose the original payload to
        // mappings via ScriptContext.RawBody. Replaces the ambient-only default registered in the Application layer.
        services.AddHttpContextAccessor();
        services.Replace(ServiceDescriptor.Singleton<BBT.Workflow.Scripting.IRequestRawBodyProvider,
            BBT.Workflow.Middlewares.HttpContextRawBodyProvider>());
        services.Configure<BBT.Workflow.Middlewares.RawRequestBodyBufferingOptions>(
            configuration.GetSection(BBT.Workflow.Middlewares.RawRequestBodyBufferingOptions.SectionPath));

        services.AddControllers()
            .AddJsonOptions(options =>
            {
                // Use centralized JSON configuration from JsonSerializerConstants
                var centralOptions = JsonSerializerConstants.JsonOptions;

                options.JsonSerializerOptions.WriteIndented = centralOptions.WriteIndented;
                options.JsonSerializerOptions.PropertyNamingPolicy = centralOptions.PropertyNamingPolicy;
                options.JsonSerializerOptions.DictionaryKeyPolicy = centralOptions.DictionaryKeyPolicy;
                options.JsonSerializerOptions.PropertyNameCaseInsensitive = centralOptions.PropertyNameCaseInsensitive;
                options.JsonSerializerOptions.DefaultIgnoreCondition = centralOptions.DefaultIgnoreCondition;
                options.JsonSerializerOptions.ReferenceHandler = centralOptions.ReferenceHandler;
                options.JsonSerializerOptions.MaxDepth = centralOptions.MaxDepth;

                // Add converters from centralized configuration
                foreach (var converter in centralOptions.Converters)
                {
                    options.JsonSerializerOptions.Converters.Add(converter);
                }
            });

        return services;
    }

    public static IServiceCollection AddDbContext(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSchemaResolution(options =>
        {
            options.HeaderKey = "X-Workflow";
            options.QueryStringKey = "workflow";
            options.RouteValueKey = "workflow";
            options.ThrowIfNotFound = false;
        });

        services.AddAetherNpgsql<WorkflowDbContext>(
            configuration.GetConnectionString("Default")!,
            SchemaSwitchingMode.QualifiedNames,
            (sp, options) =>
            {
                options.UseNpgsql(configuration.GetConnectionString("Default"),
                        npgsqlOptions => { npgsqlOptions.MigrationsHistoryTable("__Workflow_Migrations"); })
                    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));

                options.ReplaceService<IMigrationsSqlGenerator, MultiSchemaNpgsqlMigrationsSqlGenerator>();

                // No SET search_path is ever sent (PgBouncer transaction-mode safe). Unit-of-work
                // contexts share ONE placeholder model that Aether's interceptor qualifies per command;
                // migration and directly resolved contexts get a model bound to their schema. The
                // factory keys both forms (docs/runtime/multi-schema-model.md).
                options.ReplaceService<IModelCacheKeyFactory, SchemaAwareModelCacheKeyFactory>();
            });

        services.AddAetherUnitOfWorkMiddleware();

        services.AddSingleton<IDataSeedService, WorkflowDataSeedService>();

        services.AddAetherNpgsql<MessagingDbContext>(
            configuration.GetConnectionString("Default")!,
            SchemaSwitchingMode.QualifiedNames,
            (_, options) =>
            {
                options.UseNpgsql(configuration.GetConnectionString("Default"),
                        npgsqlOptions =>
                        {
                            npgsqlOptions.MigrationsHistoryTable("__Workflow_Migrations", "sys_queues");
                        })
                    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
            });

        // Function-execution journal (vnext-client-sdk-core#60, item C1). Domain-wide, fixed
        // sys_metrics schema — same posture as the messaging context above.
        services.AddAetherNpgsql<MetricsDbContext>(
            configuration.GetConnectionString("Default")!,
            SchemaSwitchingMode.QualifiedNames,
            (_, options) =>
            {
                options.UseNpgsql(configuration.GetConnectionString("Default"),
                        npgsqlOptions =>
                        {
                            npgsqlOptions.MigrationsHistoryTable("__Workflow_Migrations", "sys_metrics");
                        })
                    .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
            });

        // Multi-domain hosting: a co-hosted domain may have its own database
        // (ConnectionStrings:Domains:<domain>). No such entry → the default database, as before.
        services.AddDomainDatabases(configuration);
        services.RouteToDomainDatabase<WorkflowDbContext>();
        services.RouteToDomainDatabase<MessagingDbContext>();
        services.RouteToDomainDatabase<MetricsDbContext>();

        // Command spans name the real schema, not Aether's placeholder (docs/runtime/multi-schema-model.md).
        services.TagStatementsWithSchema<WorkflowDbContext>();
        services.TagStatementsWithSchema<MessagingDbContext>();
        services.TagStatementsWithSchema<MetricsDbContext>();

        return services;
    }

    /// <summary>
    /// Registers domain event dispatching, transactional outbox, and inbox infrastructure.
    /// Requires <see cref="BBT.Aether.Events.IDistributedEventBus"/> and <see cref="BBT.Aether.Events.IEventSerializer"/>
    /// to be registered (via <c>AddEventBus</c> or <c>AddAetherEventBus</c>).
    /// Do NOT call from DbMigrator or other minimal hosts.
    /// </summary>
    public static IServiceCollection AddDomainEventsInfrastructure(this IServiceCollection services)
    {
        services.AddAetherDomainEvents<MessagingDbContext>(options =>
        {
            options.DispatchStrategy = DomainEventDispatchStrategy.AlwaysUseOutbox;
        });

        // Bind the full AetherOutboxOptions from the "Aether:Outbox" config section (ProcessingInterval,
        // BatchSize, LeaseDuration, RetentionPeriod, MaxRetryCount, RetryBaseDelay). Absent keys keep
        // Aether's defaults. The shared singleton drives both the outbox and inbox processors, so the
        // section configures poll latency, batch size, and lease behavior from appsettings.
        var configuration = services.GetConfiguration();

        services.AddAetherOutbox<MessagingDbContext>(options =>
            configuration.GetSection("Aether:Outbox").Bind(options));
        services.AddAetherInbox<MessagingDbContext>();

        return services;
    }

    public static IServiceCollection AddBackgroundJob(this IServiceCollection services)
    {
        var configuration = services.GetConfiguration();

        // Whether to run the arming/reaper hosted service in this process. Defaults to true
        // (configurable via BackgroundJob:WithHostedService) so the background-job processor runs
        // unless explicitly disabled (e.g. for read-only / scale-out roles).
        var withHostedService = configuration.GetValue(
            $"{BackgroundJobConfigurationSection}:WithHostedService", true);

        services.AddAetherBackgroundJob<MessagingDbContext>(options =>
        {
            options.AddHandler<FlowTimeoutJobHandler>(FlowTimeoutJobHandler.HandlerName);
            options.AddHandler<TransitionJobHandler>(TransitionJobHandler.HandlerName);
            options.AddHandler<TransitionTimerJobHandler>(TransitionTimerJobHandler.HandlerName);
            options.AddHandler<LongPollAckTimeoutJobHandler>(LongPollAckTimeoutJobHandler.HandlerName);
            options.AddHandler<StateNotifyJobHandler>(StateNotifyJobHandler.HandlerName);
            
            // Bind the tunables (Schema, MaxRetryCount, RetryBaseDelay, ArmingInterval,
            // ArmingBatchSize, VisibilityTimeout) from configuration. Absent keys keep the
            // BackgroundJobOptions defaults; the registered handlers are not affected.
            configuration.GetSection(BackgroundJobConfigurationSection).Bind(options);
        }, withHostedService: withHostedService);

        services.AddDaprJobScheduler();

        // Dedicated domain databases: arm and claim each database's jobs (no-op with one database).
        services.FanOutBackgroundJobsPerDomainDatabase();

        return services;
    }

    public static IServiceCollection AppMapper(this IServiceCollection services)
    {
        services.AddAetherMapperlyMapper(
        [
            typeof(WorkflowApiBaseServiceCollectionExtensions), // HttpApi.Shared
            typeof(WorkflowDomainModuleServiceCollectionExtensions), // Domain
            typeof(WorkflowApplicationModuleServiceCollectionExtensions) // Application
        ]);
        return services;
    }

    /// <param name="verifyActivitySources">
    /// Whether this host is expected to carry the full ActivitySource catalogue. False only for the
    /// DbMigrator, which runs EF migrations and exits: it emits none of the runtime's spans, so its
    /// (correct) minimal source list would otherwise produce a twelve-name warning on every deploy —
    /// and a check that cries wolf on a healthy deployment stops being read on an unhealthy one.
    /// </param>
    public static IServiceCollection AddTelemetry(
        this IServiceCollection services,
        IConfiguration configuration,
        bool verifyActivitySources = true)
    {
        // Reads the MERGED configuration at startup and warns when a source every host must carry is
        // absent. The repository-level guard cannot see a deployment override, and this failure is
        // otherwise completely silent — StartActivity just returns null.
        if (verifyActivitySources)
            services.AddHostedService<BBT.Workflow.Telemetry.ActivitySourceRegistrationCheck>();

        // The RequestIdLogProcessor runs after Aether's header enricher and before the exporter,
        // stamping the originating request id on every log record of every service — including
        // paths with no HttpContext, where the enricher is silent. See the processor's remarks
        // for why the header enricher cannot be the source of this field.
        services.AddAetherTelemetry(configuration, configure: builder =>
            builder
                .ConfigureLogging((_, logging) =>
                    logging.AddProcessor(serviceProvider =>
                        new RequestIdLogProcessor(serviceProvider.GetRequiredService<ICorrelationIdProvider>())))
                // Span counterpart, so a trace filters on the same x_request_id value as the logs.
                .ConfigureTracing((_, tracing) =>
                {
                    tracing
                        // Aether registers AspNetCore + HttpClient instrumentation, but nothing for
                        // gRPC. Grpc.Net.Client — which every Dapr.Client call goes through — creates
                        // its own activity regardless, and the System.Net.Http span for the HTTP/2
                        // request nests under it. Unexported, that activity leaves a hole: the
                        // HttpClient span names a parent no backend ever saw, and Elastic APM
                        // re-parents such a span to the trace root, detaching it from the pipeline
                        // that issued the call. Registering the instrumentation exports the parent
                        // and closes the hole; this is the same failure mode Business-mode span
                        // filtering causes, documented on PipelineStepActivityHelper.
                        .AddGrpcClientInstrumentation()
                        // The pipeline's own spans say how long a DB region took (Instance.Load,
                        // Instance.AppendData, Uow.Commit) but not which command spent it. One span
                        // per EF Core command closes that: a slow load is then readable as the query
                        // it actually ran, and an N+1 shows up as N sibling spans rather than as one
                        // wide parent.
                        //
                        // The query TEXT is emitted unconditionally in this version (the old
                        // SetDbStatementForText toggle is gone), and the part that would actually
                        // carry business data — parameter VALUES — stays behind
                        // OTEL_DOTNET_EXPERIMENTAL_EFCORE_ENABLE_TRACE_DB_QUERY_PARAMETERS, false
                        // unless set. Text with `@p0` placeholders is what makes the span readable,
                        // so there is nothing to gate here.
                        //
                        // The DisplayName is renamed because the default is the database name: a
                        // transition showed fifteen sibling spans all called `Aether_WorkflowDb`,
                        // which says how many commands ran and nothing about what they were. Naming
                        // the verb makes a write stand out among reads at a glance, and follows the
                        // same rule as the rest of this branch's spans — subject in the name, detail
                        // in the tags, where the full statement already sits.
                        .AddEntityFrameworkCoreInstrumentation(options =>
                            options.EnrichWithIDbCommand = static (activity, command) =>
                            {
                                var verb = DescribeSqlVerb(command.CommandText);
                                activity.DisplayName = $"Db.{verb}";
                                activity.SetTag(BBT.Workflow.Logging.TelemetryConstants.TagNames.DbSystemName, "postgresql");
                                activity.SetTag(BBT.Workflow.Logging.TelemetryConstants.TagNames.DbOperationName, verb);
                            })
                        .AddProcessor(serviceProvider =>
                            new RequestIdSpanProcessor(serviceProvider.GetRequiredService<ICorrelationIdProvider>()));

                    // Worker hosts only: see IdlePollSpanProcessor. Other hosts have no idle poll
                    // loop, so the processor would only add a per-span branch for nothing.
                    if (configuration.GetValue("Telemetry:Tracing:DropRootDbSpans", false))
                    {
                        tracing.AddProcessor(new IdlePollSpanProcessor());
                    }
                }));
        return services;
    }

    /// <summary>
    /// Reduces a SQL command to the verb that names it, for use as an EF Core span's DisplayName.
    /// </summary>
    /// <remarks>
    /// Deliberately the first token and nothing more: anything that tried to name the table would
    /// have to parse SQL, and a span name is not worth a parser. Only the verbs EF Core actually
    /// issues are recognized; anything else — a transaction statement, a provider probe, a leading
    /// comment or hint — reports <c>Query</c> rather than being guessed at, because the full
    /// statement is already on the span as a tag for the cases where the verb is not enough.
    /// </remarks>
    /// <param name="commandText">The command text EF Core is about to execute; may be null or empty.</param>
    /// <returns>An uppercase SQL verb, or <c>Query</c> when it cannot be determined.</returns>
    private static string DescribeSqlVerb(string? commandText)
    {
        if (string.IsNullOrWhiteSpace(commandText))
            return "Query";

        var text = commandText.AsSpan().TrimStart();

        var end = text.IndexOfAny(' ', '\r', '\n');
        var verb = end < 0 ? text : text[..end];

        return verb switch
        {
            _ when verb.Equals("SELECT", StringComparison.OrdinalIgnoreCase) => "SELECT",
            _ when verb.Equals("INSERT", StringComparison.OrdinalIgnoreCase) => "INSERT",
            _ when verb.Equals("UPDATE", StringComparison.OrdinalIgnoreCase) => "UPDATE",
            _ when verb.Equals("DELETE", StringComparison.OrdinalIgnoreCase) => "DELETE",
            _ when verb.Equals("MERGE", StringComparison.OrdinalIgnoreCase) => "MERGE",
            _ => "Query"
        };
    }

    /// <summary>Configuration key choosing the platform's own distributed cache: <c>redis</c> (default) or <c>dapr</c> (deprecated).</summary>
    public const string DistributedCacheProviderKey = "DistributedCache:Provider";

    /// <summary>Configuration key choosing the platform's own distributed lock: <c>redis</c> (default) or <c>dapr</c> (deprecated).</summary>
    public const string DistributedLockProviderKey = "DistributedLock:Provider";

    private const string DaprProvider = "dapr";
    private const string RedisProvider = "redis";
    private const string PostgresProvider = "postgres";

    /// <summary>
    /// Registers the platform's own <c>IDistributedCacheService</c> — component cache, generation
    /// stamps, instance function caches, discovery, idempotency, file staging. <c>DistributedCache:Provider</c>
    /// picks the store: <c>redis</c> (default — native StackExchange.Redis connection from the <c>Redis</c>
    /// section) or <c>dapr</c> (deprecated — the <c>DAPR_STATE_STORE_NAME</c> component).
    /// <para>
    /// Domain-facing caches are NOT affected: the State Store task, the CacheAside task and a function's
    /// <c>cache</c> block keep going through the Dapr state store they name — the domain writes their
    /// generation stamps with its own State Store tasks, so they must share one store.
    /// </para>
    /// <para>
    /// Every host and worker of a domain must use the same provider: invalidation written through one
    /// store is invisible to a reader on the other.
    /// </para>
    /// </summary>
    public static IServiceCollection AddDistributedCache(this IServiceCollection services, IConfiguration configuration)
    {
        if (ResolveSystemProvider(configuration, DistributedCacheProviderKey) == RedisProvider)
        {
            services.AddNativeRedisConnection(configuration);
            services.AddRedisDistributedCache();
            BBT.Workflow.Caching.CacheActivityHelper.SystemStore = BBT.Workflow.Caching.CacheActivityHelper.StoreRedis;
            return services;
        }

        services.AddDaprDistributedCache(configuration["DAPR_STATE_STORE_NAME"]!);
        BBT.Workflow.Caching.CacheActivityHelper.SystemStore = BBT.Workflow.Caching.CacheActivityHelper.StoreDapr;
        return services;
    }

    /// <summary>
    /// Registers the platform's own <c>IDistributedLockService</c> (status lock, transition lock scope,
    /// discovery refresh, schema migration) and the transition resource lock.
    /// <c>DistributedLock:Provider</c> picks <c>redis</c> (default) or <c>dapr</c> (deprecated); the resource lock follows
    /// it unless <c>ResourceLock:Provider</c> names its own store.
    /// </summary>
    public static IServiceCollection AddDistributedLock(this IServiceCollection services, IConfiguration configuration)
    {
        var lockStoreName = configuration["DAPR_LOCK_STORE_NAME"]!;
        var systemProvider = ResolveSystemProvider(configuration, DistributedLockProviderKey);

        if (systemProvider == RedisProvider)
        {
            services.AddNativeRedisConnection(configuration);
            services.AddRedisDistributedLock();
        }
        else
        {
            services.AddDaprDistributedLock(lockStoreName);
        }

        services.AddSingleton<
            BBT.Workflow.Infrastructure.Execution.Locks.IPostgreSqlDistributedLockService,
            BBT.Workflow.Infrastructure.Execution.Locks.NpgsqlDistributedLockService>();

        services.AddResourceLock(configuration, lockStoreName);
        return services;
    }

    /// <summary>
    /// Registers one shared <see cref="StackExchange.Redis.IConnectionMultiplexer"/> from the Aether
    /// <c>Redis</c> section, once, however many native providers ask for it.
    /// </summary>
    private static void AddNativeRedisConnection(this IServiceCollection services, IConfiguration configuration)
    {
        if (services.Any(d => d.ServiceType == typeof(StackExchange.Redis.IConnectionMultiplexer)))
        {
            return;
        }

        // Fail at startup, not on the first cache read: without an endpoint the multiplexer would
        // connect to nothing and every cache read and lock acquire would fail at runtime instead.
        if (!HasRedisEndpoint(configuration.GetSection("Redis")))
        {
            throw new InvalidOperationException(
                "No Redis endpoint is configured. The platform's own cache and locks use native Redis by " +
                $"default ({DistributedCacheProviderKey} / {DistributedLockProviderKey} unset or 'redis'): set " +
                "Redis:Mode with Redis:Standalone:EndPoints, Redis:Cluster:EndPoints or Redis:Sentinel:Sentinels " +
                $"(env Redis__Standalone__EndPoints__0=host:port), or set both providers to the deprecated '{DaprProvider}'.");
        }

        services.AddRedis();
    }

    /// <summary>
    /// Reads a system provider key; unset means <c>redis</c>, <c>dapr</c> is the deprecated opt-out, an
    /// unknown value fails fast.
    /// </summary>
    private static string ResolveSystemProvider(IConfiguration configuration, string key)
    {
        var provider = configuration[key];
        if (string.IsNullOrWhiteSpace(provider) || string.Equals(provider, RedisProvider, StringComparison.OrdinalIgnoreCase))
        {
            return RedisProvider;
        }

        if (string.Equals(provider, DaprProvider, StringComparison.OrdinalIgnoreCase))
        {
            return DaprProvider;
        }

        // A typo must not silently pick a store the operator did not ask for.
        throw new InvalidOperationException(
            $"Unknown {key} '{provider}'. Supported values are 'redis' (default) and 'dapr' (deprecated).");
    }

    /// <summary>True when the Aether <c>Redis</c> section names at least one endpoint for its mode.</summary>
    private static bool HasRedisEndpoint(IConfigurationSection redis)
    {
        var mode = redis["Mode"];
        var list = string.IsNullOrWhiteSpace(mode)
            ? "Standalone:EndPoints"
            : mode.ToUpperInvariant() switch
            {
                "STANDALONE" => "Standalone:EndPoints",
                "CLUSTER" => "Cluster:EndPoints",
                "SENTINEL" => "Sentinel:Sentinels",
                _ => null,
            };

        // An unknown mode is left to Aether's AddRedis, which names the mode it rejects.
        return list is null
            || redis.GetSection(list).GetChildren().Any(e => !string.IsNullOrWhiteSpace(e.Value));
    }

    /// <summary>
    /// Registers request-scoped transition lock scope and busy marker services.
    /// </summary>
    public static IServiceCollection AddTransitionLockScope(this IServiceCollection services)
    {
        services.AddScoped<BBT.Workflow.Execution.Pipeline.ITransitionLockScopeFactory,
            BBT.Workflow.Infrastructure.Execution.Locks.TransitionLockScopeFactory>();
        services.AddScoped<BBT.Workflow.Execution.Pipeline.IInstanceStatusLock,
            BBT.Workflow.Infrastructure.Execution.Locks.InstanceStatusLock>();
        return services;
    }

    /// <summary>
    /// Registers the transition-level resource lock store. <c>ResourceLock:Provider</c> picks the
    /// implementation: <c>dapr</c>, <c>redis</c> (native) or <c>postgres</c>. Unset, it follows the system
    /// lock provider (<c>DistributedLock:Provider</c>, default <c>redis</c>).
    /// <para>
    /// The Postgres and native Redis stores can RENEW a held lock. The Dapr Redis component uses
    /// <c>SET NX</c> and rejects a re-acquire even from the owner, so <c>Extend</c> there cannot work
    /// while the lock is held — a protected section longer than its TTL loses the lock mid-flight.
    /// </para>
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">Reads <c>ResourceLock:Provider</c>, <c>DistributedLock:Provider</c> and the provider's connection settings.</param>
    /// <param name="lockStoreName">Dapr lock store component name, used by the Dapr provider.</param>
    public static IServiceCollection AddResourceLock(
        this IServiceCollection services, IConfiguration configuration, string lockStoreName)
    {
        var provider = configuration["ResourceLock:Provider"];

        // A typo must not silently downgrade the store. "postgress" would otherwise fall through to
        // Dapr, where Extend cannot work — the one capability the setting exists to turn on — and the
        // only symptom would be locks quietly lost mid-flight under load.
        if (string.IsNullOrWhiteSpace(provider))
        {
            provider = ResolveSystemProvider(configuration, DistributedLockProviderKey);
        }
        else if (!string.Equals(provider, PostgresProvider, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(provider, DaprProvider, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(provider, RedisProvider, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Unknown ResourceLock:Provider '{provider}'. Supported values are 'dapr', 'redis' and 'postgres'; unset follows {DistributedLockProviderKey}.");
        }

        if (string.Equals(provider, PostgresProvider, StringComparison.OrdinalIgnoreCase))
        {
            var connectionString = configuration.GetConnectionString("Default")
                ?? throw new InvalidOperationException(
                    "ConnectionStrings:Default is required when ResourceLock:Provider is 'postgres'.");

            services.AddScoped<BBT.Workflow.Execution.IResourceLockService>(sp =>
                new BBT.Workflow.Infrastructure.Execution.ResourceLock.NpgsqlResourceLockService(
                    connectionString,
                    sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<
                        BBT.Workflow.Infrastructure.Execution.ResourceLock.NpgsqlResourceLockService>>()));
            return services;
        }

        if (string.Equals(provider, RedisProvider, StringComparison.OrdinalIgnoreCase))
        {
            services.AddNativeRedisConnection(configuration);
            services.AddScoped<BBT.Workflow.Execution.IResourceLockService,
                BBT.Workflow.Infrastructure.Execution.ResourceLock.RedisResourceLockService>();
            return services;
        }

        services.AddScoped<BBT.Workflow.Execution.IResourceLockService>(sp =>
            new BBT.Workflow.Infrastructure.Execution.ResourceLock.DaprResourceLockService(
                sp.GetRequiredService<Dapr.Client.DaprClient>(),
                lockStoreName,
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<
                    BBT.Workflow.Infrastructure.Execution.ResourceLock.DaprResourceLockService>>()));
        return services;
    }

    /// <summary>
    /// Dapr-only registration, kept so a caller outside this repository still compiles. Equivalent to
    /// the <see cref="IConfiguration"/> overload with no <c>ResourceLock:Provider</c> set.
    /// </summary>
    [Obsolete("Use AddResourceLock(services, configuration, lockStoreName); this overload cannot select the Postgres lease provider.")]
    public static IServiceCollection AddResourceLock(this IServiceCollection services, string lockStoreName)
        => services.AddResourceLock(new ConfigurationBuilder().Build(), lockStoreName);

    public static IServiceCollection AddEventBus(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddEventBusWithHooks(options => WorkflowEventBusConfiguration.Apply(options, configuration));
        return services;
    }

    public static IServiceCollection AddExceptionHandling(this IServiceCollection services)
    {
        // Configure Aether's error code to HTTP status code mapping
        // This is the central place for all error code mappings in the application
        // Both exception handling and Result pattern use this configuration
        services.Configure<AetherExceptionHttpStatusCodeOptions>(opt =>
        {
            // General errors
            opt.Map(WorkflowErrorCodes.Locked, HttpStatusCode.Conflict);
            opt.Map(WorkflowErrorCodes.ValidationErrors, HttpStatusCode.BadRequest);

            // Instance errors
            opt.Map(WorkflowErrorCodes.NotFoundDomain, HttpStatusCode.BadRequest);
            opt.Map(WorkflowErrorCodes.ConflictWorkflow, HttpStatusCode.Conflict);
            // Subflow terminal-outcome lock contention is expected & retryable, not an internal
            // error. 503 is transient (TransientHttpStatus) so the inbox relay redelivers.
            opt.Map(WorkflowErrorCodes.SubflowTerminalLockNotAcquired, HttpStatusCode.ServiceUnavailable);
            opt.Map(WorkflowErrorCodes.InstanceBusy, HttpStatusCode.Conflict);
            // InstanceData write funnel: FOR UPDATE lock wait exceeded → caller-retryable
            // conflict; statement cancelled by statement_timeout → transient (retried by relays).
            opt.Map(WorkflowErrorCodes.InstanceDataLockTimeout, HttpStatusCode.Conflict);
            opt.Map(WorkflowErrorCodes.InstanceDataWriteTimeout, HttpStatusCode.ServiceUnavailable);
            // x-encryption "encrypt": a missing key or unresolvable schema is transient (503, relays
            // retry); a reserved-prefix value is the caller's error.
            opt.Map(WorkflowErrorCodes.EncryptionKeyUnavailable, HttpStatusCode.ServiceUnavailable);
            opt.Map(WorkflowErrorCodes.EncryptionSchemaUnavailable, HttpStatusCode.ServiceUnavailable);
            opt.Map(WorkflowErrorCodes.EncryptedValueReserved, HttpStatusCode.BadRequest);
            // JSON Patch input (vnext#1233): a malformed or refused document is the caller's error, an operation that does
            // not fit the current data a conflict, a JSON Patch media type sent to a merge transition 415.
            opt.Map(WorkflowErrorCodes.JsonPatchInvalid, HttpStatusCode.BadRequest);
            opt.Map(WorkflowErrorCodes.JsonPatchConflict, HttpStatusCode.Conflict);
            opt.Map(WorkflowErrorCodes.JsonPatchProtectedField, HttpStatusCode.BadRequest);
            opt.Map(WorkflowErrorCodes.JsonPatchMediaNotSupported, HttpStatusCode.UnsupportedMediaType);
            opt.Map(WorkflowErrorCodes.JsonPatchInputDisabled, HttpStatusCode.BadRequest);
            opt.Map(WorkflowErrorCodes.JsonPatchBodyRequired, HttpStatusCode.BadRequest);
            opt.Map(WorkflowErrorCodes.JsonPatchSchemaUnavailable, HttpStatusCode.ServiceUnavailable);
            opt.Map(WorkflowErrorCodes.JsonPatchApplyFailed, HttpStatusCode.ServiceUnavailable);
            // x-storage file offload: binding failure is transient (503); a malformed node is the caller's error.
            opt.Map(WorkflowErrorCodes.FileStoreUnavailable, HttpStatusCode.ServiceUnavailable);
            // Rule-based selection that read the caller's roles while the role provider was down: transient.
            opt.Map(WorkflowErrorCodes.CallerRolesUnavailable, HttpStatusCode.ServiceUnavailable);
            opt.Map(WorkflowErrorCodes.FileReferenceInvalid, HttpStatusCode.BadRequest);
            opt.Map(WorkflowErrorCodes.FileNotFound, HttpStatusCode.NotFound);
            opt.Map(WorkflowErrorCodes.FileSchemaUnavailable, HttpStatusCode.ServiceUnavailable);
            // flow default version: above the activation ceiling is 404, a broken pointer is a 409
            // configuration conflict, an unreadable registry is transient (503).
            opt.Map(WorkflowErrorCodes.FlowVersionNotActivated, HttpStatusCode.NotFound);
            opt.Map(WorkflowErrorCodes.FlowDefaultVersionInvalid, HttpStatusCode.Conflict);
            opt.Map(WorkflowErrorCodes.VersionRegistryUnavailable, HttpStatusCode.ServiceUnavailable);
            // history: none (vnext#1006): an ineligible SubFlow child is the author's error; retry is
            // a conflict with the flow's declared mode.
            opt.Map(WorkflowErrorCodes.HistoryNoneSubFlowChildNotEligible, HttpStatusCode.BadRequest);
            opt.Map(WorkflowErrorCodes.HistoryNoneRetryNotSupported, HttpStatusCode.Conflict);
            // A filter/sort/groupBy the master schema refuses (x-filterOperators, x-sortable, and every
            // x-encryption "encrypt" path) is the caller's error. It surfaced as 500 before.
            opt.Map(WorkflowErrorCodes.SchemaFilterValidation, HttpStatusCode.BadRequest);
            // A filter that passed the boundary validator but could not be compiled into SQL (a
            // non-Guid `id`, `createdAt eq "notadate"`, a fail-closed builder guard). The list returns
            // it Validation-prefixed; this row covers a FilterCompilationException (a UserFriendlyException)
            // that escapes as an exception, which Aether re-prefixes as Failure — a 500 without it (#1080).
            opt.Map(WorkflowErrorCodes.InstanceFilterInvalid, HttpStatusCode.BadRequest);
            opt.Map(WorkflowErrorCodes.RuntimeSchemaInvalidState, HttpStatusCode.BadRequest);
            opt.Map(WorkflowErrorCodes.TransitionLocked, HttpStatusCode.Conflict);
            opt.Map(WorkflowErrorCodes.AutoTransitionConditionNotMet, HttpStatusCode.BadRequest);
            opt.Map(WorkflowErrorCodes.UnauthorizedTransition, HttpStatusCode.Forbidden);
            opt.Map(WorkflowErrorCodes.AuthorizationRoleDenied, HttpStatusCode.Forbidden);
            opt.Map(WorkflowErrorCodes.AuthorizeRequiresExactlyOneTarget, HttpStatusCode.BadRequest);
            opt.Map(WorkflowErrorCodes.AuthorizeQueryRolesRequiresInstance, HttpStatusCode.BadRequest);
            opt.Map(WorkflowErrorCodes.InvalidState, HttpStatusCode.BadRequest);
            opt.Map(WorkflowErrorCodes.NotFoundTransition, HttpStatusCode.NotFound);
            opt.Map(WorkflowErrorCodes.NotFoundInitialState, HttpStatusCode.NotFound);
            opt.Map(WorkflowErrorCodes.NotFoundWorkflow, HttpStatusCode.NotFound);

            // Execution errors
            opt.Map(WorkflowErrorCodes.ExecutionStepFailed, HttpStatusCode.BadRequest);
            opt.Map(WorkflowErrorCodes.ResourceLockConflict, HttpStatusCode.Conflict);
            opt.Map(WorkflowErrorCodes.ResourceLockRejected, HttpStatusCode.Conflict);

            // Task errors
            opt.Map(WorkflowErrorCodes.TaskContextCreation, HttpStatusCode.InternalServerError);
            opt.Map(WorkflowErrorCodes.TaskExecution, HttpStatusCode.InternalServerError);
        });
        return services;
    }

    public static IServiceCollection AddRuntimeMiddleware(this IServiceCollection services)
    {
        services.AddScoped<WorkflowRuntimeMiddleware>();
        services.AddScoped<DomainResolutionMiddleware>();

        return services;
    }

    public static IServiceCollection AddHeaderService(this IServiceCollection services)
    {
        services.AddScoped<ResponseHeaderFilter>();
        services.AddScoped<IHeaderService, HttpContextHeaderService>();
        services
            .AddScoped<BBT.Workflow.Languages.ICurrentLanguage, BBT.Workflow.Languages.HttpContextCurrentLanguage>();
        services
            .ReplaceSchemaResolver<HeaderSchemaResolutionStrategy, WorkflowHeaderSchemaResolutionStrategy>();

        return services;
    }
}
