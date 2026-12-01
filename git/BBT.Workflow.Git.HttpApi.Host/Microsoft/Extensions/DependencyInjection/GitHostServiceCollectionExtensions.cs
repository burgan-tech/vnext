using BBT.Workflow.Git;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Service registration of the git host.</summary>
public static class GitHostServiceCollectionExtensions
{
    /// <summary>
    /// Registers the runtime modules the host publishes through (domain, application, infrastructure,
    /// database, component cache, locks) and the git services on top of them. The host runs no flows:
    /// no background jobs, no event bus subscriptions, no hosted pipeline services.
    /// </summary>
    public static IServiceCollection AddGitHostModule(this IServiceCollection services)
    {
        var configuration = services.GetConfiguration();

        services
            .AddDomainModule()
            .AddApplicationModule()
            .AddInfrastructureModule(configuration)
            .AddAspNetCoreModules(configuration)
            .AddResultResilience(configuration)
            .AddDaprClients()
            .AddEventBus(configuration)
            .AddDomainEventsInfrastructure()
            .AddInfrastructureRuntimeServices()
            .AddDbContext(configuration)
            .AppMapper()
            .AddTelemetry(configuration)
            .AddDistributedCache(configuration)
            .AddDistributedLock(configuration)
            .AddTransitionLockScope()
            .AddBackgroundJob()
            .AddExceptionHandling()
            .AddRuntimeMiddleware()
            .AddHeaderService()
            .AddAppHealthChecks()
            .AddRuntimeCallerIdentity(configuration, runsFlowScripts: false);

        services.Configure<GitHostOptions>(configuration.GetSection(GitHostOptions.SectionName));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<GitCli>();
        services.AddSingleton<GitRepositoryCache>();
        services.AddScoped<GitPushService>();
        return services;
    }
}
