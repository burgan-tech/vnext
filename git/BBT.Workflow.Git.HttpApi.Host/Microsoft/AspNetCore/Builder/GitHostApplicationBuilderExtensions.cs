using BBT.Workflow.Git;

namespace Microsoft.AspNetCore.Builder;

/// <summary>Request pipeline of the git host.</summary>
public static class GitHostApplicationBuilderExtensions
{
    /// <summary>
    /// Builds the pipeline. No response compression and no body logging: git negotiates its own
    /// encoding and streams packs.
    /// </summary>
    public static WebApplication UseGitHostModule(this WebApplication app)
    {
        app.UseAetherAmbientServiceProvider();
        app.UseAppVersion();
        if (app.Environment.IsDevelopment())
            app.UseDeveloperExceptionPage();

        app.UseExceptionHandler();
        app.UseRuntime();
        app.UseCorrelationId();
        app.UseSecurityHeaders();
        app.UseCurrentUser();
        app.UseRouting();
        app.UseDomainResolution();
        app.UseSchemaResolution();
        app.UseAetherUnitOfWork();
        app.MapGitEndpoints();
        app.MapAppHealthChecks();
        return app;
    }
}
