using BBT.Aether.Domain.EntityFrameworkCore;
using BBT.Aether.Uow;
using BBT.Workflow.Data;
using BBT.Workflow.Definitions;
using Microsoft.EntityFrameworkCore;

namespace BBT.Workflow.Instances;

/// <summary>
/// Entity Framework Core implementation of the IInstanceCorrelationRepository interface.
/// This repository provides data access operations for managing workflow instance correlations
/// using Entity Framework Core and PostgreSQL.
/// </summary>
/// <param name="dbContext">The workflow database context for data operations.</param>
/// <param name="serviceProvider">Service provider for dependency injection.</param>
public sealed class EfCoreInstanceCorrelationRepository(
    IAetherDbContextProvider<WorkflowDbContext> dbContext,
    IServiceProvider serviceProvider)
    : EfCoreRepository<WorkflowDbContext, InstanceCorrelation, Guid>(dbContext, serviceProvider),
        IInstanceCorrelationRepository
{
    /// <inheritdoc />
    public async Task<List<InstanceCorrelation>> GetUnsettledEndedSubProcessesAsync(
        Guid parentInstanceId,
        CancellationToken cancellationToken = default)
    {
        return await (await GetDbSetAsync())
            .AsNoTracking()
            .Where(c => c.ParentInstanceId == parentInstanceId
                        && c.SubFlowType == SubFlowType.SubProcess
                        && c.IsCompleted
                        && c.SettledAt == null)
            .OrderBy(c => c.CompletedAt)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<List<InstanceCorrelation>> GetByParentAsync(
        Guid parentInstanceId,
        CancellationToken cancellationToken = default)
    {
        return await (await GetDbSetAsync())
            .AsNoTracking()
            .Where(c => c.ParentInstanceId == parentInstanceId)
            .OrderBy(c => c.ParentState)
            .ThenBy(c => c.CompletedAt)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<List<InstanceCorrelation>> GetByParentsAsync(
        IReadOnlyCollection<Guid> parentInstanceIds,
        CancellationToken cancellationToken = default)
    {
        if (parentInstanceIds.Count == 0)
        {
            return [];
        }

        // Distinct because a caller assembling a level may legitimately hold the same parent twice
        // (two correlations of one parent were grouped separately upstream), and a duplicated id in
        // the IN list would duplicate every one of that parent's rows in the answer.
        var ids = parentInstanceIds.Distinct().ToArray();

        return await (await GetDbSetAsync())
            .AsNoTracking()
            .Where(c => ids.Contains(c.ParentInstanceId))
            // ParentInstanceId leads so one level's rows arrive already clustered per parent; the
            // remaining two keys reproduce GetByParentAsync's order WITHIN a parent, so a batched
            // level and a per-node walk build the children in the same sequence.
            .OrderBy(c => c.ParentInstanceId)
            .ThenBy(c => c.ParentState)
            .ThenBy(c => c.CompletedAt)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<List<InstanceCorrelation>> GetActiveByParentAsync(
        Guid parentInstanceId,
        CancellationToken cancellationToken = default)
    {
        return await (await GetDbSetAsync())
            .AsNoTracking()
            .Where(c => c.ParentInstanceId == parentInstanceId && !c.IsCompleted)
            .ToListAsync(cancellationToken);
    }

     /// <inheritdoc />
    public async Task<bool> AnyActiveSubFlowByParentAsync(Guid parentInstanceId, CancellationToken cancellationToken = default)
    {
        return await (await GetDbSetAsync())
            .Where(c =>
                c.ParentInstanceId == parentInstanceId
                && !c.IsCompleted
                && c.SubFlowType == SubFlowType.SubFlow)
            .AnyAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<InstanceCorrelation?> FindActiveSubFlowByParentAsync(Guid parentInstanceId, CancellationToken cancellationToken = default)
    {
        return await (await GetDbSetAsync())
            .FirstOrDefaultAsync(c =>
                    c.ParentInstanceId == parentInstanceId
                    && !c.IsCompleted
                    && c.SubFlowType == SubFlowType.SubFlow,
                cancellationToken);
    }

    /// <inheritdoc />
    public async Task<InstanceCorrelation?> FindActiveSubFlowByParentAsReadOnlyAsync(
        Guid parentInstanceId,
        CancellationToken cancellationToken = default)
    {
        return await (await GetDbSetAsync())
            .AsNoTracking()
            .FirstOrDefaultAsync(c =>
                    c.ParentInstanceId == parentInstanceId
                    && !c.IsCompleted
                    && c.SubFlowType == SubFlowType.SubFlow,
                cancellationToken);
    }

    /// <inheritdoc />
    public async Task<InstanceCorrelation?> FindBySubInstanceIdAsync(
        Guid subInstanceId,
        CancellationToken cancellationToken = default)
    {
        return await (await GetDbSetAsync())
            .FirstOrDefaultAsync(c => c.SubFlowInstanceId == subInstanceId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<InstanceCorrelation?> FindBySubInstanceIdAsReadOnlyAsync(
        Guid subInstanceId,
        CancellationToken cancellationToken = default)
    {
        return await (await GetDbSetAsync())
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.SubFlowInstanceId == subInstanceId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> TryPinSubFlowVersionAsync(
        Guid correlationId,
        string resolvedVersion,
        CancellationToken cancellationToken = default)
    {
        var affected = await (await GetDbSetAsync())
            .Where(c => c.Id == correlationId)
            .ExecuteUpdateAsync(setters => setters
                    .SetProperty(c => c.SubFlowVersion, resolvedVersion)
                    .SetProperty(c => c.ModifiedAt, DateTime.UtcNow),
                cancellationToken);

        return affected == 1;
    }

    /// <inheritdoc />
    public async Task<bool> TryMarkSettledAsync(
        Guid subInstanceId,
        SubItemTerminalOutcome outcome,
        DateTime settledAt,
        CancellationToken cancellationToken = default)
    {
        var affected = await (await GetDbSetAsync())
            .Where(c => c.SubFlowInstanceId == subInstanceId
                        && c.IsCompleted
                        && c.TerminalOutcome == outcome
                        && c.SettledAt == null)
            .ExecuteUpdateAsync(setters => setters
                    .SetProperty(c => c.SettledAt, settledAt)
                    .SetProperty(c => c.ModifiedAt, DateTime.UtcNow),
                cancellationToken);

        return affected == 1;
    }
}
