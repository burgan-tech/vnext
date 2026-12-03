using BBT.Aether.Domain.EntityFrameworkCore;
using BBT.Aether.Domain.Services;
using BBT.Aether.Uow;
using BBT.Workflow.Data;
using BBT.Workflow.DataSink;
using BBT.Workflow.Definitions;
using Microsoft.EntityFrameworkCore;
using WorkflowTaskStatus = BBT.Workflow.Definitions.TaskStatus;

namespace BBT.Workflow.Instances;

/// <summary>
/// EF Core implementation of IInstanceTaskRepository.
/// </summary>
public class EfCoreInstanceTaskRepository(
    IAetherDbContextProvider<WorkflowDbContext> dbContext,
    IServiceProvider serviceProvider,
    IDataSinkManager dataSinkManager)
    : EfCoreRepository<WorkflowDbContext, InstanceTask, Guid>(dbContext, serviceProvider),
        IInstanceTaskRepository
{
    /// <summary>
    /// Inserts a new instance task and transfers to data sinks
    /// </summary>
    public override async Task<InstanceTask> InsertAsync(InstanceTask entity, bool autoSave = false, CancellationToken cancellationToken = default)
    {
        var result = await base.InsertAsync(entity, autoSave, cancellationToken);
        
        // Transfer to registered data sinks if any
        try
        {
            await dataSinkManager.HandleInsertAsync(result, cancellationToken);
        }
        catch (Exception ex)
        {
            // Log error but don't fail the main operation
            Console.WriteLine($"Failed to transfer instance task to data sinks: {ex.Message}");
        }
        
        return result;
    }

    /// <summary>
    /// Updates an instance task and transfers to data sinks
    /// </summary>
    public override async Task<InstanceTask> UpdateAsync(InstanceTask entity, bool autoSave = false, CancellationToken cancellationToken = default)
    {
        var result = await base.UpdateAsync(entity, autoSave, cancellationToken);
        
        // Transfer to registered data sinks if any
        try
        {
            await dataSinkManager.HandleUpdateAsync(result, cancellationToken);
        }
        catch (Exception ex)
        {
            // Log error but don't fail the main operation
            Console.WriteLine($"Failed to transfer instance task to data sinks: {ex.Message}");
        }
        
        return result;
    }

    /// <inheritdoc />
    public async Task<List<InstanceTask>> GetByTransitionIdAsync(
        Guid transitionId,
        CancellationToken cancellationToken = default)
    {
        var dbSet = await GetDbSetAsync();
        return await dbSet
            .AsNoTracking()
            .Where(t => t.TransitionId == transitionId)
            .OrderBy(t => t.StartedAt)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<List<InstanceTask>> GetByTransitionIdsAsync(
        IReadOnlyCollection<Guid> transitionIds,
        CancellationToken cancellationToken = default)
    {
        if (transitionIds.Count == 0)
        {
            return [];
        }

        var dbSet = await GetDbSetAsync();
        return await dbSet
            .AsNoTracking()
            .Where(t => transitionIds.Contains(t.TransitionId))
            .OrderBy(t => t.StartedAt)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<InstanceTask?> GetByIdAsReadOnlyAsync(
        Guid id,
        CancellationToken cancellationToken = default)
    {
        var dbSet = await GetDbSetAsync();
        return await dbSet
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
    }

    /// <inheritdoc />
    public async Task DeleteByTransitionIdAsync(
        Guid transitionId,
        CancellationToken cancellationToken = default)
    {
        await (await GetDbSetAsync())
            .Where(t => t.TransitionId == transitionId)
            .ExecuteDeleteAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<List<TaskExecutionStat>> GetTaskStatsAsync(
        DateTime? since = null,
        CancellationToken cancellationToken = default)
    {
        var dbSet = await GetDbSetAsync();
        var query = dbSet.AsNoTracking();

        // Bounds the aggregation's scan; served by IX_InstanceTasks_StartedAt_Brin (rows are
        // inserted in StartedAt order, so the BRIN range map stays tiny).
        if (since is { } lowerBound)
        {
            query = query.Where(t => t.StartedAt >= lowerBound);
        }

        var counts = await query
            .GroupBy(t => t.TaskId)
            .Select(g => new
            {
                TaskKey = g.Key,
                ExecutionCount = g.Count(),
                SuccessCount = g.Count(x => x.BusinessStatus == BusinessStatus.Success),
                FailureCount = g.Count(x => x.BusinessStatus == BusinessStatus.Failed)
            })
            .ToListAsync(cancellationToken);

        return counts.Select(c => new TaskExecutionStat(
            c.TaskKey,
            c.ExecutionCount,
            c.SuccessCount,
            c.FailureCount)).ToList();
    }

    /// <inheritdoc />
    public async Task<List<InstanceTaskRow>> GetByInstanceIdAsync(
        Guid instanceId,
        CancellationToken cancellationToken = default)
    {
        var context = await GetDbContextAsync();
        var rows = await (
            from task in context.InstanceTasks.AsNoTracking()
            join tr in context.InstanceTransitions.AsNoTracking()
                on task.TransitionId equals tr.Id
            where tr.InstanceId == instanceId
            orderby task.StartedAt
            select new
            {
                Task = task,
                TransitionKey = tr.TransitionId,
                tr.FromState,
                tr.ToState,
                tr.TriggerType
            }
        ).ToListAsync(cancellationToken);

        return rows.Select(r => new InstanceTaskRow(
            r.Task,
            r.TransitionKey,
            r.FromState,
            r.ToState,
            r.TriggerType
        )).ToList();
    }

    /// <inheritdoc />
    public async Task<List<InstanceTaskHistoryRow>> GetHistoryByInstanceIdAsync(
        Guid instanceId,
        CancellationToken cancellationToken = default)
    {
        var context = await GetDbContextAsync();

        // Column projection on purpose: the constructor arguments become the SELECT list, so the
        // jsonb payload columns are never read off disk for this endpoint. The Faulted-row Response
        // is the one exception, fetched through a CASE so only the small {"error": ...} objects of
        // faulted rows travel.
        return await (
            from task in context.InstanceTasks.AsNoTracking()
            join tr in context.InstanceTransitions.AsNoTracking()
                on task.TransitionId equals tr.Id
            where tr.InstanceId == instanceId
            orderby task.StartedAt, task.Id
            select new InstanceTaskHistoryRow(
                task.Id,
                task.TaskId,
                tr.TransitionId,
                tr.FromState,
                tr.ToState,
                tr.TriggerType,
                task.Status,
                task.BusinessStatus,
                task.StartedAt,
                task.FinishedAt,
                task.Duration,
                task.Status == WorkflowTaskStatus.Faulted ? task.Response.Json : null,
                task.TaskTrigger,
                task.Order)
        ).ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<InstanceTaskRef?> GetRefForInstanceAsync(
        Guid instanceId,
        Guid taskId,
        CancellationToken cancellationToken = default)
    {
        var context = await GetDbContextAsync();
        return await (
            from task in context.InstanceTasks.AsNoTracking()
            join tr in context.InstanceTransitions.AsNoTracking()
                on task.TransitionId equals tr.Id
            where task.Id == taskId && tr.InstanceId == instanceId
            select new InstanceTaskRef(task.Id, task.TaskId)
        ).FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<List<InstanceTaskMetricsRow>> GetMetricsRowsByTransitionIdsAsync(
        IReadOnlyCollection<Guid> transitionIds,
        CancellationToken cancellationToken = default)
    {
        if (transitionIds.Count == 0)
        {
            return [];
        }

        var dbSet = await GetDbSetAsync();

        // Column projection on purpose (same as GetHistoryByInstanceIdAsync): the constructor
        // arguments become the SELECT list, so the jsonb payload columns are never read off disk.
        // The Faulted-row Response is the one exception, fetched through a CASE so only the small
        // {"error": ...} objects of faulted rows travel.
        return await dbSet
            .AsNoTracking()
            .Where(t => transitionIds.Contains(t.TransitionId))
            .OrderBy(t => t.StartedAt)
            .ThenBy(t => t.Id)
            .Select(t => new InstanceTaskMetricsRow(
                t.Id,
                t.TransitionId,
                t.TaskId,
                t.TaskTrigger,
                t.Order,
                t.Status,
                t.BusinessStatus,
                t.StartedAt,
                t.FinishedAt,
                t.Duration,
                t.FaultedTaskId,
                t.Status == WorkflowTaskStatus.Faulted ? t.Response.Json : null))
            .ToListAsync(cancellationToken);
    }
}
