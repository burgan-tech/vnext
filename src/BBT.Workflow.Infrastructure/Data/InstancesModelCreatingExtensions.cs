using System.Text.Json;
using BBT.Aether.Domain.EntityFrameworkCore.Modeling;
using BBT.Workflow.Data.ValueConverters;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace BBT.Workflow.Data;

public static class InstancesModelCreatingExtensions
{
    public static void ConfigureInstances(
        this ModelBuilder builder, string? schema = null)
    {
        /* Configure all entities here. */

        builder.Entity<Instance>(b =>
        {
            b.ToTable("Instances", schema);
            b.ConfigureByConvention();

            b.Ignore(p => p.IsTransient);

            b.Property(p => p.Key)
                .HasMaxLength(InstanceConstants.MaxKeyLength);

            b.Property(p => p.Flow)
                .IsRequired()
                .HasMaxLength(WorkflowConstants.MaxKeyLength);
            
            b.Property(p => p.FlowVersion)
                .IsRequired()
                .HasMaxLength(WorkflowConstants.MaxVersionLength);

            b.Property(p => p.Tags)
                .HasColumnType("text[]");

            b.Property(p => p.CurrentState)
                .HasMaxLength(StateConstants.MaxKeyLength);

            b.Property(p => p.CurrentStateType)
                .HasConversion<int?>();

            b.Property(p => p.CurrentStateSubType)
                .HasConversion<int?>();

            b.Property(p => p.EffectiveState)
                .HasMaxLength(StateConstants.MaxKeyLength);

            // Index for EffectiveState for query performance
            b.HasIndex(p => p.EffectiveState)
                .HasDatabaseName("IX_Instances_EffectiveState");

            // Serves the monitor's state-distribution counts (WHERE CurrentState = x AND
            // Status = y) and any state+status filtered listing — without it every such
            // count is a sequential scan.
            b.HasIndex(p => new { p.CurrentState, p.Status })
                .HasDatabaseName("IX_Instances_CurrentState_Status");

            b.Property(p => p.Stage)
                .HasMaxLength(InstanceConstants.MaxStageLength);

            b.Property(p => p.Status)
                .IsRequired()
                .HasMaxLength(InstanceConstants.MaxStatusLength)
                .HasConversion(new InstanceStatusConverter());

            // Client-visible status (deepest active SubFlow's status, else own). Fingerprint
            // material, a filter/sort column, and served through the Instance.GetEffectiveStatus
            // clamp — see Instance.EffectiveStatus.
            b.Property(p => p.EffectiveStatus)
                .IsRequired()
                .HasMaxLength(InstanceConstants.MaxStatusLength)
                .HasConversion(new InstanceStatusConverter())
                .HasDefaultValue(InstanceStatus.Active);

            // How the instance was STARTED: R root, S SubFlow child, P SubProcess child. Written
            // once by the aggregate at creation and never again — EfCoreInstanceRepository.UpdateAsync
            // pins the column clean so no save can rewrite it. No ValueGeneratedNever() here: it
            // contradicts HasDefaultValue, which is what keeps the model snapshot in step with the
            // migration's defaultValue and stops the next scaffold emitting a spurious AlterColumn.
            b.Property(p => p.Type)
                .IsRequired()
                .HasMaxLength(InstanceConstants.MaxTypeLength)
                .HasConversion(new InstanceTypeConverter())
                .HasDefaultValue(InstanceType.Root);

            // Long-poll acknowledge marker (declarative long-poll termination on state entry).
            b.Property(p => p.LongPollAckToken);
            b.HasIndex(p => p.LongPollAckToken)
                .HasDatabaseName("IX_Instances_LongPollAckToken")
                .HasFilter("\"LongPollAckToken\" IS NOT NULL");

            // The head data row's version, written only by the InstanceData write service in the statement that inserts
            // the row taking IsLatest. Ignored after save: no EF update — above all a detached aggregate's whole-row
            // Set.Update — can write an older head back over a concurrent writer's. No index (read by primary key only).
            b.Property(p => p.DataMajor).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
            b.Property(p => p.DataMinor).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
            b.Property(p => p.DataPatch).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
            b.Property(p => p.DataSequence).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);

            // Denormalized "has an unresolved incident" flag maintained by the aggregate
            // (AddIncident / ResolveOpenIncidents). Lets every hot-path guard and the state-function
            // fingerprint answer without touching the InstanceIncidents table. Partial index on the
            // rare true value serves "which instances need attention" listings.
            b.Property(p => p.HasActiveIncident)
                .IsRequired()
                .HasDefaultValue(false);

            b.HasIndex(p => p.HasActiveIncident)
                .HasDatabaseName("IX_Instances_HasActiveIncident")
                .HasFilter("\"HasActiveIncident\" = true");

            // Runtime-only marker set by LoadActiveIncidentsAsync; never persisted.
            b.Ignore(p => p.IncidentsLoaded);

            // Incidents are a real child collection but are NEVER included by any load path — see
            // IInstanceRepository.LoadActiveIncidentsAsync. Bound by name (the CLR property is
            // internal) with field access on the aggregate's backing list.
            b.HasMany<InstanceIncident>(nameof(Instance.Incidents))
                .WithOne()
                .HasForeignKey(i => i.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);

            b.Navigation(nameof(Instance.Incidents))
                .UsePropertyAccessMode(PropertyAccessMode.Field);

            // Runtime-only marker set by the repository after a latest-only materialization;
            // never persisted.
            b.Ignore(p => p.IsDataPartiallyLoaded);
            b.Ignore(p => p.DataBuffer);
            b.Ignore(p => p.IsDataBuffered);
            b.Ignore(p => p.TaskJournal);
            b.Ignore(p => p.StateAtLastDataWrite);

            b.HasMany(m => m.DataList)
                .WithOne()
                .HasForeignKey(p => p.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);

            b.Metadata
                .FindNavigation(nameof(Instance.Data))
                ?.SetPropertyAccessMode(PropertyAccessMode.Field);

            b.HasMany(m => m.ChildCorrelations)
                .WithOne()
                .HasForeignKey(p => p.ParentInstanceId)
                .OnDelete(DeleteBehavior.NoAction);

            b.Metadata
                .FindNavigation(nameof(Instance.ChildCorrelations))
                ?.SetPropertyAccessMode(PropertyAccessMode.Field);

            // STORED GENERATED column: COALESCE(ModifiedAt, CreatedAt), paired with
            // IX_Instances_Active_LastTouched_Id below for incremental scans of active instances by last change.
            // No code reads it today: its one reader (a full-history component load) was removed (#1192).
            b.Property<DateTime>("LastTouchedAt")
                .HasColumnType("timestamp with time zone")
                .HasComputedColumnSql("COALESCE(\"ModifiedAt\", \"CreatedAt\")", stored: true);

            // Shadow column: the updateData continuation claim on a parked Busy instance
            // (IInstanceRepository.TryClaimContinuationAsync). Written and cleared only set-based.
            b.Property<DateTime?>(InstanceContinuationClaim.ColumnName)
                .HasColumnType("timestamp with time zone");

            // Runtime hot-path partial indexes. Runtime DB queries only ever filter by
            // Status = 'A' (Active); 'B' (Busy) is consumed in-memory and 'F' (Faulted)
            // retry path performs a PK lookup. Keeping the partial filter narrow lets the
            // planner pick these indexes for Status == InstanceStatus.Active LINQ queries.
            b.HasIndex(new[] { "Key" }, "IX_Instances_Active_Key")
                .HasFilter("\"Status\" = 'A'");

            // Full (non-partial) Key index. FindByIdentifierAsync /
            // FindByIdentifierAsReadOnlyAsync probe by Key without a Status filter, so the
            // partial IX_Instances_Active_Key above cannot serve those lookups. This index
            // covers Key probes across all statuses while the partial index keeps the
            // active-only fast path compact. The named-overload form is required so EF
            // Core does not deduplicate the two Key indexes into a single model entry.
            b.HasIndex(new[] { "Key" }, "IX_Instances_Key");

            b.HasIndex("LastTouchedAt", "Id")
                .HasFilter("\"Status\" = 'A'")
                .HasDatabaseName("IX_Instances_Active_LastTouched_Id");

            b.HasIndex(new[] { "CreatedAt", "Id" }, "IX_Instances_CreatedAt_Id")
                .IsDescending(true, false);

            // Partial index serving the human-task list on the instance's OWN columns, replacing
            // the ::jsonb existence probe below. Type IN ('R','P') keeps roots and SubProcess
            // children — a SubProcess is fire-and-forget, so it is its own unit of work — while
            // excluding 'S' children, whose state is already projected onto their root.
            //
            // The filter text comes from the same constant the query emits — see HumanTaskQuerySql
            // for why a re-spelling silently costs the index.
            //
            // Covering: the candidate scan selects exactly Id, Key, Type, CreatedAt. Id and
            // CreatedAt are the index key, so Key and Type go in INCLUDE and the scan never touches
            // the heap. Type has to be INCLUDEd even though it also appears in the filter below —
            // a partial index's predicate columns are not retrievable from the index, so selecting
            // Type without including it silently turns an index-only scan into heap fetches. Its
            // predecessor IX_Instances_HumanTask carried six INCLUDE columns that could never be
            // reached, because its query was SELECT * — a covering payload only pays off when the
            // projection is narrower than the row. That index is dropped by
            // 20260917210000_DropLegacyHumanTaskIndex.
            b.HasIndex(new[] { "CreatedAt", "Id" }, "IX_Instances_HumanTaskV2")
                .IsDescending(true, false)
                .HasFilter(HumanTaskQuerySql.Predicate)
                .IncludeProperties(p => new { p.Key, p.Type });
        });

        // x-encryption per-instance secrets (key + hash salt), one row per instance in the flow schema, created by
        // the write funnel on the instance's first protected write, cascade-deleted with it. Plaintext by decision
        // (committee, 2026-09-30); only the runtime reads it and it is never served.
        builder.Entity<BBT.Workflow.Encryption.InstanceSecret>(b =>
        {
            b.ToTable("InstanceSecrets", schema);
            b.HasKey(p => p.InstanceId);
            b.Property(p => p.EncryptionKey).IsRequired().HasColumnType("bytea");
            b.Property(p => p.HashSalt).IsRequired().HasColumnType("bytea");
            b.Property(p => p.CreatedAt).IsRequired();
            b.HasOne<Instance>()
                .WithMany()
                .HasForeignKey(p => p.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<InstanceIncident>(b =>
        {
            b.ToTable("InstanceIncidents", schema);
            b.ConfigureByConvention();

            b.Property(p => p.State)
                .IsRequired()
                .HasMaxLength(StateConstants.MaxKeyLength);

            b.Property(p => p.Transition)
                .IsRequired()
                .HasMaxLength(TransitionConstants.MaxKeyLength);

            b.Property(p => p.Task)
                .HasMaxLength(TaskConstants.MaxKeyLength);

            b.Property(p => p.Message)
                .IsRequired()
                .HasMaxLength(InstanceIncidentConstants.MaxMessageLength);

            b.Property(p => p.StackTrace)
                .HasMaxLength(InstanceIncidentConstants.MaxStackTraceLength);

            b.Property(p => p.TraceId)
                .HasMaxLength(InstanceIncidentConstants.MaxTraceIdLength);

            b.Property(p => p.ErrorCode)
                .IsRequired()
                .HasMaxLength(InstanceIncidentConstants.MaxErrorCodeLength);

            b.Property(p => p.ErrorLayer)
                .IsRequired()
                .HasMaxLength(InstanceIncidentConstants.MaxShortTokenLength);

            b.Property(p => p.BoundaryAction)
                .HasMaxLength(InstanceIncidentConstants.MaxShortTokenLength);

            b.Property(p => p.BoundaryLevel)
                .HasMaxLength(InstanceIncidentConstants.MaxShortTokenLength);

            b.Property(p => p.IsResolved)
                .IsRequired();

            // One composite index serves every access path: the active lookup (few rows per instance,
            // filtered on IsResolved after the seek), newest-first history paging, and the backfill
            // join. A separate partial "unresolved" index or a BRIN on CreatedAt would add write cost
            // for no reader.
            b.HasIndex(p => new { p.InstanceId, p.CreatedAt })
                .IsDescending(false, true)
                .HasDatabaseName("IX_InstanceIncidents_InstanceId_CreatedAt");
        });

        builder.Entity<InstanceCorrelation>(b =>
        {
            b.ToTable("InstancesCorrelations", schema);
            b.ConfigureByConvention();

            b.Property(p => p.ParentState)
                .IsRequired()
                .HasMaxLength(StateConstants.MaxKeyLength);

            b.Property(p => p.SubFlowType)
                .IsRequired()
                .HasMaxLength(WorkflowConstants.MaxTypeLength)
                .HasConversion(new SubFlowTypeConverter())
                .HasComment("SubFlow Type: S (SubFlow - blocking) or P (SubProcess - non-blocking)");

            b.Property(p => p.SubFlowDomain)
                .IsRequired()
                .HasMaxLength(WorkflowConstants.MaxDomainLength);

            b.Property(p => p.SubFlowName)
                .IsRequired()
                .HasMaxLength(WorkflowConstants.MaxKeyLength);

            b.Property(p => p.SubFlowVersion)
                .HasMaxLength(WorkflowConstants.MaxVersionLength);

            b.Property(p => p.SubFlowCurrentState)
                .HasMaxLength(StateConstants.MaxKeyLength);

            b.Property(p => p.TerminalOutcome)
                .HasConversion<int?>()
                .HasComment("Completed=1, Faulted=2, Canceled=3; null for legacy rows");

            b.Property(p => p.SettledAt)
                .HasComment("Durable terminal settlement marker; set after blocking parent resume completes");

            // Partial covering index for the runtime hot-path. The WithDetailsAsync
            // include now filters c => !c.IsCompleted, so this partial set matches the
            // include precisely and serves it as an index-only scan.
            // CompletedAt is intentionally omitted from INCLUDE: it is NULL within the
            // partial set by definition.
            // Named overload is required so EF Core does not deduplicate two indexes on the
            // same column (ParentInstanceId) into a single model entry.
            b.HasIndex(new[] { nameof(InstanceCorrelation.ParentInstanceId) }, "IX_InstancesCorrelations_ActiveByParent_Covering")
                .HasFilter("\"IsCompleted\" = false")
                .IncludeProperties(p => new
                {
                    p.SubFlowType,
                    p.SubFlowInstanceId,
                    p.SubFlowDomain,
                    p.SubFlowName,
                    p.SubFlowVersion,
                    p.SubFlowCurrentState,
                    p.SubFlowStateChangedAt,
                    p.ParentState
                });

            // Tiny partial index dedicated to the blocking-subflow predicate evaluated on
            // every transition (AnyActiveSubFlowByParentAsync / FindActiveSubFlowByParentAsync).
            b.HasIndex(new[] { nameof(InstanceCorrelation.ParentInstanceId) }, "IX_InstancesCorrelations_ActiveBlockingSubFlow")
                .HasFilter("\"IsCompleted\" = false AND \"SubFlowType\" = 'S'");

            // Unfiltered counterpart for the reads that must see completed rows too: GetByParentAsync
            // (state-function correlation list, instance-correlation tree, monitor) and the correlation aggregates
            // in ProjectStateFingerprint. Neither partial index above can serve those — both exclude
            // exactly the completed rows these reads are after.
            b.HasIndex(new[] { nameof(InstanceCorrelation.ParentInstanceId) }, "IX_InstancesCorrelations_ByParent");

            // SubFlowInstanceId is 1-1 with the started SubFlow instance (subflow start is
            // unique per parent state). UNIQUE both enforces this invariant and gives the
            // hot SubFlow-completion lookup (FindBySubInstanceIdAsync) a direct B-tree probe.
            b.HasIndex(p => p.SubFlowInstanceId)
                .IsUnique()
                .HasDatabaseName("UX_InstancesCorrelations_SubFlowInstanceId");
        });

        builder.Entity<InstanceData>(b =>
        {
            b.ToTable("InstancesData", schema);
            b.ConfigureByConvention();

            b.Property(p => p.Version)
                .IsRequired()
                .HasMaxLength(WorkflowConstants.MaxVersionLength);

            b.Property(p => p.Sequence)
                .IsRequired()
                .HasDefaultValue(0L);

            b.Property(p => p.IsLatest)
                .IsRequired()
                .HasDefaultValue(false);

            b.Property(p => p.ETag)
                .IsRequired()
                .HasMaxLength(WorkflowConstants.MaxETagLength);
            
            // Rows are immutable once inserted: content and its hash are never rewritten. Ignoring them
            // after save keeps them out of every UPDATE — a detached aggregate's Set.Update(graph) walk
            // (retry/fault scopes) marks every reachable row Modified.
            b.Property(p => p.DataHash)
                .IsRequired()
                .HasDefaultValue("99914b932bd37a50b983c5e7c90ae93b") // Default Value: {}
                .HasMaxLength(WorkflowConstants.MaxDataHashLength)
                .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);

            // The column holds the row as stored (x-encryption "encrypt" tokens at encrypted paths), and so does
            // InstanceData.Data — it is never decrypted in place. Content is write-once: after save EF never writes
            // it again, so no tracking state (a detached graph Update) can rewrite the column.
            b.OwnsOne(p => p.Data, d =>
            {
                d.Ignore(g => g.JsonElement);
                d.Property(g => g.Json)
                    .HasColumnType("jsonb")
                    .HasColumnName(nameof(InstanceData.Data))
                    .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);

                // Partial GIN index serving the attribute (JSONB containment) filters. The equals
                // path already emits "Data" @> {param} (AttributeConditionBuilder),
                // which without this index is a sequential scan over InstancesData. jsonb_path_ops
                // only supports @> — smaller and faster than the default opclass, and the ->> text
                // accessors used by like/comparison operators cannot use a GIN index either way.
                // Partial on IsLatest = true: every attribute-filter query joins the latest data row,
                // and history rows (the bulk of the table) stay out of the index.
                d.HasIndex(g => g.Json)
                    .HasMethod("gin")
                    .HasOperators("jsonb_path_ops")
                    .HasFilter("\"IsLatest\" = true")
                    .HasDatabaseName("IX_InstancesData_Data_Gin");
            });

            // Unique index: the per-instance write order. (InstanceId, Sequence) names one row: the write path reads a
            // moved head by it, a pinned ?version= read narrows by the numeric parts it INCLUDEs, and its leading
            // InstanceId serves the foreign key, the cascade delete and every per-instance lookup — so there is no
            // separate plain InstanceId index (20261203162539 drops the one an older migration left behind).
            b.HasIndex(p => new { p.InstanceId, p.Sequence })
                .IsUnique()
                .IncludeProperties(p => new { p.Major, p.Minor, p.Patch })
                .HasDatabaseName("UX_InstancesData_Instance_Sequence");

            // Partial unique index: Only one record per instance can have IsLatest = true.
            // INCLUDE adds the meta columns the runtime reads alongside the latest snapshot
            // so most reads can be served as index-only scans. The Data jsonb payload is
            // intentionally NOT included to keep the index compact; the planner falls back
            // to a heap fetch only when the JSON body is needed.
            b.HasIndex(p => p.InstanceId)
                .IsUnique()
                .HasFilter("\"IsLatest\" = true")
                .IncludeProperties(p => new
                {
                    p.Version,
                    p.Sequence,
                    p.ETag,
                    p.DataHash,
                    p.EnteredAt
                })
                .HasDatabaseName("UX_InstancesData_Instance_IsLatest");
        });

        builder.Entity<InstanceTransition>(b =>
        {
            b.ToTable("InstanceTransitions", schema);
            b.ConfigureByConvention();

            b.Property(p => p.TransitionId)
                .IsRequired()
                .HasMaxLength(TransitionConstants.MaxKeyLength);

            b.Property(p => p.FromState)
                .IsRequired()
                .HasMaxLength(StateConstants.MaxKeyLength);

            b.Property(p => p.ToState)
                .HasMaxLength(StateConstants.MaxKeyLength);

            b.Property(p => p.EffectiveState)
                .HasMaxLength(StateConstants.MaxKeyLength);

            b.Property(p => p.EffectiveStateType)
                .HasConversion<int?>();

            b.Property(p => p.EffectiveStateSubType)
                .HasConversion<int?>();

            b.Property(p => p.Stage)
                .HasMaxLength(InstanceConstants.MaxStageLength);

            b.Property(p => p.TriggerType)
                .IsRequired()
                .HasConversion<int>()
                .HasDefaultValue(TriggerType.Manual);

            b.OwnsOne(p => p.Body, d =>
            {
                d.Ignore(g => g.JsonElement);
                d.Property(g => g.Json)
                    .HasColumnType("jsonb")
                    .HasColumnName(nameof(InstanceTransition.Body));
            });

            b.OwnsOne(p => p.Header, d =>
            {
                d.Ignore(g => g.JsonElement);
                d.Property(g => g.Json)
                    .HasColumnType("jsonb")
                    .HasColumnName(nameof(InstanceTransition.Header));
            });

            b.HasOne<Instance>()
                .WithMany()
                .HasForeignKey(p => p.InstanceId)
                .OnDelete(DeleteBehavior.Cascade);

            // Partial index for GetLatestIncompleteAsync (Retry path & in-flight checks).
            // Most transitions complete quickly, so the IS NULL subset stays small/hot.
            b.HasIndex(p => new { p.InstanceId, p.StartedAt })
                .HasFilter("\"FinishedAt\" IS NULL")
                .HasDatabaseName("IX_InstanceTransitions_Incomplete");

            // Partial index for GetLastCompletedManualTransitionAsync. TriggerType = 0 is
            // Manual (default value, see TriggerType.Manual mapping above).
            b.HasIndex(p => new { p.InstanceId, p.FinishedAt })
                .HasFilter("\"FinishedAt\" IS NOT NULL AND \"TriggerType\" = 0")
                .HasDatabaseName("IX_InstanceTransitions_CompletedManual");

            // Unfiltered journal index: WHERE InstanceId = x ORDER BY StartedAt (timeline,
            // history, retry-bypass reads) and the cascade-delete FK check. The two indexes
            // above are both partial, so without this every such read walks the whole
            // append-only table. Named HasIndex overload on purpose: the lambda overload would
            // re-configure IX_InstanceTransitions_Incomplete (same property set) instead of
            // declaring a second index.
            b.HasIndex(new[] { nameof(InstanceTransition.InstanceId), nameof(InstanceTransition.StartedAt) },
                    "IX_InstanceTransitions_Instance_StartedAt");

            // BRIN for the transition-stats aggregation (time-windowed GROUP BY) — same
            // rationale as IX_InstanceTasks_StartedAt_Brin: rows arrive in StartedAt order,
            // so the range map stays a few pages regardless of table size.
            b.HasIndex(p => p.StartedAt)
                .HasDatabaseName("IX_InstanceTransitions_StartedAt_Brin")
                .HasMethod("brin");
        });

        builder.Entity<InstanceTask>(b =>
        {
            b.ToTable("InstanceTasks", schema);
            b.ConfigureByConvention();

            b.Property(p => p.TaskId)
                .IsRequired()
                .HasMaxLength(TaskConstants.MaxKeyLength);

            // The task's hook + order, promoted out of the ExecutionKey hash so the tasks function
            // can report which phase a row ran under (vnext-client-sdk-core#60). Nullable — legacy
            // rows predate the columns and stay null ("unknown").
            b.Property(p => p.TaskTrigger)
                .HasConversion<int?>();

            b.OwnsOne(p => p.Request, d =>
            {
                d.Ignore(g => g.JsonElement);
                d.Property(g => g.Json)
                    .HasColumnType("jsonb")
                    .HasColumnName(nameof(InstanceTask.Request));
            });

            b.OwnsOne(p => p.Response, d =>
            {
                d.Ignore(g => g.JsonElement);
                d.Property(g => g.Json)
                    .HasColumnType("jsonb")
                    .HasColumnName(nameof(InstanceTask.Response));
            });

            b.OwnsOne(p => p.InvocationResult, d =>
            {
                d.Ignore(g => g.JsonElement);
                d.Property(g => g.Json)
                    .HasColumnType("jsonb")
                    .HasColumnName(nameof(InstanceTask.InvocationResult));
            });

            b.HasOne<InstanceTransition>()
                .WithMany()
                .HasForeignKey(p => p.TransitionId)
                .OnDelete(DeleteBehavior.Cascade);

            b.HasOne<InstanceTask>()
                .WithMany()
                .HasForeignKey(p => p.FaultedTaskId)
                .OnDelete(DeleteBehavior.NoAction);

            // Serves the per-transition readers (GetByTransitionIdAsync, DeleteByTransitionIdAsync) through its
            // (TransitionId, ...) leftmost prefix. The Status column once served the retry's succeeded-task skip,
            // removed with the single-commit hop; the index is kept as it is (no migration for a comment).
            b.HasIndex(p => new { p.TransitionId, p.Status })
                .IncludeProperties(p => new { p.TaskId, p.BusinessStatus, p.StartedAt })
                .HasDatabaseName("IX_InstanceTasks_Transition_Status_Covering");

            b.Property(p => p.ExecutionKey)
                .HasMaxLength(64);

            b.HasIndex(p => p.ExecutionKey)
                .IsUnique()
                .HasFilter("\"ExecutionKey\" IS NOT NULL")
                .HasDatabaseName("UX_InstanceTasks_ExecutionKey");

            // BRIN on StartedAt: bounds the Monitor task-stats aggregation (time-windowed
            // GROUP BY over this table) without a fat btree. Rows are inserted in StartedAt
            // order, which is exactly the physical correlation BRIN needs to stay tiny.
            b.HasIndex(p => p.StartedAt)
                .HasDatabaseName("IX_InstanceTasks_StartedAt_Brin")
                .HasMethod("brin");
        });

        builder.Entity<InstanceAction>(b =>
        {
            b.ToTable("InstanceActions", schema);
            b.ConfigureByConvention();

            b.Property(p => p.Status)
                .IsRequired()
                .HasMaxLength(InstanceActionConstants.MaxStatusLength);

            b.OwnsOne(p => p.Detail, d =>
            {
                d.Ignore(g => g.JsonElement);
                d.Property(g => g.Json)
                    .HasColumnType("jsonb")
                    .HasColumnName(nameof(InstanceAction.Detail));
            });

            b.HasOne<InstanceTask>()
                .WithMany()
                .HasForeignKey(p => p.TaskId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<InstanceJob>(b =>
        {
            b.ToTable("InstanceJobs", schema);
            b.ConfigureByConvention();

            b.Property(p => p.JobName)
                .IsRequired()
                .HasMaxLength(InstanceJobConstants.MaxJobNameLength);

            b.Property(p => p.JobType)
                .IsRequired()
                .HasConversion<int>();

            b.Property(p => p.SourceState)
                .HasMaxLength(StateConstants.MaxKeyLength);

            b.Property(p => p.TransitionKey)
                .HasMaxLength(InstanceConstants.MaxKeyLength);

            b.Property(p => p.JobId)
                .IsRequired();

            b.Property(p => p.Domain)
                .IsRequired()
                .HasMaxLength(WorkflowConstants.MaxDomainLength);

            b.Property(p => p.FlowName)
                .IsRequired()
                .HasMaxLength(WorkflowConstants.MaxFlowLength);

            b.HasIndex(i => i.JobId)
                .IsUnique();

            // Partial composite index for the hot-path queries that filter by InstanceId +
            // IsActive: GetListActiveAsync, MarkAsProcessedAsync and AnyActiveTransitionJobAsync
            // (which narrows further on the structured JobType/SourceState/TransitionKey columns —
            // covered by the leftmost InstanceId prefix, and active jobs are a small subset per
            // instance so the residual filter is cheap). The partial filter keeps it compact.
            b.HasIndex(i => new { i.InstanceId, i.JobName })
                .HasFilter("\"IsActive\" = true")
                .HasDatabaseName("IX_InstanceJobs_Active_Instance_JobName");

            // Partial indexes for the monitor jobs listings: WHERE IsActive AND FlowName/Domain
            // ORDER BY CreatedAt DESC. The instance-keyed index above cannot serve these shapes,
            // so without them the listings scan the table. CreatedAt in the key makes the
            // DESC ordering an index walk instead of a sort.
            b.HasIndex(i => new { i.FlowName, i.CreatedAt })
                .HasFilter("\"IsActive\" = true")
                .HasDatabaseName("IX_InstanceJobs_Active_Flow_CreatedAt");

            b.HasIndex(i => new { i.Domain, i.CreatedAt })
                .HasFilter("\"IsActive\" = true")
                .HasDatabaseName("IX_InstanceJobs_Active_Domain_CreatedAt");
        });
        // AI agent journal and sessions (issue #1105). Written once per AiAgent state entry, read only by
        // the agent-runs surface (projections, never entities) and the agent step's session lookup.
        // No hot-path load (instance GET/list, state function) ever includes these tables.
        builder.Entity<BBT.Workflow.Instances.Agents.InstanceAgentRun>(b =>
        {
            b.ToTable("InstanceAgentRuns", schema);
            b.ConfigureByConvention();
            b.Property(p => p.State).IsRequired().HasMaxLength(StateConstants.MaxKeyLength);
            b.Property(p => p.ExecutionKey).IsRequired().HasMaxLength(64).IsFixedLength();
            b.Property(p => p.AgentKey).IsRequired().HasMaxLength(WorkflowConstants.MaxKeyLength);
            b.Property(p => p.AgentDomain).IsRequired().HasMaxLength(WorkflowConstants.MaxDomainLength);
            b.Property(p => p.AgentVersion).IsRequired().HasMaxLength(WorkflowConstants.MaxVersionLength);
            b.Property(p => p.RuntimeKey).IsRequired().HasMaxLength(32);
            b.Property(p => p.ProviderKey).IsRequired().HasMaxLength(100);
            b.Property(p => p.Model).HasMaxLength(128);
            b.Property(p => p.Status).HasConversion<short>();
            b.Property(p => p.FailureReason).HasMaxLength(400);
            b.Property(p => p.ProviderResponseId).HasMaxLength(128);
            b.Property(p => p.FinishReason).HasMaxLength(32);
            b.Property(p => p.SessionScopeKey).HasMaxLength(200);
            b.Property(p => p.Request).HasColumnType("jsonb");
            b.Property(p => p.Response).HasColumnType("jsonb");
            b.Property(p => p.Transcript).HasColumnType("bytea");

            // One run per state entry; a retried transition reuses its record, so the entry number keeps
            // the key unique.
            b.HasIndex(p => p.ExecutionKey).IsUnique().HasDatabaseName("UX_InstanceAgentRuns_ExecutionKey");

            // The agent-runs listing: newest first per instance, covering the listed columns so the
            // page is an index-only walk plus heap fetches for the narrow row (jsonb stays TOASTed).
            b.HasIndex(p => new { p.InstanceId, p.StartedAt })
                .IsDescending(false, true)
                .IncludeProperties(p => new { p.State, p.Status, p.AgentKey, p.TotalTokens })
                .HasDatabaseName("IX_InstanceAgentRuns_Instance_StartedAt");

            b.HasOne<Instance>().WithMany().HasForeignKey(p => p.InstanceId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<BBT.Workflow.Instances.Agents.InstanceAgentToolCall>(b =>
        {
            b.ToTable("InstanceAgentToolCalls", schema);
            b.ConfigureByConvention();
            b.Property(p => p.CallId).IsRequired().HasMaxLength(64);
            b.Property(p => p.Name).IsRequired().HasMaxLength(64);
            b.Property(p => p.Kind).HasConversion<short>();
            b.Property(p => p.BindingRef).HasMaxLength(300);
            b.Property(p => p.IdempotencyKey).IsRequired().HasMaxLength(64).IsFixedLength();
            b.Property(p => p.Arguments).HasColumnType("jsonb");
            b.Property(p => p.Result).HasColumnType("jsonb");
            b.Property(p => p.Status).HasConversion<short>();
            b.Property(p => p.Error).HasMaxLength(400);

            b.HasIndex(p => new { p.RunId, p.Sequence }).HasDatabaseName("IX_InstanceAgentToolCalls_Run_Sequence");
            b.HasIndex(p => p.InstanceId).HasDatabaseName("IX_InstanceAgentToolCalls_InstanceId");

            b.HasOne<BBT.Workflow.Instances.Agents.InstanceAgentRun>().WithMany().HasForeignKey(p => p.RunId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<BBT.Workflow.Instances.Agents.InstanceAgentDecision>(b =>
        {
            b.ToTable("InstanceAgentDecisions", schema);
            b.ConfigureByConvention();
            b.Property(p => p.State).IsRequired().HasMaxLength(StateConstants.MaxKeyLength);
            b.Property(p => p.Mode).HasConversion<short>();
            b.Property(p => p.Source).HasConversion<short>();
            b.Property(p => p.SelectedTransition).HasMaxLength(TransitionConstants.MaxKeyLength);
            b.Property(p => p.Reason).HasMaxLength(2000);
            b.Property(p => p.Candidates).IsRequired().HasColumnType("jsonb");

            b.HasIndex(p => p.RunId).IsUnique().HasDatabaseName("UX_InstanceAgentDecisions_RunId");
            b.HasIndex(p => p.InstanceId).HasDatabaseName("IX_InstanceAgentDecisions_InstanceId");

            b.HasOne<BBT.Workflow.Instances.Agents.InstanceAgentRun>().WithMany().HasForeignKey(p => p.RunId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<BBT.Workflow.Instances.Agents.AgentSession>(b =>
        {
            b.ToTable("AgentSessions", schema);
            b.HasKey(p => p.ScopeKey);
            b.Property(p => p.ScopeKey).HasMaxLength(200);
            b.Property(p => p.Mode).HasConversion<short>();
            b.Property(p => p.Storage).HasConversion<short>();
            b.Property(p => p.AgentKey).IsRequired().HasMaxLength(WorkflowConstants.MaxKeyLength);
            b.Property(p => p.AgentVersion).IsRequired().HasMaxLength(WorkflowConstants.MaxVersionLength);
            b.Property(p => p.InstructionsHash).HasMaxLength(64);
            b.Property(p => p.SessionData).HasColumnType("bytea");
            b.Property(p => p.ProviderConversationId).HasMaxLength(128);
            b.Property(p => p.EncryptionKey).HasColumnType("bytea");
            b.Property(p => p.RowVersion).IsRowVersion();

            // The sweeper's range; a partial index keeps it to the rows that can expire.
            b.HasIndex(p => p.ExpiresAt)
                .HasFilter("\"ExpiresAt\" IS NOT NULL")
                .HasDatabaseName("IX_AgentSessions_ExpiresAt");

            // i:* rows die with their instance (crypto-shredding: the key is on the row).
            b.HasIndex(p => p.OwnerInstanceId).HasDatabaseName("IX_AgentSessions_OwnerInstanceId");
            b.HasOne<Instance>().WithMany().HasForeignKey(p => p.OwnerInstanceId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
