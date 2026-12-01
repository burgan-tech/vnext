using BBT.Aether.Results;
using BBT.Aether.Uow;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using BBT.Workflow.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BBT.Workflow.Caching;

/// <summary>
/// Implementation of ICacheBackend that uses IRuntimeService to load entities from the database.
/// This class provides the bridge between the cache layer and the runtime data access layer.
/// Infrastructure errors (database, connection) are allowed to throw exceptions per Railway Pattern guidelines.
/// <para>
/// Loads run in their OWN unit of work (<c>RequiresNew</c>, non-transactional): a cache miss can
/// fire from anywhere — including a parallel task branch — and the ambient (AsyncLocal) UnitOfWork
/// would otherwise hand this read the caller's shared DbContext, where a concurrent command means
/// "a second operation was started on this context instance".
/// </para>
/// </summary>
/// <typeparam name="T">The type of entity to load from the runtime backend</typeparam>
public sealed class RuntimeCacheBackend<T>(
    IServiceScopeFactory scopeFactory,
    ILogger<RuntimeCacheBackend<T>> logger)
    : ICacheBackend<T>
    where T : class, IDomainEntity, IReferenceSetter
{
    /// <summary>
    /// Runs a backend read inside a fresh scope + detached (RequiresNew) unit of work so the
    /// load never shares the caller's DbContext/connection.
    /// </summary>
    private async Task<TResult> RunDetachedAsync<TResult>(
        Func<IServiceProvider, Task<TResult>> body,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var uowManager = scope.ServiceProvider.GetRequiredService<IUnitOfWorkManager>();
        // Synchronous Begin on purpose, not BeginAsync: BeginAsync sets the ambient (AsyncLocal) unit of
        // work inside its own async state machine, so the assignment never flows back here and the
        // repository calls below would resolve the CALLER's DbContext again — the shared-context failure
        // this detached scope exists to prevent. Begin does no async work (Aether IUnitOfWorkManager.Begin).
        await using var uow = uowManager.Begin(new UnitOfWorkOptions // NOSONAR S6966: see above

        {
            Scope = UnitOfWorkScopeOption.RequiresNew,
            IsTransactional = false
        });

        var result = await body(scope.ServiceProvider);
        await uow.CommitAsync(cancellationToken);
        return result;
    }

    /// <inheritdoc />
    public Task<Result<T>> LoadAsync(
        string domain,
        string key,
        string? version,
        CancellationToken cancellationToken = default) => RunDetachedAsync(async services =>
    {
        var runtimeService = services.GetRequiredService<IRuntimeService>();
        var runtimeInfoProvider = services.GetRequiredService<IRuntimeInfoProvider>();

        runtimeInfoProvider.Check(domain);
        // RuntimeService stamps the current domain on what it loads; load as the requested one,
        // which differs from the caller's when a co-hosted domain's component is resolved.
        using var domainScope = runtimeInfoProvider.UseDomain(domain);

        // Infrastructure exceptions (DB, connection) will bubble up - this is expected per Railway Pattern
        
        // An exact version names one row: a single-row lookup, no version list.
        if (InstanceDataVersionComparer.IsExactVersion(version))
        {
            var entity = await runtimeService.GetAsync<T>(key, version!, cancellationToken);

            return entity is null
                ? Result<T>.Fail(CacheErrors.ItemNotFoundInBackend<T>(domain, key, version))
                : Result<T>.Ok(entity);
        }

        // For null/empty, major or minor version → resolved in the repository from the version
        // strings alone, then exactly one body is loaded.
        var resolved = await runtimeService.GetAsync<T>(
            key, version ?? InstanceDataVersionComparer.LatestKeyword, cancellationToken);

        return resolved is null
            ? Result<T>.Fail(CacheErrors.ItemNotFoundInBackend<T>(domain, key, version))
            : Result<T>.Ok(resolved);
    }, cancellationToken);

    /// <inheritdoc />
    public Task<Result<IReadOnlyList<string>>> LoadVersionsAsync(
        string domain,
        string key,
        CancellationToken cancellationToken = default) => RunDetachedAsync(async services =>
    {
        var runtimeService = services.GetRequiredService<IRuntimeService>();
        var runtimeInfoProvider = services.GetRequiredService<IRuntimeInfoProvider>();

        runtimeInfoProvider.Check(domain);
        // Read as the requested domain, which differs from the caller's for a co-hosted component.
        using (runtimeInfoProvider.UseDomain(domain))
        {
            var versions = await runtimeService.GetVersionsAsync<T>(key, cancellationToken);
            return Result<IReadOnlyList<string>>.Ok(versions);
        }
    }, cancellationToken);
}
