using BBT.Aether.Application;
using BBT.Aether.Results;

namespace BBT.Workflow.Definitions;

/// <summary>
/// Administrative service interface for workflow management operations.
/// All methods return Result types following Railway pattern - no exceptions for domain errors.
/// </summary>
public interface IDefinitionAppService : IApplicationService
{
    /// <summary>
    /// Publishes a workflow definition to the system.
    /// </summary>
    /// <param name="input">The publish input containing workflow definition, key, flow, version and optional data</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation</param>
    /// <returns>Result indicating success or failure with appropriate error</returns>
    /// <remarks>
    /// Validates the workflow schema, creates or updates workflow instances,
    /// handles versioning, and processes additional data if provided.
    /// Returns Result.Fail when schema is invalid, validation fails, or version already exists.
    /// </remarks>
    Task<Result> PublishAsync(PublishInput input, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes several components as one unit: every item is validated first, then all of them are
    /// written in a single transaction, then cast into the cache. If one item is invalid, or its version
    /// is already published, nothing is written.
    /// </summary>
    /// <param name="domain">The domain every item belongs to.</param>
    /// <param name="items">The components to publish; each carries an exact version, as for <see cref="PublishAsync"/>. Seed <c>data</c> is not supported here.</param>
    /// <param name="withinTransaction">
    /// Optional work that must commit or roll back with the batch (the git push record). It receives the
    /// service provider of the transaction's scope and runs after every item is written; a failed result
    /// rolls the whole batch back.
    /// </param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation</param>
    /// <returns>Success, or the first failure: a validation error listing every invalid component, or a conflict.</returns>
    Task<Result> PublishBatchAsync(
        string domain,
        IReadOnlyList<PublishInput> items,
        Func<IServiceProvider, CancellationToken, Task<Result>>? withinTransaction = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Invalidates cache for a specific workflow instance.
    /// </summary>
    /// <param name="input">The invalidate cache input containing flow, key, version and domain information</param>
    /// <param name="cancellationToken">Cancellation token to cancel the operation</param>
    /// <returns>Result indicating success or failure with appropriate error</returns>
    /// <remarks>
    /// Finds the specified workflow instance and processes it through the cast processor.
    /// Returns Result.Fail when schema is invalid or entity is not found.
    /// </remarks>
    Task<Result> InvalidateCacheAsync(InvalidateCacheInput input, CancellationToken cancellationToken = default);
}