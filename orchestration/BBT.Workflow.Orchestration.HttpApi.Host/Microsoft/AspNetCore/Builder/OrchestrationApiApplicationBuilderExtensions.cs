
using BBT.Workflow.Logging;
using BBT.Workflow.Middlewares;

namespace Microsoft.AspNetCore.Builder;

/// <summary>
/// Application builder extensions specific to Orchestration API
/// </summary>
public static class OrchestrationApiApplicationBuilderExtensions
{
    /// <summary>
    /// Configures the Orchestration API application pipeline
    /// </summary>
    /// <param name="app">The web application</param>
    /// <returns>The web application for chaining</returns>
    public static WebApplication UseOrchestrationApiModule(this WebApplication app)
    {
        app.UseAetherAmbientServiceProvider();
        app.UseAppVersion();
        if (app.Environment.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }
        else
        {
            app.UseHsts();
        }
        app.UseExceptionHandler();
        // Before anything reads or logs request headers (UseCurrentUser, UseHttpBodyLogging) and before
        // any endpoint copies them into instance headers: the runtime-caller token never travels further.
        app.UseRuntimeCallerTokenStrip();
        app.UseAppResponseCompression();
        app.UseCloudEvents();
        app.MapSubscribeHandler();
        app.UseHttpsRedirection();
        app.UseRuntime();
        app.UseCorrelationId();
        app.UseParentInstanceIdEnrichment();
        app.UseSecurityHeaders();
        app.UseCurrentUser();
        app.UseRawRequestBodyBuffering();
        app.UseStaticFiles();
        app.UseAetherApiVersioning(
            useSwagger: !app.Environment.IsProduction(),
            useSwaggerUi: !app.Environment.IsProduction());
        app.UseRouting();
        app.UseMiddleware<DaprLocalDeliveryMiddleware>();
        app.UseDomainResolution();
        app.UseSchemaResolution();
        app.UseAetherUnitOfWork();
        app.UseHttpBodyLogging();
        app.WarnWhenBodyLoggingCoversTransientInput();
        app.MapControllers();
        app.UseDaprScheduledJobHandler();
        app.MapAppHealthChecks();
        
        app.EnsureDatabaseCreatedInDevelopment();
        app.Services.MigrateMessagingDbContext();
        return app;
    }

    /// <summary>
    /// transientInput (vnext#1237): the runtime takes a transition's transient fields out of the request after the HTTP
    /// body logging middleware has already logged the body. With request or response body logging on, that log is outside
    /// the guarantee — said once at startup, so an operator who turns it on is told.
    /// </summary>
    private static void WarnWhenBodyLoggingCoversTransientInput(this WebApplication app)
    {
        var requestBody = app.Configuration.GetValue<bool>("Telemetry:Logging:Body:EnableRequestBody");
        var responseBody = app.Configuration.GetValue<bool>("Telemetry:Logging:Body:EnableResponseBody");
        if (!requestBody && !responseBody)
            return;

        app.Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger("BBT.Workflow.TransientInput")
            .TransientInputNotCoveredByBodyLogging(requestBody, responseBody);
    }
}
 