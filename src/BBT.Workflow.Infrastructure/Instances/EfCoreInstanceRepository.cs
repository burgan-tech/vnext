using System.Text.RegularExpressions;
using BBT.Workflow.Logging;
using System.Text;
using BBT.Workflow.ExceptionHandling;
using System.Diagnostics;
using System.Text.Json;
using BBT.Aether;
using BBT.Aether.Domain.EntityFrameworkCore;
using BBT.Aether.MultiSchema;
using BBT.Aether.Results;
using BBT.Aether.Users;
using BBT.Workflow.Data;
using BBT.Workflow.DataSink;
using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.GraphQL;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Filtering;
using BBT.Workflow.Infrastructure.Instances;
using BBT.Workflow.Runtime;
using BBT.Workflow.Security;
using BBT.Workflow.BackgroundJobs.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using BBT.Workflow.Definitions.Schemas;
namespace BBT.Workflow.Instances;

public sealed class EfCoreInstanceRepository(
    IAetherDbContextProvider<WorkflowDbContext> dbContext,
    IServiceProvider serviceProvider,
    IRuntimeInfoProvider runtimeInfoProvider,
    IDataSinkManager dataSinkManager,
     ICurrentSchema currentSchema,
    ISchemaValidator schemaValidator,
    IOptions<WorkflowExecutionOptions> executionOptions,
    ILogger<EfCoreInstanceRepository> logger,
    IOptionsMonitor<InstanceQueryOptions>? queryOptions = null)
    : EfCoreRepository<WorkflowDbContext, Instance, Guid>(dbContext, serviceProvider),
        IInstanceRepository
{
    private const string DefaultSchemaName = "public";
    private const string QueryPrepareSpan = "Instance.Query.Prepare";
    private const string QueryExecuteSpan = "Instance.Query.Execute";

    public override async Task<IQueryable<Instance>> WithDetailsAsync()
    {
        // Default (legacy) load pulls the full InstanceData history. With latest-only loading
        // enabled (WorkflowExecution:LatestOnlyInstanceLoading), only the IsLatest row is
        // included: the full-merge model makes it self-sufficient for pipeline merges, script
        // context and polling (it carries the complete state and is the row Instances.DataSequence
        // names). History-dependent callers must use
        // FindDataByVersionAsync / FindByIdentifierWithFullDataAsync — aggregates
        // materialized through the identifier finders are marked partially loaded and fail fast
        // on history reads. ChildCorrelations are always filtered to active-only.
        var query = await base.WithDetailsAsync();

        query = LatestOnlyLoading
            ? query.Include(i => i.DataList.Where(d => d.IsLatest))
            : query.Include(i => i.DataList);

        return query.Include(i => i.ChildCorrelations.Where(c => !c.IsCompleted));
    }

    private bool LatestOnlyLoading => executionOptions.Value.LatestOnlyInstanceLoading;

    /// <summary>
    /// Conditional data include for list/query paths: list consumers read only the latest
    /// version (full-merge model), so latest-only loading spares each listed instance its
    /// entire version history. History-reading flows use the dedicated full-history APIs.
    /// </summary>
    private IQueryable<Instance> IncludeListData(IQueryable<Instance> query) =>
        LatestOnlyLoading
            ? query.Include(i => i.DataList.Where(d => d.IsLatest))
            : query.Include(i => i.DataList);

    /// <summary>
    /// Stamps the latest-only marker on a materialized aggregate so history-dependent domain
    /// members fail fast instead of silently answering from a partial list.
    /// </summary>
    private Instance? MarkIfPartiallyLoaded(Instance? instance)
    {
        if (instance is not null && LatestOnlyLoading)
        {
            instance.MarkDataPartiallyLoaded();
        }

        return instance;
    }

    /// <summary>
    /// Stamps the latest-only marker on every instance in a list/paged result so a consumer
    /// (view/extension/script) that reaches for <c>DataList</c> / <c>FindData</c> /
    /// <c>GetVersionHistory</c> fails fast instead of reading a silently-incomplete history.
    /// No-op when latest-only loading is off. Fluent: returns the same list for inline use.
    /// </summary>
    private List<Instance> MarkListIfPartiallyLoaded(List<Instance> instances)
    {
        if (LatestOnlyLoading)
        {
            foreach (var instance in instances)
            {
                instance.MarkDataPartiallyLoaded();
            }
        }

        return instances;
    }

    /// <inheritdoc />
    public async Task<Instance?> FindByFilterAsync(
        InstanceFilter filter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);

        // Schema resolution can be influenced by request input (headers/route); strip quote
        // characters before interpolating into the quoted identifier, like the other raw-SQL sites.
        var schema = SanitizeIdentifier(currentSchema.Name ?? DefaultSchemaName);
        var builder = new InstanceFilterSqlBuilder();
        var whereClause = builder.BuildWhere(filter.Root);

        // First = base order; Last = base order reversed. Then take the top row.
        var effectiveDescending = filter.Selection == InstanceSelection.First
            ? filter.Order.Descending
            : !filter.Order.Descending;
        var orderClause = InstanceFilterSqlBuilder.BuildOrderBy(filter.Order.Field, effectiveDescending);

        // Join each instance to its latest data row so attribute (JSONB) predicates and instance-column
        // predicates can be evaluated together. SELECT s.* keeps the result mappable to Instance.
        var sql =
            $"SELECT s.* FROM \"{schema}\".\"Instances\" s " +
            $"LEFT JOIN \"{schema}\".\"InstancesData\" d ON d.\"InstanceId\" = s.\"Id\" AND d.\"IsLatest\" = true " +
            $"WHERE {whereClause} ORDER BY {orderClause} LIMIT 1";

        var dbSet = await GetDbSetAsync();
        return await dbSet
            .FromSqlRaw(sql, builder.Parameters.ToArray())
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Instance?> FindWithActiveSubFlowAsync(
        Guid instanceId,
        CancellationToken cancellationToken = default)
    {
        var dbSet = await GetDbSetAsync();
        return await dbSet
            .Include(i => i.ChildCorrelations
                .Where(c => !c.IsCompleted && c.SubFlowType == SubFlowType.SubFlow))
            .FirstOrDefaultAsync(i => i.Id == instanceId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Instance?> FindWithAllCorrelationsAsync(
        Guid instanceId,
        CancellationToken cancellationToken = default)
    {
        var dbSet = await GetDbSetAsync();
        return await dbSet
            .Include(i => i.ChildCorrelations)
            .FirstOrDefaultAsync(i => i.Id == instanceId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Instance?> FindWithAllCorrelationsAndDataAsync(
        Guid instanceId,
        CancellationToken cancellationToken = default)
    {
        var dbSet = await GetDbSetAsync();
        var instance = await IncludeListData(dbSet.AsQueryable())
            .Include(i => i.ChildCorrelations)
            .AsSplitQuery()
            .FirstOrDefaultAsync(i => i.Id == instanceId, cancellationToken);

        return MarkIfPartiallyLoaded(instance);
    }

    /// <inheritdoc />
    public async Task LoadActiveIncidentsAsync(Instance instance, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(instance);

        if (!instance.HasActiveIncident)
        {
            // Nothing unresolved to fetch — the flag is authoritative, so no query is issued.
            instance.MarkIncidentsLoaded();
            return;
        }

        if (instance.IncidentsLoaded)
            return;

        var context = await GetDbContextAsync();
        var entry = context.Entry(instance);

        if (entry.State != EntityState.Detached)
        {
            // Tracked aggregate: load through the change tracker so fixup fills the backing field and
            // a later Resolve() on one of these rows is persisted by the next SaveChanges.
            await entry.Collection(nameof(Instance.Incidents))
                .Query()
                .Cast<InstanceIncident>()
                .Where(i => !i.IsResolved)
                .OrderBy(i => i.CreatedAt)
                .ThenBy(i => i.Id)
                .LoadAsync(cancellationToken);

            instance.MarkIncidentsLoaded();
            return;
        }

        // No-tracking aggregate (state function, GET, monitor, script context): read the rows
        // no-tracking too and hand them to the aggregate.
        var active = await context.Set<InstanceIncident>()
            .AsNoTracking()
            .Where(i => i.InstanceId == instance.Id && !i.IsResolved)
            .OrderBy(i => i.CreatedAt)
            .ThenBy(i => i.Id)
            .ToListAsync(cancellationToken);

        instance.AcceptLoadedIncidents(active);
    }

    /// <inheritdoc />
    public async Task<Instance?> FindForSubflowStartAsync(
        Guid instanceId,
        Guid correlationId,
        CancellationToken cancellationToken = default)
    {
        using var activity = PipelineStepActivityHelper.StartOperationActivity("Instance.Query.Execute");
        var dbSet = await GetDbSetAsync();
        // One statement, not three: both filtered includes resolve to at most one row (the latest data
        // row; the correlation by its primary key), so joining them repeats nothing — no jsonb copy, no
        // cartesian growth — and the split query's two extra round trips buy nothing here.
        var instance = await dbSet
            .Include(i => i.DataList.Where(d => d.IsLatest))
            .Include(i => i.ChildCorrelations.Where(c => c.Id == correlationId))
            .AsSingleQuery()
            .FirstOrDefaultAsync(i => i.Id == instanceId, cancellationToken);
        instance?.MarkDataPartiallyLoaded();
        return instance;
    }

    /// <inheritdoc />
    public async Task<Instance?> FindForSubflowCompletionAsync(
        Guid instanceId,
        Guid subInstanceId,
        CancellationToken cancellationToken = default)
    {
        var dbSet = await GetDbSetAsync();
        // One statement, not three, for the reason FindForSubflowStartAsync gives: the latest data row
        // and the correlation of this child (UX_InstancesCorrelations_SubFlowInstanceId) are each at
        // most one row, so the join repeats nothing.
        var instance = await dbSet
            .Include(i => i.DataList.Where(d => d.IsLatest))
            .Include(i => i.ChildCorrelations.Where(c => c.SubFlowInstanceId == subInstanceId))
            .AsSingleQuery()
            .FirstOrDefaultAsync(i => i.Id == instanceId, cancellationToken);
        instance?.MarkDataPartiallyLoaded();
        return instance;
    }

    /// <inheritdoc />
    public async Task<Instance?> FindForSubflowStateChangeAsync(
        Guid instanceId,
        Guid subInstanceId,
        CancellationToken cancellationToken = default)
    {
        // Deliberately narrower than FindForSubflowCompletionAsync: no DataList. The state path
        // only writes EffectiveState/type/subtype and reads ExtraProperties for the upward event.
        // Filtered to the open correlation so a closed one resolves to correlation_not_found the
        // same way the default detail load resolves it.
        var dbSet = await GetDbSetAsync();
        var instance = await dbSet
            .Include(i => i.ChildCorrelations.Where(c => c.SubFlowInstanceId == subInstanceId && !c.IsCompleted))
            .FirstOrDefaultAsync(i => i.Id == instanceId, cancellationToken);
        instance?.MarkDataPartiallyLoaded();
        return instance;
    }

    /// <inheritdoc />
    public async Task<SubflowStateProbe?> ProbeSubflowStateAsync(
        Guid instanceId,
        Guid subInstanceId,
        CancellationToken cancellationToken = default)
    {
        // One no-tracking row: the parent's projection columns plus the open correlation's watermark
        // and a closed-correlation flag as correlated sub-selects. No includes, no row lock (plain
        // READ COMMITTED), no write.
        var dbSet = await GetDbSetAsync();
        var row = await dbSet
            .AsNoTracking()
            .Where(i => i.Id == instanceId)
            .Select(i => new
            {
                i.EffectiveState,
                i.EffectiveStateType,
                i.EffectiveStateSubType,
                i.EffectiveStatus,
                Correlation = i.ChildCorrelations
                    .Where(c => c.SubFlowInstanceId == subInstanceId && !c.IsCompleted)
                    .Select(c => new { c.SubFlowCurrentState, c.SubFlowNotificationSeq, c.SubFlowStateChangedAt })
                    .FirstOrDefault(),
                HasClosedCorrelation = i.ChildCorrelations
                    .Any(c => c.SubFlowInstanceId == subInstanceId && c.IsCompleted)
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (row is null)
            return null;

        return new SubflowStateProbe(
            row.EffectiveState,
            row.EffectiveStateType,
            row.EffectiveStateSubType,
            row.EffectiveStatus,
            row.Correlation is not null,
            row.Correlation?.SubFlowCurrentState,
            row.Correlation?.SubFlowNotificationSeq ?? 0,
            row.Correlation?.SubFlowStateChangedAt,
            row.HasClosedCorrelation);
    }

    /// <inheritdoc />
    public async Task<Instance?> FindForPostCommitSettlementAsync(
        Guid instanceId,
        bool includeLatestData,
        CancellationToken cancellationToken = default)
    {
        var dbSet = await GetDbSetAsync();
        // Open correlations are unconditional: TransitionSettlement.HasOpenSubFlow and the
        // Instance.Fault child cascade both read ActiveCorrelations, and an empty collection
        // there is indistinguishable from "no open SubFlow" — the parent would be flipped Active
        // under a live child. The data row is the caller's call (one Db.SELECT + the jsonb
        // payload per settlement); without it the aggregate still reports partially loaded so a
        // history read fails fast instead of answering from an empty list.
        IQueryable<Instance> query = dbSet
            .Include(i => i.ChildCorrelations.Where(c => !c.IsCompleted));
        if (includeLatestData)
            query = query.Include(i => i.DataList.Where(d => d.IsLatest));

        var instance = await query
            .AsSplitQuery()
            .FirstOrDefaultAsync(i => i.Id == instanceId, cancellationToken);
        instance?.MarkDataPartiallyLoaded();
        return instance;
    }

    /// <summary>
    /// Inserts a new instance and automatically records metrics
    /// </summary>
    public override async Task<Instance> InsertAsync(Instance entity, bool autoSave = false,
        CancellationToken cancellationToken = default)
    {
        var result = await base.InsertAsync(entity, autoSave, cancellationToken);

        // Database metrics are automatically recorded by WorkflowDatabaseInterceptor
        // Only record business-specific instance metrics here

        // Transfer to registered data sinks if any
        try
        {
            await dataSinkManager.HandleInsertAsync(result, cancellationToken);
        }
        catch (Exception ex)
        {
            // Log error but don't fail the main operation
            logger.LogWarning(ex, "Failed to transfer instance to data sinks");
        }

        return result;
    }

    /// <summary>
    /// Updates an instance and automatically records status change metrics.
    /// Uses EF change tracker to detect status changes without an extra DB round-trip.
    /// </summary>
    public override async Task<Instance> UpdateAsync(Instance entity, bool autoSave = false,
        CancellationToken cancellationToken = default)
    {
        var context = await GetDbContextAsync();
        var entry = context.Entry(entity);

        if (entry.State != EntityState.Detached)
        {
            // Type is write-once: the aggregate stamps it at creation and nothing may rewrite it.
            // Pinning the property clean keeps the column out of every UPDATE statement.
            // SetAfterSaveBehavior(Throw) would be the declarative form and is NOT usable here —
            // on the detached retry/fault scopes Aether's base UpdateAsync calls Set.Update(root),
            // whose graph walk marks every scalar Modified, so Throw would fail those saves. That
            // detached branch is safe without a pin anyway: the value it re-sends comes from the
            // aggregate it loaded, so it round-trips unchanged.
            var typeProperty = entry.Property(nameof(Instance.Type));
            typeProperty.OriginalValue = entity.Type;
            typeProperty.IsModified = false;
        }

        // Incidents recorded in this unit of work must always be inserted. When the aggregate is
        // detached (RequiresNew retry/fault scopes), Aether's base UpdateAsync calls Set.Update(root),
        // whose graph walk marks every reachable child with a non-default key as Modified — a new
        // client-keyed incident would then become a 0-row UPDATE and a concurrency exception.
        // Marking the pending rows Added first pins them; Update(root) skips already-tracked entries.
        foreach (var incident in entity.GetPendingIncidents())
        {
            var incidentEntry = context.Entry(incident);
            if (incidentEntry.State == EntityState.Detached)
                incidentEntry.State = EntityState.Added;
        }

        // InstanceData rows are append-only and always inserted by IInstanceDataWriteService before
        // they reach the aggregate. On a detached root the same Set.Update(root) walk would mark every
        // loaded row Modified and re-send it — its stored content, hash and a possibly stale IsLatest.
        // Attaching them Unchanged first pins them (Update(root) skips tracked entries); the content
        // columns are additionally ignored after save in the model.
        if (entry.State == EntityState.Detached)
        {
            foreach (var row in entity.DataList)
            {
                if (context.Entry(row).State == EntityState.Detached)
                    context.Attach(row);
            }
        }

        var result = await base.UpdateAsync(entity, autoSave, cancellationToken);
        entity.ClearPendingIncidents();

        try
        {
            await dataSinkManager.HandleUpdateAsync(result, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to transfer instance to data sinks");
        }

        return result;
    }

    // Transaction metrics are now automatically handled by WorkflowDatabaseInterceptor
    // No need for manual transaction tracking helpers

    /// <inheritdoc />
    public async Task<bool> TryMarkBusyAsync(
        Guid instanceId,
        CancellationToken cancellationToken = default,
        InstanceStatus? effectiveStatus = null)
        => await TryTransitionStatusAsync(
            instanceId, InstanceStatus.Active, InstanceStatus.Busy, cancellationToken, effectiveStatus);

    /// <inheritdoc />
    public async Task<bool> TryReleaseBusyAsync(
        Guid instanceId,
        CancellationToken cancellationToken = default,
        InstanceStatus? effectiveStatus = null)
        => await TryTransitionStatusAsync(
            instanceId, InstanceStatus.Busy, InstanceStatus.Active, cancellationToken, effectiveStatus);

    /// <inheritdoc />
    public async Task<bool> TryClaimContinuationAsync(
        Guid instanceId,
        string expectedState,
        DateTime utcNow,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        // One statement: the row lock Postgres takes for the UPDATE is what makes two racing
        // updateData continuations see each other — the second one re-evaluates the WHERE after the
        // first commits and finds the claim taken (or the state already moved on).
        // Deliberately does NOT stamp ModifiedAt (nor does the release below): the claim is internal
        // bookkeeping, not a change to the instance. The continuation it admits stamps ModifiedAt
        // through its own writes (docs/runtime/instance-filtering-and-queries.md § modifiedAt), and a
        // stamp here would move the instance's "last changed" time — and its LastTouchedAt index
        // entries — for a continuation that may then change nothing.
        var staleBefore = utcNow - ttl;
        var affected = await (await GetDbSetAsync())
            .Where(i => i.Id == instanceId
                        && i.Status == InstanceStatus.Busy
                        && i.CurrentState == expectedState
                        && (EF.Property<DateTime?>(i, InstanceContinuationClaim.ColumnName) == null
                            || EF.Property<DateTime?>(i, InstanceContinuationClaim.ColumnName) < staleBefore))
            .ExecuteUpdateAsync(setters => setters
                    .SetProperty(i => EF.Property<DateTime?>(i, InstanceContinuationClaim.ColumnName), utcNow),
                cancellationToken);

        return affected == 1;
    }

    /// <inheritdoc />
    public async Task ReleaseContinuationClaimAsync(Guid instanceId, CancellationToken cancellationToken = default)
    {
        await (await GetDbSetAsync())
            .Where(i => i.Id == instanceId
                        && EF.Property<DateTime?>(i, InstanceContinuationClaim.ColumnName) != null)
            .ExecuteUpdateAsync(setters => setters
                    .SetProperty(i => EF.Property<DateTime?>(i, InstanceContinuationClaim.ColumnName), (DateTime?)null),
                cancellationToken);
    }

    /// <inheritdoc />
    public async Task SetEffectiveStatusAsync(
        Guid instanceId,
        InstanceStatus effectiveStatus,
        CancellationToken cancellationToken = default)
    {
        // Single-column, set-based, unguarded: this row's OWN status is not changing — the level
        // below it moved — so there is no state to compare and nothing to lose a race against. A
        // terminal row is excluded because a completed instance no longer projects a child status.
        await (await GetDbSetAsync())
            .Where(i => i.Id == instanceId
                        && i.EffectiveStatus != effectiveStatus
                        && i.Status != InstanceStatus.Completed
                        && i.Status != InstanceStatus.Faulted
                        && i.Status != InstanceStatus.Passive)
            .ExecuteUpdateAsync(setters => setters
                    .SetProperty(i => i.EffectiveStatus, effectiveStatus)
                    .SetProperty(i => i.ModifiedAt, DateTime.UtcNow),
                cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> TryCompareAndSetEffectiveStatusAsync(
        Guid instanceId,
        InstanceStatus expected,
        InstanceStatus effectiveStatus,
        CancellationToken cancellationToken = default)
    {
        var dbSet = await GetDbSetAsync();
        return await CompareAndSetEffectiveStatusAsync(dbSet, instanceId, expected, effectiveStatus, cancellationToken);
    }

    /// <summary>
    /// Core of <see cref="TryCompareAndSetEffectiveStatusAsync"/> over an instance queryable. Internal so
    /// integration tests can run the exact production statement against a real database.
    /// </summary>
    internal static async Task<bool> CompareAndSetEffectiveStatusAsync(
        IQueryable<Instance> query,
        Guid instanceId,
        InstanceStatus expected,
        InstanceStatus effectiveStatus,
        CancellationToken cancellationToken)
    {
        // Same single-column, set-based shape as SetEffectiveStatusAsync, guarded on the value the
        // caller itself wrote: once the level below has moved the column, the revert is a no-op.
        var updated = await query
            .Where(i => i.Id == instanceId
                        && i.EffectiveStatus == expected
                        && i.Status != InstanceStatus.Completed
                        && i.Status != InstanceStatus.Faulted
                        && i.Status != InstanceStatus.Passive)
            .ExecuteUpdateAsync(setters => setters
                    .SetProperty(i => i.EffectiveStatus, effectiveStatus)
                    .SetProperty(i => i.ModifiedAt, DateTime.UtcNow),
                cancellationToken);
        return updated > 0;
    }

    /// <inheritdoc />
    public async Task<bool> TryMarkBusyAsync(Instance instance, CancellationToken cancellationToken = default)
    {
        // The aggregate is loaded with its active correlations on every caller of this overload
        // (pipeline and settlement), so HasActiveSubFlow is answerable here: this row owns the
        // client-visible status only while no SubFlow does.
        var effectiveStatus = instance.HasActiveSubFlow ? null : InstanceStatus.Busy;

        if (!await TryTransitionStatusAsync(
                instance.Id, InstanceStatus.Active, InstanceStatus.Busy, cancellationToken, effectiveStatus))
        {
            return false;
        }

        instance.Busy();
        if (effectiveStatus is not null)
            instance.SetEffectiveStatus(effectiveStatus);
        await AlignStatusBaselineAsync(instance);
        return true;
    }

    /// <inheritdoc />
    public async Task<bool> TryAttachHandedOverAsync(Instance instance, CancellationToken cancellationToken = default)
    {
        // Events left on the aggregate would ride this unit of work's next save and be published again.
        if (instance.GetDomainEvents().Count > 0)
            return false;

        var context = await GetDbContextAsync();
        if (context.Entry(instance).State != EntityState.Detached)
            return true;

        // A second tracked copy of any key in the graph would make Attach throw half way through.
        var dataIds = instance.DataList.Select(d => d.Id).ToHashSet();
        var correlationIds = instance.ChildCorrelations.Select(c => c.Id).ToHashSet();
        var conflict = context.ChangeTracker.Entries().Any(e => e.Entity switch
        {
            Instance tracked => tracked.Id == instance.Id,
            InstanceData row => dataIds.Contains(row.Id),
            InstanceCorrelation correlation => correlationIds.Contains(correlation.Id),
            _ => false
        });
        if (conflict)
            return false;

        // Attach walks the graph and marks every entity with a set key Unchanged; their current values,
        // which are the committed ones, become the baseline the next save compares against.
        context.Attach(instance);
        return true;
    }

    /// <inheritdoc />
    public async Task AcceptPersistedBusyAsync(Instance instance, CancellationToken cancellationToken = default)
    {
        instance.Busy();

        var context = await GetDbContextAsync();
        var entry = context.Entry(instance);
        if (entry.State == EntityState.Detached)
        {
            return;
        }

        // The redundant status write was ALSO what made the audit interceptor stamp an empty
        // ModifiedBy / ModifiedByBehalfOf with the caller (it runs only for a Modified entry). On
        // an instance whose first request changes nothing else — a start that rests in its initial
        // state — dropping it would leave metadata.modifiedBy empty where it used to name the
        // caller. So the write is dropped only when that stamp would change nothing; otherwise the
        // status stays modified and the next flush writes exactly what it always did.
        if (WouldStampModificationAudit(entry))
        {
            return;
        }

        // Status only: the reserve's CAS may also have written EffectiveStatus, but this method
        // does not mirror it in memory, so its tracked value and baseline are left as they are.
        var status = entry.Property(nameof(Instance.Status));
        status.OriginalValue = instance.Status;
        status.IsModified = false;
    }

    /// <summary>
    /// Whether Aether's <c>AuditInterceptor</c> would change the modification audit columns of
    /// <paramref name="entry"/> on its next save: it fills <c>ModifiedBy</c> / <c>ModifiedByBehalfOf</c>
    /// only while they are empty — with the caller, or null (nullable) / a placeholder otherwise.
    /// </summary>
    private bool WouldStampModificationAudit(EntityEntry<Instance> entry)
    {
        var currentUser = ServiceProvider.GetService<ICurrentUser>();
        return WouldChange(entry.Property(nameof(Instance.ModifiedBy)), currentUser?.ActorUserName)
               || WouldChange(entry.Property(nameof(Instance.ModifiedByBehalfOf)), currentUser?.UserName);

        static bool WouldChange(PropertyEntry property, string? value)
        {
            var current = property.CurrentValue as string;
            if (!string.IsNullOrEmpty(current))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(value))
            {
                return true;
            }

            // Empty caller: a nullable column becomes null (a change only from ""), a required one
            // gets the interceptor's placeholder.
            return !property.Metadata.IsNullable || current is not null;
        }
    }

    /// <inheritdoc />
    public async Task<bool> TryReleaseBusyAsync(Instance instance, CancellationToken cancellationToken = default)
    {
        var release = BusyRelease.For(instance);
        release.Complete(await TryTransitionStatusAsync(
            instance.Id, InstanceStatus.Busy, InstanceStatus.Active, cancellationToken, release.EffectiveStatus));
        await AcceptBusyReleaseAsync(instance, release, cancellationToken);
        return release.Released!.Value;
    }

    /// <inheritdoc />
    public async Task AcceptBusyReleaseAsync(
        Instance instance, BusyRelease release, CancellationToken cancellationToken = default)
    {
        if (release.Released is not true)
        {
            // Lost: the row is no longer Busy, so its status belongs to whoever changed it. A status the run
            // still carries as a pending change — Busy mirrored from an admission that flipped the row in
            // another unit of work — must not reach the row through the save that closes the hop.
            await AlignStatusBaselineAsync(instance);
            return;
        }

        instance.Active();
        if (release.EffectiveStatus is not null)
            instance.SetEffectiveStatus(release.EffectiveStatus);
        await AlignStatusBaselineAsync(instance);
    }

    /// <inheritdoc />
    public async Task<bool> TryUnfaultAsync(Instance instance, CancellationToken cancellationToken = default)
    {
        // One UPDATE for the whole unfault, guarded on the status we read. Four columns rather than
        // one because Unfault() clears the completion stamps and the incident flag alongside the
        // status; leaving any of them to a later SaveChanges is what let a stale ambient copy
        // overwrite the fault a re-failed retry had just persisted.
        var affected = await (await GetDbSetAsync())
            .Where(i => i.Id == instance.Id && i.Status == InstanceStatus.Faulted)
            .ExecuteUpdateAsync(setters => setters
                    .SetProperty(i => i.Status, InstanceStatus.Active)
                    .SetProperty(i => i.CompletedAt, (DateTime?)null)
                    .SetProperty(i => i.Duration, (TimeSpan?)null)
                    .SetProperty(i => i.HasActiveIncident, false)
                    .SetProperty(i => i.ModifiedAt, DateTime.UtcNow),
                cancellationToken);

        if (affected != 1)
        {
            return false;
        }

        instance.Unfault();
        await AlignUnfaultBaselineAsync(instance);
        return true;
    }

    /// <summary>
    /// The shared CAS: guard in the WHERE, single UPDATE, no aggregate load. ModifiedAt is set
    /// explicitly: a set-based write never reaches the aggregate's own stamps (Instance.ChangeState,
    /// Complete, Cancel, Fault), and Aether's audit interceptor fills only a null value — without it
    /// the computed LastTouchedAt column would stop advancing. ModifiedBy is deliberately NOT
    /// re-stamped: a Busy flip is a system operation (same rule as InstanceJobs.MarkAsProcessedAsync).
    /// </summary>
    private async Task<bool> TryTransitionStatusAsync(
        Guid instanceId,
        InstanceStatus expected,
        InstanceStatus next,
        CancellationToken cancellationToken,
        InstanceStatus? effectiveStatus = null)
    {
        var set = await GetDbSetAsync();
        var guarded = set.Where(i => i.Id == instanceId && i.Status == expected);

        // EffectiveStatus rides along in the SAME statement when the caller knows this row owns the
        // client-visible status (no active SubFlow below it). Writing it separately would leave a
        // window where the status and the projection disagree, which is the whole defect this
        // column exists to close.
        var affected = effectiveStatus is null
            ? await guarded.ExecuteUpdateAsync(setters => setters
                    .SetProperty(i => i.Status, next)
                    .SetProperty(i => i.ModifiedAt, DateTime.UtcNow),
                cancellationToken)
            : await guarded.ExecuteUpdateAsync(setters => setters
                    .SetProperty(i => i.Status, next)
                    .SetProperty(i => i.EffectiveStatus, effectiveStatus)
                    .SetProperty(i => i.ModifiedAt, DateTime.UtcNow),
                cancellationToken);

        if (affected != 1)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// After a set-based status flip on a change-tracked aggregate, the tracker's snapshot still
    /// carries the OLD status while the in-memory mutation above set the NEW one — a later
    /// SaveChanges in the same unit of work would then write the status a second time. Aligning
    /// the baseline to the current value marks the column clean; every other pending change is
    /// left exactly as tracked. No-op for detached aggregates.
    /// </summary>
    private async Task AlignStatusBaselineAsync(Instance instance)
    {
        var context = await GetDbContextAsync();
        var entry = context.Entry(instance);
        if (entry.State == EntityState.Detached)
        {
            return;
        }

        var status = entry.Property(nameof(Instance.Status));

        // AcceptPersistedBusyAsync leaves Status modified on purpose while the caller's ModifiedBy stamp is
        // pending: the next save is the write the audit interceptor stamps. Aligning Status here would drop
        // that write when nothing else of the row changed — a start that rests in its initial state then
        // ends with no UPDATE and an empty modifiedBy. Keep a write for the stamp: ModifiedAt, which the
        // CAS has just set anyway.
        var keepsAuditWrite = status.IsModified && WouldStampModificationAudit(entry);

        status.OriginalValue = instance.Status;
        status.IsModified = false;

        // The CAS may have written EffectiveStatus in the same statement; leaving it Modified would
        // have a later SaveChanges in this unit of work write it a second time.
        var effectiveStatus = entry.Property(nameof(Instance.EffectiveStatus));
        effectiveStatus.OriginalValue = instance.EffectiveStatus;
        effectiveStatus.IsModified = false;

        if (keepsAuditWrite)
            entry.Property(nameof(Instance.ModifiedAt)).IsModified = true;
    }

    /// <inheritdoc />
    public async Task AcceptPersistedStatusAsync(Instance instance, CancellationToken cancellationToken = default)
    {
        var context = await GetDbContextAsync();
        var entry = context.Entry(instance);
        if (entry.State == EntityState.Detached)
        {
            return;
        }

        foreach (var name in PersistedStatusColumns)
        {
            var property = entry.Property(name);
            property.OriginalValue = property.CurrentValue;
            property.IsModified = false;
        }
    }

    /// <summary>The columns <see cref="AcceptPersistedStatusAsync"/> aligns.</summary>
    private static readonly string[] PersistedStatusColumns =
    [
        nameof(Instance.Status),
        nameof(Instance.EffectiveStatus),
        nameof(Instance.CompletedAt),
        nameof(Instance.Duration),
        nameof(Instance.ModifiedAt),
        nameof(Instance.HasActiveIncident),
    ];

    /// <summary>
    /// The <see cref="AlignStatusBaselineAsync"/> counterpart for the unfault CAS, which writes four
    /// columns. Aligning only <c>Status</c> would leave <c>CompletedAt</c>, <c>Duration</c> and
    /// <c>HasActiveIncident</c> marked Modified, and a later SaveChanges in the same unit of work
    /// would write them a second time — the smaller version of the bug the CAS exists to prevent.
    /// No-op for detached aggregates, which is the retry path's normal shape.
    /// </summary>
    private async Task AlignUnfaultBaselineAsync(Instance instance)
    {
        var context = await GetDbContextAsync();
        var entry = context.Entry(instance);
        if (entry.State == EntityState.Detached)
        {
            return;
        }

        AlignProperty(entry, nameof(Instance.Status), instance.Status);
        AlignProperty(entry, nameof(Instance.CompletedAt), instance.CompletedAt);
        AlignProperty(entry, nameof(Instance.Duration), instance.Duration);
        AlignProperty(entry, nameof(Instance.HasActiveIncident), instance.HasActiveIncident);

        static void AlignProperty(EntityEntry<Instance> entry, string name, object? currentValue)
        {
            var property = entry.Property(name);
            property.OriginalValue = currentValue;
            property.IsModified = false;
        }
    }

    /// <summary>
    /// Awaits the detailed (DataList + open-correlation) query inside an
    /// <c>Instance.Query.Prepare</c> span.
    /// </summary>
    /// <remarks>
    /// Live measurement across 300 <c>Instance.Load</c> spans found the gap to their
    /// <c>Db.SELECT</c> children almost entirely leading (mean lead 0.60ms vs. trail 0.03ms):
    /// <c>Db.SELECT</c> is EF's command-level instrumentation (CommandExecuting→CommandExecuted)
    /// and simply does not start until the command is issued, so everything before that —
    /// DbContext/connection acquisition — was invisible. This span names that window so it can
    /// be told apart from query compilation or execution; see
    /// <c>docs/runtime/trace-span-tree.md</c> for how to read it.
    /// <para>
    /// Creates the span via <see cref="PipelineStepActivityHelper.StartOperationActivity"/>, which
    /// uses the implicit-parent <see cref="ActivitySource.StartActivity(string, ActivityKind)"/>
    /// overload so baggage is inherited by child spans.
    /// </para>
    /// </remarks>
    private async Task<IQueryable<Instance>> PrepareDetailedQueryAsync()
    {
        using var activity = PipelineStepActivityHelper.StartOperationActivity("Instance.Query.Prepare");

        return await WithDetailsAsync();
    }

    /// <summary>
    /// The include-free variant of <see cref="FindByIdentifierAsync"/>: same id-then-key
    /// resolution, no DataList/correlation loads. Serves GetResultAsync(includeDetails: false).
    /// </summary>
    private async Task<Instance?> FindLeanByIdentifierAsync(
        string? identifier,
        CancellationToken cancellationToken)
    {
        var query = await GetQueryableAsync();

        if (Guid.TryParse(identifier, out var instanceId))
        {
            var response = await query.FirstOrDefaultAsync(p => p.Id == instanceId, cancellationToken);
            if (response != null)
            {
                return MarkIfPartiallyLoaded(response);
            }
        }

        return MarkIfPartiallyLoaded(await query
            .Where(p => p.Key == identifier)
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken));
    }

    public async Task<Instance?> FindByIdentifierAsync(
        string? identifier,
        CancellationToken cancellationToken = default)
    {
        if (LatestOnlyLoading)
        {
            return await FindByIdentifierLatestOnlyAsync(identifier, cancellationToken);
        }

        var query = (await PrepareDetailedQueryAsync())
            .AsSplitQuery();
        using var activity = PipelineStepActivityHelper.StartOperationActivity("Instance.Query.Execute");

        if (Guid.TryParse(identifier, out var instanceId))
        {
            var response = await query
               .FirstOrDefaultAsync(
                   p => p.Id == instanceId,
                   cancellationToken);
            if (response != null)
            {
                return MarkIfPartiallyLoaded(response);
            }
        }

        // Key is not unique across terminal/historical rows; OrderByDescending(CreatedAt)
        // keeps the fallback deterministic by returning the most recent instance for the key.
        return MarkIfPartiallyLoaded(await query
            .Where(p => p.Key == identifier)
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken));
    }

    /// <summary>
    /// The tracked detailed load when latest-only loading is on — the pipeline's hop-1 load
    /// (<c>GetActiveAsync</c>). Same aggregate shape as the split path (latest data row + open
    /// child correlations): the latest data row is at most one row per instance, so it joins the
    /// instance row in a single query with nothing to multiply, and that query also answers
    /// whether the instance has an open correlation at all. Only then do the open correlations
    /// follow, as one explicit collection load keyed on the instance id — so an instance with no
    /// open child (most of them) costs one command, one with a child two. The correlations are
    /// deliberately NOT joined: an instance with several open correlations would repeat the latest
    /// data's jsonb once per correlation row.
    /// </summary>
    private async Task<Instance?> FindByIdentifierLatestOnlyAsync(
        string? identifier,
        CancellationToken cancellationToken)
    {
        var query = await PrepareLatestOnlyDetailedQueryAsync();

        using (PipelineStepActivityHelper.StartOperationActivity(QueryExecuteSpan))
        {
            var root = await FindRootWithOpenCorrelationFlagAsync(query, identifier, cancellationToken);
            if (root is null)
            {
                return null;
            }

            var instance = root.Instance;
            var correlations = (await GetDbContextAsync()).Entry(instance).Collection(i => i.ChildCorrelations);
            if (root.HasOpenCorrelation)
            {
                await correlations
                    .Query()
                    .Where(c => !c.IsCompleted)
                    .LoadAsync(cancellationToken);
            }
            else
            {
                // Nothing open at the moment the row was read: the empty collection IS the filtered
                // include's answer, so mark it loaded instead of asking again.
                correlations.IsLoaded = true;
            }

            return MarkIfPartiallyLoaded(instance);
        }
    }

    /// <summary>
    /// An instance root read together with whether it had an open child correlation in the same
    /// statement (an <c>EXISTS</c> beside the row), so the caller loads the correlations only when
    /// there is one.
    /// </summary>
    private sealed record InstanceRootRow(Instance Instance, bool HasOpenCorrelation);

    /// <summary>
    /// Resolves the identifier (id first, then the most recent row for the key) over
    /// <paramref name="query"/>, projecting the open-correlation flag with the row. The query's
    /// includes still apply to the projected entity, and a tracking query still tracks it.
    /// </summary>
    private static async Task<InstanceRootRow?> FindRootWithOpenCorrelationFlagAsync(
        IQueryable<Instance> query,
        string? identifier,
        CancellationToken cancellationToken)
    {
        var instance = Guid.TryParse(identifier, out var instanceId)
            ? await Project(query.Where(p => p.Id == instanceId)).FirstOrDefaultAsync(cancellationToken)
            : null;

        // Key is not unique across terminal/historical rows; OrderByDescending(CreatedAt)
        // keeps the fallback deterministic by returning the most recent instance for the key.
        return instance ?? await Project(query
                .Where(p => p.Key == identifier)
                .OrderByDescending(p => p.CreatedAt))
            .FirstOrDefaultAsync(cancellationToken);

        static IQueryable<InstanceRootRow> Project(IQueryable<Instance> source) =>
            source.Select(i => new InstanceRootRow(i, i.ChildCorrelations.Any(c => !c.IsCompleted)));
    }

    /// <summary>
    /// The latest-only counterpart of <see cref="PrepareDetailedQueryAsync"/>: the base includes
    /// plus the at-most-one latest data row, as one single query, under the same
    /// <c>Instance.Query.Prepare</c> span.
    /// </summary>
    private async Task<IQueryable<Instance>> PrepareLatestOnlyDetailedQueryAsync()
    {
        using (PipelineStepActivityHelper.StartOperationActivity(QueryPrepareSpan))
        {
            return (await base.WithDetailsAsync())
                .Include(i => i.DataList.Where(d => d.IsLatest))
                .AsSingleQuery();
        }
    }

    /// <inheritdoc />
    public async Task<Instance?> FindActiveByKeyAsync(string key,
        CancellationToken cancellationToken = default)
    {
        var query = (await PrepareDetailedQueryAsync())
            .AsSplitQuery();
        using var activity = PipelineStepActivityHelper.StartOperationActivity("Instance.Query.Execute");

        // Only non-terminal instances occupy a key (Active or Busy). Terminal rows
        // (Completed/Faulted/Passive) are ignored. OrderByDescending(CreatedAt) keeps the
        // result deterministic even if legacy data left more than one live row for a key.
        return MarkIfPartiallyLoaded(await query
            .Where(i => i.Key == key
                        && (i.Status == InstanceStatus.Active || i.Status == InstanceStatus.Busy))
            .OrderByDescending(i => i.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken));
    }

    /// <inheritdoc />
    public async Task<Instance?> FindActiveByKeyLeanAsync(string key,
        CancellationToken cancellationToken = default)
    {
        // Include-free twin of FindActiveByKeyAsync for existence/status probes: same WHERE and
        // ordering, no DataList/correlation loads.
        var query = await GetQueryableAsync();

        return MarkIfPartiallyLoaded(await query
            .Where(i => i.Key == key
                        && (i.Status == InstanceStatus.Active || i.Status == InstanceStatus.Busy))
            .OrderByDescending(i => i.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken));
    }

    /// <inheritdoc />
    public async Task<Instance?> FindLeanByIdAsync(Guid id,
        CancellationToken cancellationToken = default)
    {
        // Pure PK probe: no includes, no key-string fallback. See the interface doc — the
        // identifier resolvers' key fallback is wasted work when the caller holds a typed Guid.
        var query = await GetQueryableAsync();

        return MarkIfPartiallyLoaded(await query
            .FirstOrDefaultAsync(i => i.Id == id, cancellationToken));
    }

    public async Task<Instance?> FindByIdentifierAsReadOnlyAsync(string identifier,
        CancellationToken cancellationToken = default)
    {
        if (LatestOnlyLoading)
        {
            return await FindByIdentifierAsReadOnlyLatestOnlyAsync(identifier, cancellationToken);
        }

        var query = (await PrepareDetailedQueryAsync())
            .AsNoTracking()
            .AsSplitQuery();
        using var activity = PipelineStepActivityHelper.StartOperationActivity("Instance.Query.Execute");

        if (Guid.TryParse(identifier, out var instanceId))
        {
            var response = await query
                .FirstOrDefaultAsync(
                    p => p.Id == instanceId,
                    cancellationToken);
            if (response != null)
            {
                return MarkIfPartiallyLoaded(response);
            }
        }

        // Key is not unique across terminal/historical rows; OrderByDescending(CreatedAt)
        // keeps the fallback deterministic by returning the most recent instance for the key.
        return MarkIfPartiallyLoaded(await query
            .Where(p => p.Key == identifier)
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken));
    }

    /// <summary>
    /// The no-tracking twin of <see cref="FindByIdentifierLatestOnlyAsync"/> — the load behind every
    /// read endpoint (GET instance, data/view/schema/master functions). Same aggregate shape as the
    /// split path (latest data row + open child correlations): the instance row, its latest data row
    /// and whether it has an open correlation in one command; the open correlations, keyed on the
    /// instance id, in a second one only when there is one. The tracked collection loader does not
    /// apply to a detached aggregate, so the rows are attached through
    /// <see cref="Instance.AcceptLoadedChildCorrelations"/>.
    /// </summary>
    private async Task<Instance?> FindByIdentifierAsReadOnlyLatestOnlyAsync(
        string identifier,
        CancellationToken cancellationToken)
    {
        IQueryable<Instance> query;
        using (PipelineStepActivityHelper.StartOperationActivity(QueryPrepareSpan))
        {
            query = (await base.WithDetailsAsync())
                .AsNoTracking()
                .Include(i => i.DataList.Where(d => d.IsLatest))
                .AsSingleQuery();
        }

        using (PipelineStepActivityHelper.StartOperationActivity(QueryExecuteSpan))
        {
            var root = await FindRootWithOpenCorrelationFlagAsync(query, identifier, cancellationToken);
            if (root is null)
            {
                return null;
            }

            var instance = root.Instance;
            if (root.HasOpenCorrelation)
            {
                var instanceId = instance.Id;
                var openCorrelations = await (await GetDbContextAsync()).Set<InstanceCorrelation>()
                    .AsNoTracking()
                    .Where(c => c.ParentInstanceId == instanceId && !c.IsCompleted)
                    .ToListAsync(cancellationToken);
                instance.AcceptLoadedChildCorrelations(openCorrelations);
            }

            return MarkIfPartiallyLoaded(instance);
        }
    }

    /// <inheritdoc />
    public async Task<(Instance? Instance, List<InstanceCorrelation> AllCorrelations)>
        FindByIdentifierAsReadOnlyWithAllCorrelationsAsync(
            string identifier,
            CancellationToken cancellationToken = default)
    {
        var instance = await FindReadOnlyRootAsync(identifier, cancellationToken);
        if (instance is null)
        {
            return (null, []);
        }

        List<InstanceCorrelation> allCorrelations;
        using (PipelineStepActivityHelper.StartOperationActivity(QueryExecuteSpan))
        {
            // One read for both consumers: the response's full correlation set (same filter and
            // order as IInstanceCorrelationRepository.GetByParentAsync) and the aggregate's open
            // subset, which the detail load would otherwise fetch with a filtered include.
            var instanceId = instance.Id;
            allCorrelations = await (await GetDbContextAsync()).Set<InstanceCorrelation>()
                .AsNoTracking()
                .Where(c => c.ParentInstanceId == instanceId)
                .OrderBy(c => c.ParentState)
                .ThenBy(c => c.CompletedAt)
                .ToListAsync(cancellationToken);
        }

        instance.AcceptLoadedChildCorrelations(allCorrelations);
        return (MarkIfPartiallyLoaded(instance), allCorrelations);
    }

    /// <summary>
    /// The no-tracking instance row with its data rows and WITHOUT the correlation include, under
    /// the usual identifier resolution (id first, then the most recent row for the key). Latest-only
    /// loading: one single query (the latest row joins without multiplying). Full history: the
    /// DataList stays a split query.
    /// </summary>
    private async Task<Instance?> FindReadOnlyRootAsync(
        string identifier,
        CancellationToken cancellationToken)
    {
        IQueryable<Instance> query;
        using (PipelineStepActivityHelper.StartOperationActivity(QueryPrepareSpan))
        {
            var root = (await base.WithDetailsAsync()).AsNoTracking();
            query = LatestOnlyLoading
                ? root.Include(i => i.DataList.Where(d => d.IsLatest)).AsSingleQuery()
                : root.Include(i => i.DataList).AsSplitQuery();
        }

        using (PipelineStepActivityHelper.StartOperationActivity(QueryExecuteSpan))
        {
            var instance = Guid.TryParse(identifier, out var instanceId)
                ? await query.FirstOrDefaultAsync(p => p.Id == instanceId, cancellationToken)
                : null;

            // Key is not unique across terminal/historical rows; OrderByDescending(CreatedAt)
            // keeps the fallback deterministic by returning the most recent instance for the key.
            return instance ?? await query
                .Where(p => p.Key == identifier)
                .OrderByDescending(p => p.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);
        }
    }

    /// <inheritdoc />
    public async Task<List<Instance>> FindByIdsAsReadOnlyAsync(
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0)
            return [];

        // Data-only include (via IncludeListData over the plain DbSet, not the overridden
        // WithDetailsAsync): callers of this batch API never read ChildCorrelations, so that
        // include — and the extra round trip it costs under split-query — is deliberately skipped.
        var dbSet = await GetDbSetAsync();
        var instances = await IncludeListData(dbSet.AsQueryable())
            .AsNoTracking()
            .AsSplitQuery()
            .Where(i => ids.Contains(i.Id))
            .ToListAsync(cancellationToken);

        return MarkListIfPartiallyLoaded(instances);
    }

    /// <inheritdoc />
    public async Task<Instance?> FindByIdentifierSlimAsync(
        string identifier,
        CancellationToken cancellationToken = default)
    {
        var dbSet = await GetDbSetAsync();
        var query = dbSet
            .Include(i => i.ChildCorrelations.Where(c => !c.IsCompleted))
            .AsNoTracking()
            .AsSplitQuery();

        if (Guid.TryParse(identifier, out var instanceId))
        {
            var response = await query
                .FirstOrDefaultAsync(i => i.Id == instanceId, cancellationToken);
            if (response != null)
                return response;
        }

        return await query
            .FirstOrDefaultAsync(i => i.Key == identifier, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<InstanceStateFingerprint?> GetStateFingerprintAsync(
        string identifier,
        CancellationToken cancellationToken = default)
    {
        // Highest-QPS query in the system (the long-poll 304 path): served through compiled
        // queries so the LINQ-to-SQL translation and query-cache lookup are paid once per
        // schema instead of on every poll. QueryStateFingerprintAsync remains the uncompiled
        // reference implementation exercised by the integration tests.
        var context = await GetDbContextAsync();
        var compiled = CompiledFingerprintQueries.For(context);

        if (Guid.TryParse(identifier, out var instanceId))
        {
            var byId = await compiled.StateById(context, instanceId, cancellationToken);
            if (byId is not null)
                return byId;
        }

        // Key is not unique across terminal/historical rows; OrderByDescending(CreatedAt)
        // keeps the fallback deterministic, mirroring QueryStateFingerprintAsync.
        return await compiled.StateByKey(context, identifier, cancellationToken);
    }

    /// <summary>
    /// Core state-fingerprint projection over an instance queryable. Internal so integration tests
    /// can run the exact production query against a real database without composing the repository.
    /// </summary>
    internal static async Task<InstanceStateFingerprint?> QueryStateFingerprintAsync(
        IQueryable<Instance> query,
        string identifier,
        CancellationToken cancellationToken)
    {
        if (Guid.TryParse(identifier, out var instanceId))
        {
            var byId = await ProjectStateFingerprint(query.Where(i => i.Id == instanceId))
                .FirstOrDefaultAsync(cancellationToken);
            if (byId is not null)
                return byId;
        }

        // Key is not unique across terminal/historical rows; OrderByDescending(CreatedAt)
        // keeps the fallback deterministic, mirroring FindByIdentifierAsReadOnlyAsync.
        return await ProjectStateFingerprint(
                query.Where(i => i.Key == identifier).OrderByDescending(i => i.CreatedAt))
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <remarks>
    /// The correlation members deliberately run over the unfiltered <c>ChildCorrelations</c> set: the
    /// state response carries the full correlation list, so completed rows must take part in cache
    /// validation. They mirror <see cref="InstanceStateFingerprint.FromInstance"/> term for term —
    /// the full-build path must produce a byte-identical fingerprint or the cache invalidates on every
    /// poll. Served by IX_InstancesCorrelations_ByParent (unfiltered, on ParentInstanceId).
    /// </remarks>
    private static IQueryable<InstanceStateFingerprint> ProjectStateFingerprint(IQueryable<Instance> query) =>
        query.Select(i => new InstanceStateFingerprint(
            i.Id,
            i.Key,
            i.EffectiveState,
            i.Status,
            i.EffectiveStatus,
            i.FlowVersion,
            i.ChildCorrelations.Any(c => !c.IsCompleted && c.SubFlowType == SubFlowType.SubFlow),
            i.ChildCorrelations.Count,
            i.ChildCorrelations.Count(c => c.IsCompleted),
            i.ChildCorrelations.Select(c => c.CompletedAt).Max(),
            i.ChildCorrelations.Select(c => c.SubFlowStateChangedAt).Max(),
            i.HasActiveIncident,
            i.LongPollAckToken != null,
            i.DataSequence));

    /// <inheritdoc />
    public async Task<InstanceExecutionSnapshot?> GetExecutionSnapshotAsync(
        string identifier,
        CancellationToken cancellationToken = default)
    {
        var dbSet = await GetDbSetAsync();
        return await QueryExecutionSnapshotAsync(dbSet.AsNoTracking(), identifier, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<InstanceIntakeLoad?> LoadForIntakeAsync(
        string identifier,
        CancellationToken cancellationToken = default)
    {
        if (!LatestOnlyLoading)
        {
            var snapshot = await GetExecutionSnapshotAsync(identifier, cancellationToken);
            return snapshot is null ? null : new InstanceIntakeLoad(snapshot, null);
        }

        IQueryable<Instance> query;
        using (PipelineStepActivityHelper.StartOperationActivity(QueryPrepareSpan))
        {
            query = (await base.WithDetailsAsync())
                .AsNoTracking()
                .Include(i => i.DataList.Where(d => d.IsLatest))
                .AsSingleQuery();
        }

        using (PipelineStepActivityHelper.StartOperationActivity(QueryExecuteSpan))
        {
            var row = Guid.TryParse(identifier, out var instanceId)
                ? await ProjectIntake(query.Where(i => i.Id == instanceId)).FirstOrDefaultAsync(cancellationToken)
                : null;

            // Key is not unique across terminal/historical rows; OrderByDescending(CreatedAt)
            // keeps the fallback deterministic, mirroring QueryExecutionSnapshotAsync.
            row ??= await ProjectIntake(query
                    .Where(i => i.Key == identifier)
                    .OrderByDescending(i => i.CreatedAt))
                .FirstOrDefaultAsync(cancellationToken);
            if (row is null)
                return null;

            var instance = row.Instance;
            var active = row.ActiveSubFlow;
            if (row.OpenCorrelations > (active is null ? 0 : 1))
            {
                // Another open child (a SubProcess) beside the active SubFlow: the whole open set, as the
                // read-only load reads it.
                var id = instance.Id;
                instance.AcceptLoadedChildCorrelations(await (await GetDbContextAsync()).Set<InstanceCorrelation>()
                    .AsNoTracking()
                    .Where(c => c.ParentInstanceId == id && !c.IsCompleted)
                    .ToListAsync(cancellationToken));
            }
            else if (active is not null)
            {
                instance.AcceptLoadedChildCorrelations([active]);
            }

            MarkIfPartiallyLoaded(instance);
            var snapshot = new InstanceExecutionSnapshot(
                instance.Id,
                instance.Key,
                instance.Status,
                instance.CurrentState,
                instance.Flow,
                instance.FlowVersion,
                active is not null,
                active is null
                    ? null
                    : new ActiveSubFlowRef(active.SubFlowInstanceId, active.SubFlowDomain, active.SubFlowName, active.SubFlowVersion),
                instance.EffectiveStatus);
            return new InstanceIntakeLoad(snapshot, instance);
        }
    }

    /// <summary>
    /// An instance row read by the intake: the aggregate (with the query's includes), how many child correlations
    /// were open, and the open blocking SubFlow (<c>S</c>) one — all in the same statement, so the proxy decision
    /// and an instance whose only open child is that SubFlow cost one command.
    /// </summary>
    private sealed record InstanceIntakeRow(Instance Instance, int OpenCorrelations, InstanceCorrelation? ActiveSubFlow);

    /// <remarks>
    /// The active SubFlow member uses the snapshot projection's filter and order
    /// (<see cref="ProjectExecutionSnapshot"/>): served by IX_InstancesCorrelations_ActiveBlockingSubFlow, earliest
    /// first. At most one blocking S correlation is open at a time; the ordering only makes the pick deterministic.
    /// </remarks>
    private static IQueryable<InstanceIntakeRow> ProjectIntake(IQueryable<Instance> query) =>
        query.Select(i => new InstanceIntakeRow(
            i,
            i.ChildCorrelations.Count(c => !c.IsCompleted),
            i.ChildCorrelations
                .Where(c => !c.IsCompleted && c.SubFlowType == SubFlowType.SubFlow)
                .OrderBy(c => c.CreatedAt)
                .FirstOrDefault()));

    /// <summary>
    /// Core execution-snapshot projection over an instance queryable. Internal so integration tests
    /// can run the exact production query against a real database without composing the repository.
    /// </summary>
    internal static async Task<InstanceExecutionSnapshot?> QueryExecutionSnapshotAsync(
        IQueryable<Instance> query,
        string identifier,
        CancellationToken cancellationToken)
    {
        if (Guid.TryParse(identifier, out var instanceId))
        {
            var byId = await ProjectExecutionSnapshot(query.Where(i => i.Id == instanceId))
                .FirstOrDefaultAsync(cancellationToken);
            if (byId is not null)
                return byId;
        }

        // Key is not unique across terminal/historical rows; OrderByDescending(CreatedAt)
        // keeps the fallback deterministic, mirroring QueryStateFingerprintAsync.
        return await ProjectExecutionSnapshot(
                query.Where(i => i.Key == identifier).OrderByDescending(i => i.CreatedAt))
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <remarks>
    /// The subflow member deliberately mirrors <c>ProjectStateFingerprint</c>'s expression so it
    /// is served by IX_InstancesCorrelations_ActiveBlockingSubFlow (partial: IsCompleted = false
    /// AND SubFlowType = 'S'), and so is the active-subflow reference beside it. No includes — a
    /// single-row projection for admission checks.
    /// </remarks>
    private static IQueryable<InstanceExecutionSnapshot> ProjectExecutionSnapshot(IQueryable<Instance> query) =>
        query.Select(i => new InstanceExecutionSnapshot(
            i.Id,
            i.Key,
            i.Status,
            i.CurrentState,
            i.Flow,
            i.FlowVersion,
            i.ChildCorrelations.Any(c => !c.IsCompleted && c.SubFlowType == SubFlowType.SubFlow),
            // Same filter as Instance.Subflow; earliest first, like ActiveCorrelations. At most one
            // blocking S correlation is open at a time, the ordering only makes the pick deterministic.
            i.ChildCorrelations
                .Where(c => !c.IsCompleted && c.SubFlowType == SubFlowType.SubFlow)
                .OrderBy(c => c.CreatedAt)
                .Select(c => new ActiveSubFlowRef(c.SubFlowInstanceId, c.SubFlowDomain, c.SubFlowName, c.SubFlowVersion))
                .FirstOrDefault(),
            i.EffectiveStatus));

    /// <inheritdoc />
    public async Task<InstanceDataFingerprint?> GetDataFingerprintAsync(
        string identifier,
        CancellationToken cancellationToken = default)
    {
        // Polled by the data-function ETag path; compiled for the same reason as
        // GetStateFingerprintAsync. QueryDataFingerprintAsync remains the uncompiled
        // reference implementation exercised by the integration tests.
        var context = await GetDbContextAsync();
        var compiled = CompiledFingerprintQueries.For(context);

        if (Guid.TryParse(identifier, out var instanceId))
        {
            var byId = await compiled.DataById(context, instanceId, cancellationToken);
            if (byId is not null)
                return byId;
        }

        // Key is not unique across terminal/historical rows; OrderByDescending(CreatedAt)
        // keeps the fallback deterministic, mirroring QueryDataFingerprintAsync.
        return await compiled.DataByKey(context, identifier, cancellationToken);
    }

    /// <summary>
    /// Core data-fingerprint projection over an instance queryable. Internal so integration tests
    /// can run the exact production query against a real database without composing the repository.
    /// The data term is the instance row's DataSequence: no InstancesData read.
    /// </summary>
    internal static async Task<InstanceDataFingerprint?> QueryDataFingerprintAsync(
        IQueryable<Instance> query,
        string identifier,
        CancellationToken cancellationToken)
    {
        if (Guid.TryParse(identifier, out var instanceId))
        {
            var byId = await ProjectDataFingerprint(query.Where(i => i.Id == instanceId))
                .FirstOrDefaultAsync(cancellationToken);
            if (byId is not null)
                return byId;
        }

        // Key is not unique across terminal/historical rows; OrderByDescending(CreatedAt)
        // keeps the fallback deterministic, mirroring FindByIdentifierAsReadOnlyAsync.
        return await ProjectDataFingerprint(
                query.Where(i => i.Key == identifier).OrderByDescending(i => i.CreatedAt))
            .FirstOrDefaultAsync(cancellationToken);
    }

    private static IQueryable<InstanceDataFingerprint> ProjectDataFingerprint(IQueryable<Instance> query) =>
        query.Select(i => new InstanceDataFingerprint(
            i.Id,
            i.Key,
            i.DataSequence,
            i.FlowVersion,
            i.EffectiveState,
            i.ChildCorrelations.Any(c => !c.IsCompleted && c.SubFlowType == SubFlowType.SubFlow)));

    /// <inheritdoc />
    public async Task<InstanceGetFingerprint?> GetInstanceFingerprintAsync(
        string identifier,
        CancellationToken cancellationToken = default)
    {
        var context = await GetDbContextAsync();
        var compiled = CompiledFingerprintQueries.For(context);

        if (Guid.TryParse(identifier, out var instanceId))
        {
            var byId = await compiled.GetById(context, instanceId, cancellationToken);
            if (byId is not null)
                return byId;
        }

        return await compiled.GetByKey(context, identifier, cancellationToken);
    }

    /// <summary>
    /// Core instance-GET fingerprint projection over an instance queryable: the uncompiled twin of
    /// <see cref="CompiledFingerprintQueries.GetById"/> / <see cref="CompiledFingerprintQueries.GetByKey"/>, run by the
    /// integration tests. Both use <see cref="GetFingerprintProjection"/>, so they cannot diverge.
    /// </summary>
    internal static async Task<InstanceGetFingerprint?> QueryInstanceFingerprintAsync(
        IQueryable<Instance> query,
        string identifier,
        CancellationToken cancellationToken)
    {
        if (Guid.TryParse(identifier, out var instanceId))
        {
            var byId = await query.Where(i => i.Id == instanceId).Select(GetFingerprintProjection)
                .FirstOrDefaultAsync(cancellationToken);
            if (byId is not null)
                return byId;
        }

        return await query.Where(i => i.Key == identifier).OrderByDescending(i => i.CreatedAt)
            .Select(GetFingerprintProjection)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// The one projection behind the instance-GET fingerprint, term for term the values
    /// <see cref="InstanceGetFingerprint.FromInstance"/> takes from a loaded aggregate.
    /// </summary>
    private static readonly System.Linq.Expressions.Expression<Func<Instance, InstanceGetFingerprint>> GetFingerprintProjection =
        i => new InstanceGetFingerprint(
            i.Id,
            i.Key,
            i.Flow,
            i.FlowVersion,
            i.Tags,
            i.CurrentState,
            i.EffectiveState,
            i.Status,
            i.EffectiveStatus,
            i.Type,
            i.EffectiveStateType,
            i.EffectiveStateSubType,
            i.CurrentStateType,
            i.CurrentStateSubType,
            i.Stage,
            i.CompletedAt,
            i.Duration,
            i.CreatedAt,
            i.ModifiedAt,
            i.CreatedBy,
            i.CreatedByBehalfOf,
            i.ModifiedBy,
            i.ModifiedByBehalfOf,
            i.HasActiveIncident,
            i.DataSequence);

    /// <summary>
    /// Compiled forms of the poll-path fingerprint queries. A compiled query skips the
    /// per-execution LINQ translation and query-cache lookup — worthwhile only here, on the
    /// fixed-shape single-row projections executed on every state/data poll.
    /// <para>
    /// The cache is keyed per <see cref="IModel"/> and never shared across models: a compiled
    /// query binds to the model of the first context it executes against. Runtime (unit-of-work)
    /// contexts all share the one schema-placeholder model, so they share one entry; a migration,
    /// design-time or directly resolved context still bakes its schema into its own model
    /// (<see cref="Data.SchemaAwareModelCacheKeyFactory"/>), and one static delegate would run its
    /// polls against whichever model compiled first. Keyed weakly so an entry is dropped together
    /// with its model if EF evicts the model from its own cache.
    /// </para>
    /// <para>
    /// The projections below MUST mirror <see cref="ProjectStateFingerprint"/> /
    /// <see cref="ProjectDataFingerprint"/> term for term: fingerprints feed ETags, and a
    /// diverging term invalidates every outstanding ETag fleet-wide (see the remarks on
    /// <see cref="ProjectStateFingerprint"/>). The uncompiled forms stay the reference
    /// implementations run by the integration tests.
    /// </para>
    /// </summary>
    internal sealed class CompiledFingerprintQueries
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<
            Microsoft.EntityFrameworkCore.Metadata.IModel, CompiledFingerprintQueries> PerModel = new();

        public static CompiledFingerprintQueries For(WorkflowDbContext context)
            => PerModel.GetValue(context.Model, static _ => new CompiledFingerprintQueries());

        public readonly Func<WorkflowDbContext, Guid, CancellationToken, Task<InstanceStateFingerprint?>> StateById =
            EF.CompileAsyncQuery((WorkflowDbContext context, Guid id, CancellationToken ct) =>
                context.Set<Instance>()
                    .AsNoTracking()
                    .Where(i => i.Id == id)
                    .Select(i => new InstanceStateFingerprint(
                        i.Id,
                        i.Key,
                        i.EffectiveState,
                        i.Status,
                        i.EffectiveStatus,
                        i.FlowVersion,
                        i.ChildCorrelations.Any(c => !c.IsCompleted && c.SubFlowType == SubFlowType.SubFlow),
                        i.ChildCorrelations.Count,
                        i.ChildCorrelations.Count(c => c.IsCompleted),
                        i.ChildCorrelations.Select(c => c.CompletedAt).Max(),
                        i.ChildCorrelations.Select(c => c.SubFlowStateChangedAt).Max(),
                        i.HasActiveIncident,
                        i.LongPollAckToken != null,
                        i.DataSequence))
                    .FirstOrDefault());

        public readonly Func<WorkflowDbContext, string, CancellationToken, Task<InstanceStateFingerprint?>> StateByKey =
            EF.CompileAsyncQuery((WorkflowDbContext context, string key, CancellationToken ct) =>
                context.Set<Instance>()
                    .AsNoTracking()
                    .Where(i => i.Key == key)
                    .OrderByDescending(i => i.CreatedAt)
                    .Select(i => new InstanceStateFingerprint(
                        i.Id,
                        i.Key,
                        i.EffectiveState,
                        i.Status,
                        i.EffectiveStatus,
                        i.FlowVersion,
                        i.ChildCorrelations.Any(c => !c.IsCompleted && c.SubFlowType == SubFlowType.SubFlow),
                        i.ChildCorrelations.Count,
                        i.ChildCorrelations.Count(c => c.IsCompleted),
                        i.ChildCorrelations.Select(c => c.CompletedAt).Max(),
                        i.ChildCorrelations.Select(c => c.SubFlowStateChangedAt).Max(),
                        i.HasActiveIncident,
                        i.LongPollAckToken != null,
                        i.DataSequence))
                    .FirstOrDefault());

        public readonly Func<WorkflowDbContext, Guid, CancellationToken, Task<InstanceGetFingerprint?>> GetById =
            EF.CompileAsyncQuery((WorkflowDbContext context, Guid id, CancellationToken ct) =>
                context.Set<Instance>()
                    .AsNoTracking()
                    .Where(i => i.Id == id)
                    .Select(GetFingerprintProjection)
                    .FirstOrDefault());

        public readonly Func<WorkflowDbContext, string, CancellationToken, Task<InstanceGetFingerprint?>> GetByKey =
            EF.CompileAsyncQuery((WorkflowDbContext context, string key, CancellationToken ct) =>
                context.Set<Instance>()
                    .AsNoTracking()
                    .Where(i => i.Key == key)
                    .OrderByDescending(i => i.CreatedAt)
                    .Select(GetFingerprintProjection)
                    .FirstOrDefault());

        public readonly Func<WorkflowDbContext, Guid, CancellationToken, Task<InstanceDataFingerprint?>> DataById =
            EF.CompileAsyncQuery((WorkflowDbContext context, Guid id, CancellationToken ct) =>
                context.Set<Instance>()
                    .AsNoTracking()
                    .Where(i => i.Id == id)
                    .Select(i => new InstanceDataFingerprint(
                        i.Id,
                        i.Key,
                        i.DataSequence,
                        i.FlowVersion,
                        i.EffectiveState,
                        i.ChildCorrelations.Any(c => !c.IsCompleted && c.SubFlowType == SubFlowType.SubFlow)))
                    .FirstOrDefault());

        public readonly Func<WorkflowDbContext, string, CancellationToken, Task<InstanceDataFingerprint?>> DataByKey =
            EF.CompileAsyncQuery((WorkflowDbContext context, string key, CancellationToken ct) =>
                context.Set<Instance>()
                    .AsNoTracking()
                    .Where(i => i.Key == key)
                    .OrderByDescending(i => i.CreatedAt)
                    .Select(i => new InstanceDataFingerprint(
                        i.Id,
                        i.Key,
                        i.DataSequence,
                        i.FlowVersion,
                        i.EffectiveState,
                        i.ChildCorrelations.Any(c => !c.IsCompleted && c.SubFlowType == SubFlowType.SubFlow)))
                    .FirstOrDefault());
    }

    /// <inheritdoc />
    public async Task<Instance?> FindByIdentifierWithFullDataAsync(string? identifier,
        CancellationToken cancellationToken = default)
    {
        var dbSet = await GetDbSetAsync();
        var query = dbSet
            .Include(i => i.DataList)
            .Include(i => i.ChildCorrelations.Where(c => !c.IsCompleted))
            .AsSplitQuery();

        if (Guid.TryParse(identifier, out var instanceId))
        {
            var response = await query
                .FirstOrDefaultAsync(
                    p => p.Id == instanceId,
                    cancellationToken);
            if (response != null)
            {
                return response;
            }
        }

        // Key is not unique across terminal/historical rows; OrderByDescending(CreatedAt)
        // keeps the fallback deterministic by returning the most recent instance for the key.
        return await query
            .Where(p => p.Key == identifier)
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Instance?> FindByIdentifierForDataAppendAsync(string? identifier,
        CancellationToken cancellationToken = default)
    {
        // The publish path's load: tracked (tags / ModifiedAt are saved through it) but without
        // DataList — the version-exists check reads version strings only (FindDataVersionAsync) and the
        // new row goes through the write funnel, which reads its own head under the row lock.
        var dbSet = await GetDbSetAsync();
        var query = dbSet
            .Include(i => i.ChildCorrelations.Where(c => !c.IsCompleted))
            .AsSplitQuery();

        if (Guid.TryParse(identifier, out var instanceId))
        {
            var response = await query
                .FirstOrDefaultAsync(
                    p => p.Id == instanceId,
                    cancellationToken);
            if (response != null)
            {
                response.MarkDataPartiallyLoaded();
                return response;
            }
        }

        // Key is not unique across terminal/historical rows; OrderByDescending(CreatedAt)
        // keeps the fallback deterministic by returning the most recent instance for the key.
        var byKey = await query
            .Where(p => p.Key == identifier)
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);
        byKey?.MarkDataPartiallyLoaded();
        return byKey;
    }

    /// <inheritdoc />
    public async Task<string?> FindDataVersionAsync(Guid instanceId, string? version,
        CancellationToken cancellationToken = default)
    {
        var context = await GetDbContextAsync();
        var rows = context.InstancesData.AsNoTracking().Where(d => d.InstanceId == instanceId);

        // The numbers narrow the candidates in SQL; FindBestMatch still decides among them, so the answer is the one
        // over every stored version (InstanceDataVersionNumbers.CandidatesFor).
        var versions = await Narrow(rows, InstanceDataVersionNumbers.CandidatesFor(version))
            .Select(d => d.Version)
            .Distinct()
            .ToListAsync(cancellationToken);

        return InstanceDataVersionComparer.FindBestMatch(versions, version);

        static IQueryable<InstanceData> Narrow(IQueryable<InstanceData> rows, InstanceDataVersionCandidates candidates)
        {
            if (candidates.IsAll)
                return rows;

            if (candidates.Major is not { } major)
                return rows.Where(d => d.Major == null);

            if (candidates.Minor is not { } minor)
                return rows.Where(d => d.Major == null || d.Major == major);

            if (candidates.Patch is not { } patch)
                return rows.Where(d => d.Major == null || (d.Major == major && d.Minor == minor));

            if (candidates.PackagePattern is not { } package)
                return rows.Where(d => d.Major == null || (d.Major == major && d.Minor == minor && d.Patch == patch));

            return rows.Where(d => d.Major == null
                                   || (d.Major == major && d.Minor == minor && d.Patch == patch)
                                   || Regex.IsMatch(d.Version, package));
        }
    }

    /// <inheritdoc />
    public async Task<InstanceData?> FindDataByVersionAsync(Guid instanceId, string? version,
        CancellationToken cancellationToken = default)
    {
        var resolved = await FindDataVersionAsync(instanceId, version, cancellationToken);
        if (resolved is null)
        {
            return null;
        }

        var context = await GetDbContextAsync();
        return await context.InstancesData
            .AsNoTracking()
            .Where(d => d.InstanceId == instanceId && d.Version == resolved)
            .OrderByDescending(d => d.Sequence)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Finds active instance data with smart version matching.
    /// </summary>
    /// <param name="key">The instance key to search for</param>
    /// <param name="version">The version to search for. Supports:
    /// <list type="bullet">
    ///     <item><description>Full version (e.g., "1.0.0-pkg.1.17.0+account"): Exact match</description></item>
    ///     <item><description>Artifact version (e.g., "1.0.0" or "1.0.0-alpha.1"): Returns highest pkg version for that artifact; a stored bare artifact row is returned only when no pkg row exists (see <see cref="InstanceDataVersionComparer.FindBestMatch"/>)</description></item>
    ///     <item><description>Partial version (e.g., "1.0"): Returns highest version matching the prefix</description></item>
    /// </list>
    /// </param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests</param>
    /// <returns>The matched instance and data model, or null if not found</returns>
    public async Task<InstanceAndDataModel?> FindActiveDataAsync(string key, string version,
        CancellationToken cancellationToken = default)
    {
        // If full version → exact match
        if (InstanceDataVersionComparer.IsFullVersion(version))
            return await FindActiveDataByExactVersionAsync(key, version, cancellationToken);

        // For artifact or partial version → two-phase resolution: SQL narrows, the canonical
        // comparer decides. Phase 1 projects only the version strings (no jsonb payloads —
        // under the full-merge model every historical payload is a complete state copy, so
        // materializing all candidates was the real cost). Phase 2 fetches exactly the one
        // winning row. FindBestMatch stays the single source of truth for version semantics.
        var candidateVersions = await GetActiveVersionsByKeyAsync(key, cancellationToken);

        if (candidateVersions.Count == 0)
            return null;

        var bestMatchVersion = InstanceDataVersionComparer.FindBestMatch(candidateVersions, version);

        if (string.IsNullOrEmpty(bestMatchVersion))
            return null;

        return await FindActiveDataByExactVersionAsync(key, bestMatchVersion, cancellationToken);
    }

    /// <summary>
    /// Loads the one active data row of <paramref name="key"/> stored under exactly
    /// <paramref name="version"/>. Several rows can share a version string (each version line has its own
    /// <c>Sequence</c>), so the highest sequence wins — the most recent write of that version,
    /// chosen the same way on every call.
    /// </summary>
    private async Task<InstanceAndDataModel?> FindActiveDataByExactVersionAsync(string key, string version,
        CancellationToken cancellationToken)
    {
        var context = await GetDbContextAsync();
        return await context.Instances
            .Where(i => i.Status == InstanceStatus.Active && i.Key == key)
            .Join(context.InstancesData,
                i => i.Id,
                d => d.InstanceId,
                (i, d) => new { Instance = i, Data = d })
            .Where(x => x.Data.Version == version)
            .OrderByDescending(x => x.Data.Sequence)
            .Select(x => new InstanceAndDataModel
            {
                Instance = x.Instance,
                InstanceData = x.Data
            })
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<List<string>> GetActiveVersionsByKeyAsync(string key,
        CancellationToken cancellationToken = default)
    {
        var context = await GetDbContextAsync();
        return await context.Instances
            .Where(i => i.Status == InstanceStatus.Active && i.Key == key)
            .Join(context.InstancesData,
                i => i.Id,
                d => d.InstanceId,
                (i, d) => d.Version)
            .Distinct()
            .AsNoTracking()
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<List<PublishedComponentVersion>> GetActiveComponentVersionsAsync(
        CancellationToken cancellationToken = default)
    {
        var context = await GetDbContextAsync();

        // One entry per (key, version), dated by its most recent write — the same grouping as the version
        // page (GetVersionsPagedAsync), so a list and a component's version page count the same versions.
        return await context.Instances
            .Where(i => i.Status == InstanceStatus.Active && i.Key != null)
            .Join(context.InstancesData,
                i => i.Id,
                d => d.InstanceId,
                (i, d) => new { Key = i.Key!, d.Version, d.EnteredAt })
            .GroupBy(x => new { x.Key, x.Version })
            .Select(g => new { g.Key.Key, g.Key.Version, PublishedAt = g.Max(x => x.EnteredAt) })
            .OrderBy(x => x.Key)
            .ThenByDescending(x => x.PublishedAt)
            .ThenBy(x => x.Version)
            .Select(x => new PublishedComponentVersion(x.Key, x.Version, x.PublishedAt))
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<InstanceData?> FindLatestDataByKeyAsync(string key,
        CancellationToken cancellationToken = default)
    {
        var context = await GetDbContextAsync();

        // No status filter on purpose: a registry transition commits with the instance Busy, and a
        // Faulted one still carries the pointer its last committed row set.
        var newestInstanceId = context.Instances
            .Where(i => i.Key == key)
            .OrderByDescending(i => i.CreatedAt)
            .ThenByDescending(i => i.Id)
            .Select(i => i.Id)
            .Take(1);

        return await context.InstancesData
            .AsNoTracking()
            .Where(d => newestInstanceId.Contains(d.InstanceId))
            .OrderByDescending(d => d.IsLatest)
            .ThenByDescending(d => d.EnteredAt)
            .ThenByDescending(d => d.Sequence)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<IQueryable<Instance>> GetFilteredQueryAsync(
        string? filter,
        SchemaFilterContext? schemaContext = null,
        CancellationToken cancellationToken = default)
    {
        // Apply PostgreSQL native JSON filters if provided.
        //
        // There is deliberately no fallback here. This method used to catch ArgumentException /
        // FormatException / DbUpdateException and retry through InstanceFilterSpecification, which
        // resolved an unparseable filter to Expression.Constant(true) — i.e. WHERE true. A caller
        // who asked to narrow a query silently received every row with HTTP 200. Callers validate
        // via InstanceQueryValidator before reaching here, so a throw at this point is a genuine
        // defect and must surface.
        if (!string.IsNullOrWhiteSpace(filter))
        {
            var filteredInstances = (await GetDbSetAsync())
                .ApplyFilters(
                    filter,
                    jsonColumnName: "Data",
                    tableName: "InstancesData",
                    schema: currentSchema.Name ?? DefaultSchemaName,
                    schemaValidator: schemaValidator,
                    schemaContext: schemaContext
                );

            return IncludeListData(filteredInstances);
        }

        var standardDbSet = await GetDbSetAsync();
        return IncludeListData(standardDbSet);
    }

    public async Task<HateoasPagedList<Instance>> GetPagedResultsAsync(
        int page,
        int pageSize,
        string? filter,
        string? groupBy = null,
        string? aggregations = null,
        CancellationToken cancellationToken = default,
        SchemaFilterContext? schemaContext = null)
    {
        var result = await GetPagedResultsWithGroupsAsync(page, pageSize, filter, groupBy,
            aggregations, null, schemaContext, cancellationToken);
        return result.PagedList;
    }

    public async Task<(HateoasPagedList<Instance> PagedList, List<GroupSummary>? Groups)> GetPagedResultsWithGroupsAsync(
        int page,
        int pageSize,
        string? filter,
        string? groupBy = null,
        string? aggregations = null,
        string? sort = null,
        SchemaFilterContext? schemaContext = null,
        CancellationToken cancellationToken = default)
    {
        var request = BuildRequestFromString(filter, groupBy, aggregations, sort, schemaContext);
        return await GetPagedResultsWithGroupsAsync(page, pageSize, request, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<(HateoasPagedList<Instance> PagedList, List<GroupSummary>? Groups)> GetPagedResultsWithGroupsAsync(
        int page,
        int pageSize,
        string? filter,
        string? groupBy,
        string? aggregations,
        string? sort,
        SchemaFilterContext? schemaContext,
        Definitions.GraphQL.GraphQLFilterNode rowPredicate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rowPredicate);
        var request = BuildRequestFromString(filter, groupBy, aggregations, sort, schemaContext);
        request.RowPredicate = rowPredicate;
        return await GetPagedResultsWithGroupsAsync(page, pageSize, request, cancellationToken);
    }

    /// <summary>
    /// Parses the string list route (filter as plain node, envelope or legacy form; groupBy; aggregations; sort)
    /// into one request. Shared by both string overloads so the row-security route parses exactly like the
    /// unrestricted one.
    /// </summary>
    private static Definitions.GraphQL.GraphQLFilterRequest BuildRequestFromString(
        string? filter, string? groupBy, string? aggregations, string? sort, SchemaFilterContext? schemaContext)
    {
        var request = GraphQLFilterParser.ParseRequest(null, groupBy, aggregations);
        if (!string.IsNullOrWhiteSpace(filter))
        {
            InputValidator.ValidateFilters(filter);
            request.Filter = FilterFormatDetector.DetectFormat(filter) switch
            {
                FilterFormat.Legacy => FilterFormatDetector.ConvertLegacyToGraphQL(filter),
                FilterFormat.GraphQL => GraphQLFilterParser.TryParseRequest(filter, out var parsed) && parsed != null
                    ? parsed.Filter : GraphQLFilterParser.ParseFilter(filter),
                _ => throw new FilterCompilationException("Filter format is not recognized.")
            };
        }
        request.OrderBy = GraphQLFilterParser.ParseOrderBy(sort);
        request.SchemaContext = schemaContext;
        return request;
    }

    /// <summary>
    /// The single row-security merge point (vnext#1107): returns a request whose filter is the caller's filter
    /// AND <see cref="Definitions.GraphQL.GraphQLFilterRequest.RowPredicate"/>, or the request itself when it
    /// carries no row predicate (byte-identical SQL). The caller's request object is not mutated.
    /// </summary>
    /// <exception cref="FilterCompilationException">
    /// The row predicate contains an empty node or an operator-less condition — the engine reads those as
    /// "no restriction", so they are refused before any SQL is built.
    /// </exception>
    private static Definitions.GraphQL.GraphQLFilterRequest ApplyRowPredicate(Definitions.GraphQL.GraphQLFilterRequest request)
    {
        var rowPredicate = request.RowPredicate;
        if (rowPredicate == null)
            return request;
        if (ContainsEmptyClause(rowPredicate))
            throw new FilterCompilationException("row predicate contains an empty clause");

        var callerFilter = request.Filter;
        return new Definitions.GraphQL.GraphQLFilterRequest
        {
            Filter = callerFilter is null || callerFilter.NodeType == Definitions.GraphQL.FilterNodeType.Empty
                ? rowPredicate
                : new Definitions.GraphQL.GraphQLFilterNode { And = [callerFilter, rowPredicate] },
            GroupBy = request.GroupBy,
            Aggregations = request.Aggregations,
            OrderBy = request.OrderBy,
            SchemaContext = request.SchemaContext
        };
    }

    /// <inheritdoc />
    public async Task<bool> IsVisibleAsync(
        Guid instanceId,
        Definitions.GraphQL.GraphQLFilterNode predicate,
        SchemaFilterContext? schemaContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        // The same merge point as the list (empty-clause guard included); the instance is pinned inside the compiler
        // by a uuid-typed condition, never by a caller-style `id` filter (that column binds text).
        var request = ApplyRowPredicate(new Definitions.GraphQL.GraphQLFilterRequest
        {
            RowPredicate = predicate,
            SchemaContext = schemaContext
        });
        var context = await GetDbContextAsync();
        var schema = currentSchema.Name ?? DefaultSchemaName;
        var readOptions = queryOptions?.CurrentValue ?? new InstanceQueryOptions();
        var selected = await UnifiedFilterService.ExecutePageIdsAsync(
            context, request, schema, 1, 1, schemaValidator, instanceId, readOptions.LatestJoin, cancellationToken);
        return selected.Ids.Count == 1 && selected.Ids[0] == instanceId;
    }

    private static bool ContainsEmptyClause(Definitions.GraphQL.GraphQLFilterNode node) => node.NodeType switch
    {
        Definitions.GraphQL.FilterNodeType.And => node.And!.Exists(ContainsEmptyClause),
        Definitions.GraphQL.FilterNodeType.Or => node.Or!.Exists(ContainsEmptyClause),
        Definitions.GraphQL.FilterNodeType.Not => ContainsEmptyClause(node.Not!),
        Definitions.GraphQL.FilterNodeType.Condition => node.Attributes!.Values.Any(IsEmptyCondition),
        _ => true
    };

    /// <summary>
    /// A field condition that compiles to no SQL somewhere: null, no operator and no nested field, or a nested
    /// field that is itself empty. Nested conditions are walked the way the compiler walks them, so an
    /// operator-less nested object never reaches the engine as "no restriction".
    /// </summary>
    private static bool IsEmptyCondition(Definitions.GraphQL.FieldCondition? condition) =>
        condition is null
        || (!condition.GetOperators().Any() && condition.NestedConditions is not { Count: > 0 })
        || (condition.NestedConditions is { Count: > 0 } nested && nested.Values.Any(IsEmptyNestedValue));

    /// <summary>
    /// A nested condition value (JSON extension data). The compiler only reads a JSON object; anything else, an
    /// object without keys, or an object holding an empty nested field compiles to nothing for that path.
    /// </summary>
    private static bool IsEmptyNestedValue(object? value)
    {
        if (value is not JsonElement { ValueKind: JsonValueKind.Object } element)
            return true;

        var any = false;
        foreach (var property in element.EnumerateObject())
        {
            any = true;
            if (!Definitions.GraphQL.GraphQLJsonFilterService.IsOperator(property.Name)
                && IsEmptyNestedValue(property.Value))
                return true;
        }

        return !any;
    }

    /// <summary>
    /// Gets paged results with optional groups using parsed GraphQL filter request (optimized - avoids parse-serialize cycle)
    /// </summary>
    public async Task<(HateoasPagedList<Instance> PagedList, List<GroupSummary>? Groups)> GetPagedResultsWithGroupsAsync(
        int page,
        int pageSize,
        Definitions.GraphQL.GraphQLFilterRequest? request,
        CancellationToken cancellationToken = default)
    {
        var context = await GetDbContextAsync();
        var dbSet = await GetDbSetAsync();

        var schema = currentSchema.Name ?? DefaultSchemaName;

        request = ApplyRowPredicate(request ?? new Definitions.GraphQL.GraphQLFilterRequest());
        var readOptions = queryOptions?.CurrentValue ?? new InstanceQueryOptions();
        if (readOptions.IdentityPaging && !readOptions.DisabledSchemas.Contains(schema, StringComparer.Ordinal) &&
            request.GroupBy?.GetFields().Count is not > 0 && request.Aggregations?.HasAggregations != true)
        {
            var selected = await UnifiedFilterService.ExecutePageIdsAsync(
                context, request, schema, page, pageSize, schemaValidator, cancellationToken, readOptions.LatestJoin);
            var hydrated = await LoadDataListAndPreserveOrderAsync(selected.Ids, cancellationToken);
            return (new HateoasPagedList<Instance>(
                MarkListIfPartiallyLoaded(hydrated), page, pageSize, selected.HasNext), null);
        }
        var response = await UnifiedFilterService.ExecuteRequestAsync(
            context,
            dbSet,
            request ?? new Definitions.GraphQL.GraphQLFilterRequest(),
            "Data",
            schema,
            includeFunc: null,
            applyOrderBy: (q, orderBy) => InstanceOrderByApplicator.Apply(q, orderBy),
            applyOrderByRaw: (ctx, sch, orderBy) =>
            {
                if (orderBy == null) return ((WorkflowDbContext)ctx).Instances.AsQueryable();
                var clause = GraphQLJsonFilterService.BuildOrderByClause(orderBy, sch, schemaContext: request?.SchemaContext);
                if (string.IsNullOrEmpty(clause)) return ((WorkflowDbContext)ctx).Instances.AsQueryable();
                return ((WorkflowDbContext)ctx).Instances
                    .FromSqlRaw($"SELECT s.* FROM \"{sch}\".\"Instances\" s ORDER BY {clause}")
                    .AsNoTracking();
            },
            schemaValidator,
            cancellationToken, page, pageSize);

        // Handle GroupBy response
        if (response.Groups is { Count: > 0 })
        {
            var groups = new List<GroupSummary>(response.Groups.Count);
            var groupByFields = request?.GroupBy?.GetFields() ?? new List<string>();

            foreach (var group in response.Groups)
            {
                var summary = new GroupSummary();

                // Concatenate all groupBy field values for the name
                if (groupByFields.Count > 0 && group.Keys.Count > 0)
                {
                    var keyValues = new List<string>();
                    foreach (var field in groupByFields)
                    {
                        if (group.Keys.TryGetValue(field, out var keyValue) && keyValue != null)
                        {
                            keyValues.Add(keyValue.ToString() ?? string.Empty);
                        }
                    }
                    summary.Name = string.Join("_", keyValues);
                }
                if (group.Keys.Count > 0)
                    summary.Keys = new Dictionary<string, object?>(group.Keys);
                // Map aggregations
                if (group.Aggregations != null)
                {
                    summary.Count = group.Aggregations.Count;
                    summary.Sum = group.Aggregations.Sum;
                    summary.Avg = group.Aggregations.Avg;
                    summary.Min = group.Aggregations.Min;
                    summary.Max = group.Aggregations.Max;
                }

                groups.Add(summary);
            }

            return (new HateoasPagedList<Instance>(
                new List<Instance>(),
                page,
                pageSize,
                false), groups);
        }

        var items = await LoadDataListAndPreserveOrderAsync(response.Data?.Select(i => i.Id).ToList() ?? [], cancellationToken);
        return (new HateoasPagedList<Instance>(
            MarkListIfPartiallyLoaded(items), page, pageSize, response.HasNextPage), null);
    }


    public Task<Result<Instance>> GetActiveAsync(string identifier, CancellationToken cancellationToken = default)
        => GetUnfinishedAsync(identifier, admitFaulted: false, cancellationToken);

    /// <inheritdoc />
    public Task<Result<Instance>> GetActiveOrFaultedAsync(string identifier, CancellationToken cancellationToken = default)
        => GetUnfinishedAsync(identifier, admitFaulted: true, cancellationToken);

    private async Task<Result<Instance>> GetUnfinishedAsync(
        string identifier, bool admitFaulted, CancellationToken cancellationToken)
    {
        var instanceResult = await GetResultAsync(identifier, includeDetails: true, cancellationToken);

        if (!instanceResult.IsSuccess)
        {
            return instanceResult;
        }

        var instance = instanceResult.Value!;

        if (instance.IsCompleted && !(admitFaulted && instance.Status.Equals(InstanceStatus.Faulted)))
        {
            return Result<Instance>.Fail(Error.Validation(
                WorkflowErrorCodes.InstanceCompleted,
                $"Instance {identifier} is already completed with status: {instance.Status.Code}",
                identifier));
        }

        return Result<Instance>.Ok(instance);
    }

    /// <summary>
    /// Gets an instance by ID using Result pattern.
    /// Returns Result.NotFound if instance doesn't exist.
    /// </summary>
    /// <inheritdoc />
    public async Task<Result<Instance>> GetResultAsReadOnlyAsync(
        string identifier,
        CancellationToken cancellationToken = default)
    {
        var instance = await FindByIdentifierAsReadOnlyAsync(identifier, cancellationToken);

        if (instance is null)
        {
            return Result<Instance>.Fail(Error.NotFound(
                WorkflowErrorCodes.InstanceNotFound,
                $"Instance with ID {identifier} not found",
                identifier));
        }

        return Result<Instance>.Ok(instance);
    }

    public async Task<Result<Instance>> GetResultAsync(string identifier, bool includeDetails = true,
        CancellationToken cancellationToken = default)
    {
        // includeDetails used to be accepted and ignored — every caller paid the full
        // DataList + ChildCorrelations split-query load. False now really means lean.
        var instance = includeDetails
            ? await FindByIdentifierAsync(identifier, cancellationToken)
            : await FindLeanByIdentifierAsync(identifier, cancellationToken);

        if (instance is null)
        {
            return Result<Instance>.Fail(Error.NotFound(
                WorkflowErrorCodes.InstanceNotFound,
                $"Instance with ID {identifier} not found",
                identifier));
        }

        return Result<Instance>.Ok(instance);
    }

    public async Task<List<InstanceAndDataModel>> GetActiveDataListAsync(CancellationToken cancellationToken = default)
    {
        var context = await GetDbContextAsync();
        return await context.Instances
            .Where(i => i.Status == InstanceStatus.Active)
            .Join(context.InstancesData,
                i => i.Id,
                d => d.InstanceId,
                (i, d) => new InstanceAndDataModel
                {
                    Instance = i,
                    InstanceData = d
                })
            .AsNoTracking()
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<List<ActiveInstanceDataSummary>> GetActiveDataSummariesPagedAsync(
        int skip, int take, CancellationToken cancellationToken = default)
    {
        var context = await GetDbContextAsync();
        var raw = await context.Instances
            .Where(i => i.Status == InstanceStatus.Active)
            .OrderBy(i => i.Id)
            .Join(context.InstancesData,
                i => i.Id,
                d => d.InstanceId,
                (i, d) => new
                {
                    i.Key,
                    i.FlowVersion,
                    i.Tags,
                    i.CreatedAt,
                    i.ModifiedAt,
                    // The whole row, not d.Data.Json: a scalar projection skips entity
                    // materialization, so x-encryption tokens would never be opened.
                    Row = d
                })
            .AsNoTracking()
            .Skip(skip)
            .Take(take)
            .ToListAsync(cancellationToken);

        return raw.Select(r => new ActiveInstanceDataSummary(
            r.Key,
            r.FlowVersion,
            r.Tags,
            r.CreatedAt,
            r.ModifiedAt,
            r.Row.Data.JsonElement.Clone(),
            r.Row.Version,
            r.Row.IsLatest))
            .ToList();
    }

    public async Task<List<ComponentVersionSummary>> GetVersionsPagedAsync(
        string key, int skip, int take, CancellationToken cancellationToken = default)
    {
        var context = await GetDbContextAsync();

        // One entry per version string — the same set GetActiveVersionsByKeyAsync lists — so a page and that
        // count agree; a version written more than once is dated by its most recent write.
        var raw = await context.Instances
            .Where(i => i.Status == InstanceStatus.Active && i.Key == key)
            .Join(context.InstancesData,
                i => i.Id,
                d => d.InstanceId,
                (i, d) => new
                {
                    d.Version,
                    d.IsLatest,
                    i.FlowVersion,
                    d.EnteredAt
                })
            .GroupBy(x => x.Version)
            .Select(g => new
            {
                Version = g.Key,
                IsLatest = g.Max(x => x.IsLatest ? 1 : 0),
                FlowVersion = g.Max(x => x.FlowVersion),
                PublishedAt = g.Max(x => x.EnteredAt)
            })
            .OrderByDescending(x => x.PublishedAt)
            .ThenBy(x => x.Version)
            .Skip(skip)
            .Take(take)
            .ToListAsync(cancellationToken);

        return raw.Select(r => new ComponentVersionSummary(r.Version, r.IsLatest == 1, r.FlowVersion, r.PublishedAt))
                  .ToList();
    }

    /// <inheritdoc />
    public async Task<HateoasPagedList<InstanceData>> GetDataHistoryPagedAsync(
        Guid instanceId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        if (page < 1) page = 1;
        if (pageSize < 1) pageSize = 1;

        var context = await GetDbContextAsync();

        // N+1 read: one extra row tells us whether a next page exists without a COUNT(*).
        // Whole entities, not a projection: the exposure pass works on the row as stored.
        var rows = await context.InstancesData
            .AsNoTracking()
            .Where(d => d.InstanceId == instanceId)
            .OrderByDescending(d => d.EnteredAt)
            .ThenByDescending(d => d.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize + 1)
            .ToListAsync(cancellationToken);

        var hasNext = rows.Count > pageSize;
        if (hasNext)
            rows.RemoveAt(rows.Count - 1);

        return new HateoasPagedList<InstanceData>(rows, page, pageSize, hasNext);
    }

    /// <inheritdoc />
    public async Task<InstanceData?> FindDataRowAsync(
        Guid instanceId,
        Guid rowId,
        CancellationToken cancellationToken = default)
    {
        var context = await GetDbContextAsync();
        return await context.InstancesData
            .AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == rowId && d.InstanceId == instanceId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> AnyActiveByKeyAsync(string key, Guid excludeInstanceId,
        CancellationToken cancellationToken = default)
    {
        var context = await GetDbContextAsync();
        return await context.Instances.AnyAsync(
            i => i.Key == key
                 && i.Id != excludeInstanceId
                 && (i.Status == InstanceStatus.Active || i.Status == InstanceStatus.Busy),
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<List<string>> GetActiveFlowKeysAsync(CancellationToken cancellationToken = default)
    {
        var context = await GetDbContextAsync();
        return await context.Instances
            .Where(i => i.Status == InstanceStatus.Active)
            .Select(i => i.Key!)
            .Distinct()
            .AsNoTracking()
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<List<InstanceKeyModel>> GetActiveInstanceKeysAsync(CancellationToken cancellationToken = default)
    {
        var context = await GetDbContextAsync();
        return await context.Instances
            .Where(i => i.Status == InstanceStatus.Active)
            .Join(context.InstancesData,
                i => i.Id,
                d => d.InstanceId,
                (i, d) => new { Instance = i, Data = d })
            .Where(x => x.Data.IsLatest)
            .Select(x => new InstanceKeyModel(x.Instance.Key!, x.Data.Version))
            .AsNoTracking()
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Loads DataList for instances (ordered by id list) and returns list in the same order. Used when ORDER BY must be preserved (EF Include breaks order).
    /// </summary>
    private async Task<List<Instance>> LoadDataListAndPreserveOrderAsync(List<Guid> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
            return [];
        var dbSet = await GetDbSetAsync();
        var instancesWithData = await IncludeListData(
                dbSet.Where(i => ids.Contains(i.Id)))
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        var byId = instancesWithData.ToDictionary(i => i.Id);
        // READ COMMITTED permits deletion between identity selection and hydration. Preserve the
        // selected order for surviving rows instead of turning that race into KeyNotFoundException.
        return ids.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
    }


    /// <inheritdoc />
    public async Task<List<HumanTaskCandidate>> GetHumanTaskCandidatesAcrossFlowsAsync(
        IReadOnlyList<string> flowKeys,
        int perFlowLimit,
        int maxFlowsPerStatement,
        CancellationToken cancellationToken = default)
    {
        // Argument guards, not configuration validation — the configured values are already checked
        // at startup (HumanTaskFunctionOptions, ValidateOnStart). These exist because this is a
        // public repository method and the batching loop below advances by maxFlowsPerStatement:
        // a 0 leaves the offset where it was and spins forever, holding a connection, with nothing
        // in any log to find. A caller that gets this wrong should learn about it immediately.
        ArgumentOutOfRangeException.ThrowIfLessThan(perFlowLimit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxFlowsPerStatement, 1);

        if (flowKeys.Count == 0)
            return [];

        // Resolve every flow's physical schema through ICurrentSchema rather than re-deriving the
        // naming rule here: the mapping is the platform's, and a second spelling of it would drift
        // the day the rule changes.
        //
        // No existence check, deliberately. "This flow is published" and "its schema is migrated"
        // are the same fact, maintained from both directions:
        //
        //   * DefinitionAppService.PublishAsync migrates the new flow's schema BEFORE it writes the
        //     definition instance, and returns on failure — so a row in sys-flows cannot exist
        //     without its schema.
        //   * DbMigrator's SchemaMigrationRunner discovers domain schemas FROM sys-flows and
        //     migrates every one of them, which is also what brings an existing schema up to a newer
        //     migration set on deploy.
        //
        // Every flow therefore has the same table shape, and flowKeys comes from that very table, so
        // probing pg_class for an "Instances" relation would spend a round trip per cache miss
        // re-deriving a guarantee two writers already keep. If the invariant were ever broken by
        // something outside the runtime (a partial restore, a hand-dropped schema) the statement
        // fails and the request answers 500 — which is exactly what the per-flow form did too, since
        // its query was not isolated either.
        var targets = new List<(string Flow, string Schema)>(flowKeys.Count);
        foreach (var flowKey in flowKeys)
        {
            if (!IsSafeSqlIdentifier(flowKey))
            {
                // Cannot be embedded as a literal, and a flow key that is not a plain identifier is
                // not something this runtime creates. Skipped rather than escaped — the whole point
                // of this statement is that nothing in it comes from a request — but never
                // silently: a flow missing from the list looks exactly like a flow with no work.
                logger.HumanTaskScanSkippedFlowKey(flowKey);
                continue;
            }

            using (currentSchema.Change(flowKey))
            {
                var schema = currentSchema.Name;
                if (!string.IsNullOrEmpty(schema) && IsSafeSqlIdentifier(schema))
                    targets.Add((flowKey, schema));
            }
        }

        if (targets.Count == 0)
            return [];

        // The provider resolves a context as (unit of work, schema) and refuses an unset schema, so
        // one has to be current even though every statement below names its schemas explicitly.
        // Any target does: they are all schemas of the SAME database, which is the whole premise of
        // reading them on one connection.
        using (currentSchema.Change(targets[0].Flow))
        {
            var context = await GetDbContextAsync();

            // ONE connection for the whole scan, held explicitly across the batches below. Without
            // this each command would take and return a connection of its own, which is the
            // behaviour this method exists to remove.
            var openedHere = context.Database.GetDbConnection().State != System.Data.ConnectionState.Open;
            if (openedHere)
                await context.Database.OpenConnectionAsync(cancellationToken);

            try
            {
                var candidates = new List<HumanTaskCandidate>();
                for (var offset = 0; offset < targets.Count; offset += maxFlowsPerStatement)
                {
                    var batch = targets.GetRange(offset, Math.Min(maxFlowsPerStatement, targets.Count - offset));
                    candidates.AddRange(await ScanBatchAsync(context, batch, perFlowLimit, cancellationToken));
                }

                return candidates;
            }
            finally
            {
                if (openedHere)
                    await context.Database.CloseConnectionAsync();
            }
        }
    }

    /// <summary>
    /// One statement, one round trip: a <c>UNION ALL</c> whose arms are the batch's schemas.
    /// </summary>
    /// <remarks>
    /// Each arm is a parenthesised subquery so <c>ORDER BY … LIMIT</c> binds per schema, exactly as
    /// the per-schema form did. The predicate is the shared <see cref="HumanTaskQuerySql.Predicate"/>
    /// verbatim in every arm — the partial index is matched by proving implication over the
    /// predicate's parse tree, and each arm is planned independently, so every arm keeps its
    /// index-only scan. Verified with EXPLAIN; see docs/runtime/human-task-function.md.
    /// <para>
    /// The flow key travels back as a literal column because the caller has to know which schema a
    /// candidate came from, and after the union the rows are otherwise indistinguishable. Both the
    /// key and the schema name are validated identifiers (<see cref="IsSafeSqlIdentifier"/>); no
    /// value in this statement comes from a request.
    /// </para>
    /// </remarks>
    private static async Task<List<HumanTaskCandidate>> ScanBatchAsync(
        WorkflowDbContext context,
        List<(string Flow, string Schema)> batch,
        int perFlowLimit,
        CancellationToken cancellationToken)
    {
        var sql = new StringBuilder(batch.Count * 200);
        for (var i = 0; i < batch.Count; i++)
        {
            if (i > 0)
                sql.Append(" UNION ALL ");

            sql.Append("(SELECT '").Append(batch[i].Flow).Append("' AS \"Flow\", \"Id\", \"Key\", \"Type\", \"CreatedAt\"")
               .Append(" FROM \"").Append(batch[i].Schema).Append("\".\"Instances\"")
               .Append(" WHERE ").Append(HumanTaskQuerySql.Predicate)
               .Append(" ORDER BY \"CreatedAt\" DESC LIMIT ").Append(perFlowLimit)
               .Append(')');
        }

        var rows = await context.Database
            .SqlQueryRaw<HumanTaskCandidateRaw>(sql.ToString())
            .ToListAsync(cancellationToken);

        return [.. rows.Select(r => new HumanTaskCandidate(
            r.Id, r.Key, InstanceType.FromCode(r.Type), r.CreatedAt, r.Flow))];
    }

    /// <summary>
    /// Whether an identifier may be embedded in SQL: letters, digits, underscore and hyphen only,
    /// non-empty, bounded by PostgreSQL's identifier length.
    /// </summary>
    /// <remarks>
    /// An allowlist, not an escape. <see cref="SanitizeIdentifier"/> strips quotes, which is enough
    /// for one interpolated schema under a caller that already controls it; this statement embeds
    /// many names AND a string literal, so anything not provably an identifier is dropped instead.
    /// </remarks>
    private static bool IsSafeSqlIdentifier(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 63)
            return false;

        return value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_' || c == '-');
    }

    /// <inheritdoc />
    public async Task<List<Instance>> GetForHumanTaskDescentAsync(
        IReadOnlyCollection<Guid> instanceIds,
        CancellationToken cancellationToken = default)
    {
        if (instanceIds.Count == 0)
            return [];

        var dbSet = await GetDbSetAsync();

        // The LATEST data row only — deliberately not IncludeListData.
        //
        // The descent reads exactly three things off these aggregates: the open blocking
        // correlation (Instance.Subflow), the current state, and LatestData for the humanTask block
        // and the authorization evaluator. None of them reads history. IncludeListData honours the
        // global WorkflowExecution:LatestOnlyInstanceLoading switch, which is OFF by default, so it
        // would pull every version of every candidate — and because the two collection includes are
        // one query, those rows multiply against the correlations. Measured on a seeded schema with
        // 20 versions per instance: 4 000 rows returned for a 200-candidate batch instead of 200.
        // The narrow include also lands on UX_InstancesData_Instance_IsLatest, the unique partial
        // index that exists for exactly this access.
        //
        // Split: the two collection includes in one statement would repeat each instance's latest
        // jsonb row once per open correlation. Today that product is ~1 (one data row, at most a
        // couple of open SubFlow correlations), so this costs two extra round trips per batch rather
        // than saving rows — the price of never letting the shape degrade into a Cartesian product.
        var instances = await dbSet
            .Where(i => instanceIds.Contains(i.Id))
            .Include(i => i.DataList.Where(d => d.IsLatest))
            .Include(i => i.ChildCorrelations
                .Where(c => !c.IsCompleted && c.SubFlowType == SubFlowType.SubFlow))
            .AsSplitQuery()
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        // Stamp the partial load so a future history reader fails fast instead of quietly answering
        // from one row — the same guard IncludeListData's latest-only branch relies on.
        foreach (var instance in instances)
        {
            instance.MarkDataPartiallyLoaded();
        }

        return instances;
    }

    /// <inheritdoc />
    public async Task<List<CorrelationWalkRow>> GetForCorrelationWalkAsync(
        IReadOnlyCollection<Guid> instanceIds,
        CancellationToken cancellationToken = default)
    {
        if (instanceIds.Count == 0)
            return [];

        var dbSet = await GetDbSetAsync();

        // Projected in SQL: four columns, no includes, no aggregate. A tree walk touches every node
        // of every level, so selecting whole rows multiplies the widest table in the schema by the
        // size of the tree for four values. No AsSplitQuery either — with no collections there is no
        // cartesian product to split, so a second round trip would cost one and buy nothing.
        return await dbSet
            .Where(i => instanceIds.Contains(i.Id))
            .AsNoTracking()
            .Select(i => new CorrelationWalkRow(
                i.Id,
                i.Key,
                i.CurrentState,
                i.Status,
                i.FlowVersion))
            .ToListAsync(cancellationToken);
    }

    private static string SanitizeIdentifier(string identifier)
    {
        return identifier.Replace("\"", "", StringComparison.Ordinal);
    }

    /// <inheritdoc />
    public async Task<long> CountAsync(
        string? filter,
        CancellationToken cancellationToken = default
    )
    {
        var query = await GetFilteredQueryAsync(filter, null, cancellationToken);
        return await query.LongCountAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<InstanceStatusCounts> GetStatusCountsAsync(
        string? filter,
        CancellationToken cancellationToken = default)
    {
        // Single round-trip: COUNT(*) FILTER (WHERE "Status" = …) per status, over the filtered set.
        // Reuses GetFilteredQueryAsync so the optional GraphQL/legacy filter (e.g. createdAt range)
        // is applied identically to CountAsync. GroupBy(_ => 1) collapses to a whole-set aggregate;
        // the i.Status == InstanceStatus.X comparison is the same value-converted predicate CountByStatusAsync uses.
        var query = await GetFilteredQueryAsync(filter, null, cancellationToken);
        var counts = await query
            .GroupBy(_ => 1)
            .Select(g => new InstanceStatusCounts(
                g.LongCount(i => i.Status == InstanceStatus.Active),
                g.LongCount(i => i.Status == InstanceStatus.Busy),
                g.LongCount(i => i.Status == InstanceStatus.Completed),
                g.LongCount(i => i.Status == InstanceStatus.Faulted),
                g.LongCount(i => i.Status == InstanceStatus.Passive)))
            .FirstOrDefaultAsync(cancellationToken);

        return counts ?? new InstanceStatusCounts(0, 0, 0, 0, 0);
    }

    /// <inheritdoc />
    public async Task<long> CountByStatusAsync(
        InstanceStatus? status,
        string? flowVersion,
        CancellationToken cancellationToken = default)
    {
        var dbSet = await GetDbSetAsync();
        var query = dbSet.AsNoTracking();
        if (status is not null)
            query = query.Where(i => i.Status == status);
        if (!string.IsNullOrWhiteSpace(flowVersion))
            query = query.Where(i => i.FlowVersion == flowVersion);
        return await query.LongCountAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<long> CountByStateAsync(
        string stateKey,
        InstanceStatus? status,
        string? flowVersion,
        CancellationToken cancellationToken = default)
    {
        var dbSet = await GetDbSetAsync();
        var query = dbSet.AsNoTracking().Where(i => i.CurrentState == stateKey);
        if (status is not null)
            query = query.Where(i => i.Status == status);
        if (!string.IsNullOrWhiteSpace(flowVersion))
            query = query.Where(i => i.FlowVersion == flowVersion);
        return await query.LongCountAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<InstanceDurationStat> GetDurationStatAsync(CancellationToken cancellationToken = default)
    {
        var schema = currentSchema.Name ?? DefaultSchemaName;
        var context = await GetDbContextAsync();
        var result = await context.Database
            .SqlQueryRaw<InstanceDurationRaw>(
                "SELECT COALESCE(AVG(EXTRACT(EPOCH FROM \"Duration\") * 1000), 0) AS \"AvgMs\", " +
                "COALESCE(MIN(EXTRACT(EPOCH FROM \"Duration\") * 1000), 0) AS \"MinMs\", " +
                "COALESCE(MAX(EXTRACT(EPOCH FROM \"Duration\") * 1000), 0) AS \"MaxMs\", " +
                "COUNT(*) AS \"CompletedCount\" " +
                $"FROM \"{schema}\".\"Instances\" WHERE \"CompletedAt\" IS NOT NULL AND \"Duration\" IS NOT NULL")
            .FirstOrDefaultAsync(cancellationToken);
        return result is not null
            ? new InstanceDurationStat(result.AvgMs, result.MinMs, result.MaxMs, result.CompletedCount)
            : new InstanceDurationStat(0, 0, 0, 0);
    }

    /// <inheritdoc />
    public async Task<List<StateCountStat>> GetFaultStateCountsAsync(CancellationToken cancellationToken = default)
    {
        var dbSet = await GetDbSetAsync();
        var grouped = await dbSet.AsNoTracking()
            .Where(i => i.Status == InstanceStatus.Faulted)
            .GroupBy(i => i.CurrentState)
            .Select(g => new { State = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);
        return grouped.Select(x => new StateCountStat(x.State ?? string.Empty, x.Count)).ToList();
    }
}

/// <summary>SQL projection record for instance duration aggregation (monitor-only, additive).</summary>
internal sealed record InstanceDurationRaw(double AvgMs, double MinMs, double MaxMs, long CompletedCount);

/// <summary>Wire shape of the human-task candidate projection; column names must match the SELECT.</summary>
internal sealed record HumanTaskCandidateRaw(string Flow, Guid Id, string? Key, string Type, DateTime CreatedAt);
