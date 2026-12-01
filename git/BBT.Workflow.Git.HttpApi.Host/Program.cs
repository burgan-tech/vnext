using System.Diagnostics;
using BBT.Aether.AspNetCore.Dapr;
using BBT.Aether.AspNetCore.Threads;
using BBT.Workflow.HttpApi.Shared.Telemetry;
using Dapr.Client;
using Dapr.Extensions.Configuration;

ThreadPoolHelper.ConfigureThreadPool();

// PROCESS-GLOBAL MUTATION, must stay above WebApplication.CreateBuilder: see the Orchestration host's
// Program.cs and docs/runtime/dapr-invocation-transport.md.
DistributedContextPropagator.Current =
    new DuplicateTolerantTraceContextPropagator(DistributedContextPropagator.Current);

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.SetBasePath(Directory.GetCurrentDirectory());

if (builder.Configuration.GetValue<bool>("Vault:Enabled", false))
{
    var daprClient = new DaprClientBuilder().Build();
    await DaprCheckForSidecarHelper.CheckAsync(daprClient);
    builder.Configuration.AddDaprSecretStore(builder.Configuration["DAPR_SECRET_STORE_NAME"] ?? "vnext-secret", daprClient);
}

builder.Configuration.ApplyDatabaseConnectionDefaults("vnext-git");

builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    // A push carries a pack; the body limit that applies is Git:MaxPushBytes, enforced by the endpoint.
    options.Limits.MaxRequestBodySize = null;
});

builder.Services.AddGitHostModule();

var app = builder.Build();
app.UseGitHostModule();
await app.RunAsync();
