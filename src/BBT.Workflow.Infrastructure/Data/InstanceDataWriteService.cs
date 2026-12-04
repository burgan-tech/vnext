using System.Diagnostics;
using System.Text;
using BBT.Aether.Domain.EntityFrameworkCore;
using BBT.Aether.Results;
using BBT.Workflow.Aspects;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Encryption;
using BBT.Workflow.ExceptionHandling;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Files;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using BBT.Workflow.Shared.Merging;
using BBT.Workflow.Validation;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace BBT.Workflow.Data;

/// <summary>
/// The single InstanceData writer (architecture decision: no aggregate-side data mutation). A transition hop's
/// appends are buffered in memory and written as one version by the hop's flush (<see cref="WriteBufferAsync"/>);
/// the short funnel (updateData, SubFlow output mapping, publish, creation) persists each append at once. Serializes concurrent writers with the per-instance PostgreSQL
/// <c>FOR UPDATE</c> row lock and computes the ROW'S WHOLE IDENTITY under that lock from the
/// authoritative head: <c>Version</c> = head version + strategy, <c>Sequence</c> = the instance's
/// highest sequence + 1 (assigned inside the INSERT), and the no-change dedup from the merged content's hash. The
/// statement that inserts a row taking <c>IsLatest</c> also writes the instance row's head columns
/// (<c>DataMajor</c>/<c>DataMinor</c>/<c>DataPatch</c>/<c>DataSequence</c>) — one statement, one transaction, every
/// write path; nothing else writes them. The row is inserted directly (never
/// through the aggregate navigation) and the caller's aggregate — live or snapshot — has its
/// in-memory latest refreshed via <c>Instance.AcceptPersistedData</c>.
/// <para>
/// A brand-new instance has no row to lock yet — harmless: it cannot have a concurrent writer,
/// the head read returns empty and numbering starts at 1. The unique indexes on
/// <c>InstancesData</c> are the database-level backstop; writing instance data through anything
/// other than this service is a convention violation caught in review, not at runtime.
/// </para>
/// </summary>
public sealed class InstanceDataWriteService(
    IAetherDbContextProvider<WorkflowDbContext> dbContextProvider,
    IServiceProvider serviceProvider,
    IJsonSchemaValidator jsonSchemaValidator,
    IOptions<WorkflowExecutionOptions> executionOptions,
    ILogger<InstanceDataWriteService> logger,
    InstanceDataProtector? protector = null,
    IOptions<BBT.Workflow.Authorization.SchemaEncryptionOptions>? encryptionOptions = null) : IInstanceDataWriteService
{
    /// <summary>x-encryption paths per resolved schema object (the component cache hands out the same instance while cached).</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SchemaDefinition, ProtectedPaths>
        ProtectedPathMemo = new();

    private sealed record ProtectedPaths(IReadOnlySet<string> Encrypt, IReadOnlyDictionary<string, string> Hash)
    {
        public static readonly ProtectedPaths None = new(
            new HashSet<string>(StringComparer.Ordinal), new Dictionary<string, string>(StringComparer.Ordinal));

        public bool Any => Encrypt.Count > 0 || Hash.Count > 0;
    }

    /// <summary>
    /// Serializes direct appends that arrive on the SAME DbContext concurrently — the short funnel of an
    /// <c>updateData</c> whose same-order tasks run on parallel branches (a hop's appends are buffered and never
    /// get here). The branches each get their own DI scope, but the ambient (AsyncLocal) UnitOfWork flows
    /// into every branch and hands them all the same schema-bound context — and a Npgsql
    /// connection cannot run two commands at once (NpgsqlOperationInProgressException).
    /// Writers on different contexts are untouched; those serialize on the FOR UPDATE
    /// row lock as designed.
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<WorkflowDbContext, SemaphoreSlim>
        ContextGates = new();

    /// <inheritdoc />
    public async Task<InstanceData?> AppendAsync(
        Instance instance,
        JsonData delta,
        VersionStrategy? versionStrategy,
        CancellationToken cancellationToken = default,
        Definitions.Workflow? workflow = null,
        bool touchInstance = false)
    {
        // Before any gate: the master schema is loaded once (validation, x-encryption and x-storage all read it), and
        // the x-storage offload runs here — no binding I/O under a gate or the row lock, and the buffered path below
        // never sees the bytes either.
        var schema = await LoadSchemaAsync(workflow, cancellationToken);
        delta = await OffloadFilesAsync(instance, workflow, schema, delta, cancellationToken);

        // A transition hop's append writes nothing: it merges into the hop's in-memory data, serialized against the
        // hop's other branches by the buffer itself — no DbContext, no shared gate. The hop's flush writes it.
        if (instance.DataBuffer is { } buffer)
        {
            using (await buffer.EnterAsync(cancellationToken))
            {
                return await AppendBufferedAsync(instance, buffer, delta, versionStrategy, schema, cancellationToken);
            }
        }

        // The short funnel (updateData, subflow output mapping) writes at once. The striped per-instance gate
        // (InstanceWriteGate) is taken BEFORE the context is even resolved: same-order updateData tasks run on parallel
        // branches that share the ambient unit of work's DbContext, and GetDbContextAsync itself can touch the shared
        // connection. It is the gate SubProcessTaskExecutor's correlation write takes too — one gate, every writer.
        using (await InstanceWriteGate.AcquireAsync(instance.Id, cancellationToken))
        {
            return await AppendCoreAsync(
                instance, delta, versionStrategy, schema, cancellationToken, touchInstance: touchInstance);
        }
    }

    /// <inheritdoc />
    public async Task<InstanceData?> AppendCreatedAsync(
        Instance instance,
        JsonData delta,
        VersionStrategy? versionStrategy,
        Definitions.Workflow? workflow,
        CancellationToken cancellationToken = default)
    {
        var schema = await LoadSchemaAsync(workflow, cancellationToken);
        delta = await OffloadFilesAsync(instance, workflow, schema, delta, cancellationToken);

        using (await InstanceWriteGate.AcquireAsync(instance.Id, cancellationToken))
        {
            var context = await dbContextProvider.GetDbContextAsync();
            if (context.Database.CurrentTransaction is null || KnownHeadOf(instance) is not null)
            {
                // Not a creation inside its own transaction: the row may be visible to other writers.
                return await AppendCoreAsync(instance, delta, versionStrategy, schema, cancellationToken);
            }

            var gate = ContextGates.GetValue(context, static _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken);
            try
            {
                instance.NoteStateAtDataWrite(instance.CurrentState);
                return await AppendLockedAsync(
                    context, instance, head: null, delta, versionStrategy, schema,
                    versionResolver: null, touchInstance: false, acceptIntoAggregate: true,
                    restoreSessionTimeouts: false, cancellationToken, setSessionTimeouts: true);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.QueryCanceled)
            {
                logger.InstanceDataWriteStatementTimeout(instance.Id, executionOptions.Value.InstanceDataWrite.StatementTimeoutMs);
                throw new InstanceDataWriteTimeoutException(instance.Id);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    /// <inheritdoc />
    public async Task<InstanceData?> WriteBufferAsync(
        Instance instance,
        Definitions.Workflow? workflow,
        CancellationToken cancellationToken = default,
        BusyRelease? release = null)
    {
        var buffer = instance.DataBuffer;
        if (buffer is null || !buffer.HasPendingChanges)
        {
            if (release is not null)
                throw new InvalidOperationException("A Busy release rides a data write; this hop writes no data.");
            return null;
        }

        var context = await dbContextProvider.GetDbContextAsync();
        if (context.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "The hop's buffered data is written inside the hop flush's transaction; none is open.");
        }

        var schema = await LoadSchemaAsync(workflow, cancellationToken);
        using (await buffer.EnterAsync(cancellationToken))
        {
            var baseRow = buffer.BaseRow;

            // The accumulated delta is merged onto the head read under the row lock INSIDE the flush transaction, so
            // encryption, hashing, sanitizing and validation run exactly as for a direct append; the version is ONE bump
            // of the persisted head by the strongest strategy the buffer accepted (no gaps). A head that moved since the hop loaded its base (a
            // concurrent updateData or sub-item write) is detected here and kept — the hop's delta lands on top of it.
            return await RunLockedAsync(context, instance, baseRow, cancellationToken, release: release, body: async (head, moved) =>
            {
                buffer.RecordFlushHead(moved);
                if (moved)
                    logger.InstanceDataBufferDrift(instance.Id, baseRow?.Version, head?.Version);

                var row = await AppendLockedAsync(
                    context, instance, head, buffer.AccumulatedDelta!, VersionStrategy.None, schema,
                    versionResolver: h => buffer.ResolveVersion(h?.Version),
                    touchInstance: false,
                    acceptIntoAggregate: false,
                    restoreSessionTimeouts: true,
                    cancellationToken);

                // A merge that changed nothing wrote no batch to carry the reset: send it on its own.
                if (row is null)
                    await RestoreSessionTimeoutsAsync(context, cancellationToken);
                return row;
            });
        }
    }

    /// <inheritdoc />
    public async Task AcceptBufferWriteAsync(
        Instance instance,
        InstanceData? written,
        CancellationToken cancellationToken = default)
    {
        var buffer = instance.DataBuffer;
        if (buffer is null)
            return;

        if (written is not null)
        {
            var context = await dbContextProvider.GetDbContextAsync(cancellationToken);
            AcceptIntoAggregate(context, instance, written, demotedStaleLatest: true);
        }

        buffer.MarkFlushed(written);
        logger.InstanceDataBufferFlushed(instance.Id, written?.Version, written is not null);
    }

    /// <inheritdoc />
    public async Task<Result> PreviewAppendAsync(
        Instance instance,
        JsonData delta,
        Definitions.Workflow workflow,
        string? culture = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await PreviewAppendCoreAsync(instance, delta, workflow, culture, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The preview is an early refusal, never the authority: whatever it could not evaluate
            // (a body it cannot parse, a schema that does not build, a cache failure) is left to the
            // append, which validates the same content under the row lock.
            logger.IntakeMasterSchemaPreviewSkipped(ex, instance.Id, workflow.Schema?.Key);
            return Result.Ok();
        }
    }

    private async Task<Result> PreviewAppendCoreAsync(
        Instance instance,
        JsonData delta,
        Definitions.Workflow workflow,
        string? culture,
        CancellationToken cancellationToken)
    {
        var writeOptions = executionOptions.Value.InstanceDataWrite;
        if (!writeOptions.IntakeMasterSchemaPreview || workflow.Schema is null)
            return Result.Ok();

        // x-storage: the request still carries `content` here (the swap runs after validation), while
        // the master schema describes the stored handle — the append validates the swapped form.
        if (delta.JsonElement.ValueKind != System.Text.Json.JsonValueKind.Object
            || FileNodeWalker.AnyFileShapedNode(delta.JsonElement))
            return Result.Ok();

        // x-encryption: the stored head holds tokens and the append validates the opened, re-hashed
        // document — neither is reproducible without the instance secret.
        var stored = instance.LatestData;
        if (EncryptedValueFormat.MayContainReserved(delta.Json)
            || (stored is not null && EncryptedValueFormat.MayContainReserved(stored.Data.Json)))
            return Result.Ok();

        // A schema that cannot be loaded is not validated by the append either (logged at load).
        var schema = (await LoadSchemaAsync(workflow, cancellationToken)).Schema;
        if (schema is null || (protector is not null && GetProtectedPaths(schema).Any))
            return Result.Ok();

        using var activity = PipelineStepActivityHelper.StartOperationActivity("Schema.ValidateMaster");

        var head = stored is null
            ? null
            : new InstanceDataHeadRow { Version = stored.Version, DataHash = stored.DataHash, Data = stored.Data.Json };
        var plan = PlanAppend(
            head,
            StripComputedFields(schema, delta),
            versionStrategy: null,
            writeOptions.LegacyAppendPipeline,
            writeOptions.PreserveNumericPrecision);

        // No content change: the append returns before validating, so there is nothing to refuse.
        if (plan.IsDuplicate)
            return Result.Ok();

        // Same evaluation as the append's check, so the verdict is the same (custom rules stay off, as
        // there). Vocabulary details only shape the failure: the caller gets the response the
        // transition-schema layer gives (error.validationErrors[].members), not a second format.
        var result = jsonSchemaValidator.Validate(
            schema.Schema,
            plan.Content.JsonElement,
            new SchemaValidationOptions(Culture: culture, IncludeVocabularyDetails: true));
        if (!result.IsSuccess)
            activity?.SetStatus(ActivityStatusCode.Error, result.Error.Message);

        return result;
    }

    /// <summary>
    /// Buffered append of a <c>history: none</c> instance (vnext#1006): merges the delta onto the
    /// buffer's in-memory head with the same <see cref="PlanAppend"/> rules and validates the merged
    /// content, without touching the database. The buffer changes only after validation passes.
    /// </summary>
    private async Task<InstanceData?> AppendBufferedAsync(
        Instance instance,
        InstanceDataBuffer buffer,
        JsonData delta,
        VersionStrategy? versionStrategy,
        SchemaLoad schemaLoad,
        CancellationToken cancellationToken)
    {
        var headRow = buffer.Head;
        var head = headRow is null
            ? null
            : new InstanceDataHeadRow { Version = headRow.Version, DataHash = headRow.DataHash, Data = headRow.Data.Json };

        var schema = ResolveSchema(schemaLoad, head);
        var writeOptions = executionOptions.Value.InstanceDataWrite;
        var plan = PlanAppend(
            head, delta, versionStrategy, writeOptions.LegacyAppendPipeline, writeOptions.PreserveNumericPrecision);
        if (plan.IsDuplicate)
            return null;

        // A head carrying x-encryption values holds tokens, not the plaintext the schema describes:
        // the flush validates the opened document instead.
        if (!EncryptedValueFormat.MayContainReserved(plan.Content.Json))
            await ValidateAgainstSchemaAsync(schema, plan.Content);

        var accumulated = buffer.AccumulatedDelta is { } previous
            ? JsonData.FromNormalized(JsonCanonicalizer.MergeAndCanonicalize(
                previous.JsonElement,
                delta.JsonElement,
                writeOptions.PreserveNumericPrecision ? JsonNumberPolicy.PreservePrecision : JsonNumberPolicy.Legacy).NormalizedJson)
            : delta;

        // One version bump per hop (D2): the pending row already shows the version the flush will write.
        var row = buffer.Accept(
            instance.Id, plan.Content, InstanceData.ComputeDataHash(plan.Content), buffer.PreviewVersion(versionStrategy),
            accumulated, versionStrategy);
        logger.InstanceDataBuffered(instance.Id, row.Version);
        return row;
    }

    private async Task<InstanceData?> AppendCoreAsync(
        Instance instance,
        JsonData delta,
        VersionStrategy? versionStrategy,
        SchemaLoad schemaLoad,
        CancellationToken cancellationToken,
        bool touchInstance = false)
    {
        var context = await dbContextProvider.GetDbContextAsync();

        return await RunLockedAsync(context, instance, KnownHeadOf(instance), cancellationToken, (head, _) => AppendLockedAsync(
            context, instance, head, delta, versionStrategy, schemaLoad,
            versionResolver: null, touchInstance, acceptIntoAggregate: true, restoreSessionTimeouts: false, cancellationToken));
    }

    private async Task<InstanceData?> AppendLockedAsync(
        WorkflowDbContext context,
        Instance instance,
        InstanceDataHeadRow? head,
        JsonData delta,
        VersionStrategy? versionStrategy,
        SchemaLoad schemaLoad,
        Func<InstanceDataHeadRow?, string>? versionResolver,
        bool touchInstance,
        bool acceptIntoAggregate,
        bool restoreSessionTimeouts,
        CancellationToken cancellationToken,
        bool setSessionTimeouts = false)
    {
        var schema = ResolveSchema(schemaLoad, head);
        delta = StripComputedFields(schema, delta);
        var (encryption, plainHead, sanitizedDelta) =
            await PrepareEncryptionAsync(context, instance.Id, schema, head, delta, cancellationToken);

        var writeOptions = executionOptions.Value.InstanceDataWrite;
        var plan = PlanAppend(
            plainHead, sanitizedDelta, versionStrategy, writeOptions.LegacyAppendPipeline, writeOptions.PreserveNumericPrecision);
        if (versionResolver is not null)
            plan = plan with { Version = versionResolver(head) };

        // x-encryption "hash" is applied to the merged document BEFORE dedup: the digest is deterministic
        // within the instance, so an unchanged value hashes to what the head already stores.
        var content = encryption.Secret is { } secret
            ? protector!.ApplyHashes(plan.Content, encryption.Paths.Hash, secret)
            : plan.Content;

        // Version and size are only known now (PlanAppend needs the head read under the row
        // lock) — the span starts here rather than at method entry, per Task 9.
        using var activity = StartAppendActivity(
            plan.Version, Encoding.UTF8.GetByteCount(content.NormalizedJson));

        // A row that will carry tokens is hashed with a key (see AesGcmFieldCipher.KeyedHash); the
        // dedup compares in that scheme. A head hashed in the other scheme misses once — one extra row.
        var dataHash = encryption.KeyedHash
            ? InstanceDataProtector.KeyedDataHash(content, encryption.Secret!)
            : InstanceData.ComputeDataHash(content);
        var isDuplicate = encryption.Secret is not null
            ? head is not null && string.Equals(dataHash, head.DataHash, StringComparison.OrdinalIgnoreCase)
            : plan.IsDuplicate;

        if (isDuplicate)
        {
            return null;
        }

        await ValidateAgainstSchemaAsync(schema, content);

        var stored = Seal(instance.Id, content, encryption);

        // A strategy append always sits at or above the head → it takes the latest flag. Its Sequence is assigned by
        // the INSERT itself (PersistAsync).
        var row = new InstanceData(Guid.NewGuid(), instance.Id, plan.Version, stored, dataHash, isLatest: true);

        await PersistAsync(context, instance, row, demoteStaleLatest: head is not null, touchInstance, cancellationToken,
            restoreSessionTimeouts, setSessionTimeouts);
        if (acceptIntoAggregate)
            AcceptIntoAggregate(context, instance, row, demotedStaleLatest: head is not null);
        return row;
    }

    /// <inheritdoc />
    public async Task<InstanceData> AppendExplicitAsync(
        Instance instance,
        Guid id,
        string version,
        JsonData data,
        CancellationToken cancellationToken = default,
        Definitions.Workflow? workflow = null)
    {
        var schema = await LoadSchemaAsync(workflow, cancellationToken);
        data = await OffloadFilesAsync(instance, workflow, schema, data, cancellationToken);

        using var gate = await InstanceWriteGate.AcquireAsync(instance.Id, cancellationToken);
        return await AppendExplicitCoreAsync(instance, id, version, data, schema, cancellationToken);
    }

    private async Task<InstanceData> AppendExplicitCoreAsync(
        Instance instance,
        Guid id,
        string version,
        JsonData data,
        SchemaLoad schemaLoad,
        CancellationToken cancellationToken)
    {
        // Version and data are already known at entry — unlike AppendCoreAsync, no head read is
        // needed to know what is being written.
        using var activity = StartAppendActivity(version, Encoding.UTF8.GetByteCount(data.NormalizedJson));

        var context = await dbContextProvider.GetDbContextAsync();

        var result = await RunLockedAsync<InstanceData>(context, instance, KnownHeadOf(instance), cancellationToken, async (head, _) =>
        {
            // Publish-path dedup: the same explicit version is written once, ever.
            var existing = await context.InstancesData
                .Where(d => d.InstanceId == instance.Id && d.Version == version)
                .OrderByDescending(d => d.Sequence)
                .FirstOrDefaultAsync(cancellationToken);
            if (existing is not null)
            {
                instance.AcceptPersistedData(existing);
                return existing;
            }

            var schema = ResolveSchema(schemaLoad, head);
            var (encryption, _, sanitized) =
                await PrepareEncryptionAsync(context, instance.Id, schema, head, StripComputedFields(schema, data), cancellationToken);
            var content = encryption.Secret is { } secret
                ? protector!.ApplyHashes(sanitized, encryption.Paths.Hash, secret)
                : sanitized;

            // An explicit (possibly older-line) version only takes the latest flag when it
            // compares at or above the head — an older line never steals the global latest.
            var takesLatest = head is null
                || InstanceDataVersionComparer.CompareVersionStrings(version, head.Version) >= 0;

            await ValidateAgainstSchemaAsync(schema, content);

            var stored = Seal(instance.Id, content, encryption);
            var dataHash = encryption.KeyedHash
                ? InstanceDataProtector.KeyedDataHash(content, encryption.Secret!)
                : InstanceData.ComputeDataHash(content);

            // A version below the head gets the next Sequence too (write order), but leaves the head — IsLatest and
            // the instance row's head columns — where it is.
            var row = new InstanceData(id, instance.Id, version, stored, dataHash, takesLatest);

            await PersistAsync(
                context, instance, row, demoteStaleLatest: takesLatest && head is not null, touchInstance: false, cancellationToken);
            AcceptIntoAggregate(context, instance, row, demotedStaleLatest: takesLatest && head is not null);
            return row;
        });

        return result!;
    }

    /// <summary>
    /// Computes a strategy append's identity from the authoritative head: the full merged
    /// content, the no-change dedup verdict (hash of the MERGED result against the head's hash —
    /// a delta-only duplicate never matches raw), and the semantic version. Pure so the contract
    /// is unit-testable; <see cref="AppendAsync"/> calls it under the row lock; the row's
    /// Sequence is assigned by its INSERT.
    /// <para>
    /// <paramref name="legacyPipeline"/> is the <c>InstanceDataWrite:LegacyAppendPipeline</c>
    /// kill-switch (B9): true routes to the original multi-pass <see cref="PlanAppendLegacy"/>;
    /// false (default) takes the single-pass <see cref="JsonCanonicalizer.MergeAndCanonicalize"/>
    /// path, which is byte-parity proven against it (see
    /// <c>JsonCanonicalizerParityTests</c> and <c>InstanceDataWriteServicePipelineTests</c>).
    /// </para>
    /// <para>
    /// <paramref name="preserveNumericPrecision"/> is the <c>InstanceDataWrite:PreserveNumericPrecision</c>
    /// opt-in (see <see cref="BBT.Workflow.BackgroundJobs.Options.InstanceDataWriteOptions"/>):
    /// it only selects the <see cref="JsonNumberPolicy"/> passed into the canonicalizer on this
    /// (non-legacy) path, and is ignored whenever <paramref name="legacyPipeline"/> is true.
    /// </para>
    /// </summary>
    internal static AppendPlan PlanAppend(
        InstanceDataHeadRow? head,
        JsonData delta,
        VersionStrategy? versionStrategy,
        bool legacyPipeline,
        bool preserveNumericPrecision = false)
    {
        if (legacyPipeline)
        {
            return PlanAppendLegacy(head, delta, versionStrategy);
        }

        if (head is null)
        {
            // Nothing to merge yet — this IS the legacy head-null result already (delta passed
            // through untouched). Deliberately NOT routed through JsonCanonicalizer: that path
            // replicates JsonData.Merge's Expando round-trip (camelCase + number reformat), which
            // the legacy head-null branch never invokes (it skips Merge entirely). Canonicalizing
            // against an empty base would therefore silently reformat the very first row of every
            // instance — a real byte-parity break, not a hypothetical one; pinned by
            // InstanceDataWriteServicePipelineTests.Append_NewPipeline_ProducesSameRow_AsLegacy_WhenHeadIsNull.
            return new AppendPlan(delta, WorkflowConstants.DefaultVersion, IsDuplicate: false);
        }

        var numberPolicy = preserveNumericPrecision
            ? JsonNumberPolicy.PreservePrecision
            : JsonNumberPolicy.Legacy;
        var baseElement = new JsonData(head.Data).JsonElement;
        var result = JsonCanonicalizer.MergeAndCanonicalize(baseElement, delta.JsonElement, numberPolicy);

        // No-change dedup on the MERGED result, same rule as legacy — the canonicalizer's hash
        // is byte-parity proven equal to ComputeDataHash(legacy merged content), so this compares
        // correctly even across a duplicate written by the OTHER pipeline.
        var isDuplicate = string.Equals(result.DataHash, head.DataHash, StringComparison.OrdinalIgnoreCase);

        var content = JsonData.FromNormalized(result.NormalizedJson);
        var version = InstanceData.IncrementVersion(head.Version, versionStrategy ?? VersionStrategy.None);
        return new AppendPlan(content, version, isDuplicate);
    }

    /// <summary>
    /// Original multi-pass append plan (<c>JsonData.Merge</c> → <c>NormalizedJson</c> →
    /// <c>ComputeDataHash</c>), preserved verbatim as the kill-switch fallback and as the
    /// byte-parity oracle's production twin.
    /// </summary>
    internal static AppendPlan PlanAppendLegacy(
        InstanceDataHeadRow? head,
        JsonData delta,
        VersionStrategy? versionStrategy)
    {
        if (head is null)
        {
            return new AppendPlan(delta, WorkflowConstants.DefaultVersion, IsDuplicate: false);
        }

        var content = new JsonData(head.Data).Merge(delta);

        // No-change dedup on the MERGED result — an idempotent duplicate (e.g. a repeated
        // callback stamping a key that is already set) writes nothing.
        var isDuplicate = string.Equals(
            InstanceData.ComputeDataHash(content), head.DataHash, StringComparison.OrdinalIgnoreCase);

        var version = InstanceData.IncrementVersion(head.Version, versionStrategy ?? VersionStrategy.None);
        return new AppendPlan(content, version, isDuplicate);
    }

    /// <summary>
    /// Runs <paramref name="body"/> inside the row-lock scope: within the ambient transaction
    /// when one is open, otherwise inside a local transaction committed on success. SET LOCAL
    /// timeouts and the Postgres error mapping (lock wait → 409, statement timeout → 503) wrap
    /// the whole scope. The body receives the authoritative head, read under the lock in the
    /// same network round-trip that took it (<see cref="LockAndReadHeadAsync"/>).
    /// </summary>
    private async Task<T?> RunLockedAsync<T>(
        WorkflowDbContext context,
        Instance instance,
        InstanceData? knownHead,
        CancellationToken cancellationToken,
        Func<InstanceDataHeadRow?, bool, Task<T?>> body,
        BusyRelease? release = null) where T : class
    {
        var gate = ContextGates.GetValue(context, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await RunLockedCoreAsync(context, instance, knownHead, cancellationToken, body, release);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<T?> RunLockedCoreAsync<T>(
        WorkflowDbContext context,
        Instance instance,
        InstanceData? knownHead,
        CancellationToken cancellationToken,
        Func<InstanceDataHeadRow?, bool, Task<T?>> body,
        BusyRelease? release) where T : class
    {
        var instanceId = instance.Id;
        var options = executionOptions.Value.InstanceDataWrite;
        var schema = SanitizeIdentifier(context.CurrentSchemaName ?? "public");

        var ownsTransaction = context.Database.CurrentTransaction is null;
        var transaction = ownsTransaction
            ? await context.Database.BeginTransactionAsync(cancellationToken)
            : null;

        await using (transaction)
        {
            try
            {
                var locked = await LockAndReadHeadAsync(
                    context, schema, instanceId, knownHead?.Sequence, options, cancellationToken, release);
                instance.NoteStateAtDataWrite(locked.State);

                // The head did not move since this aggregate loaded it: the in-memory row is the head (rows are
                // immutable and (InstanceId, Sequence) names one), so nothing was read from InstancesData.
                var moved = locked.DataSequence != knownHead?.Sequence;
                var head = moved ? locked.Head : InstanceDataHeadRow.From(knownHead);

                var result = await body(head, moved);

                if (transaction is not null)
                    await transaction.CommitAsync(cancellationToken);

                return result;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
            {
                logger.InstanceDataLockWaitTimeout(instanceId, options.LockTimeoutMs);
                throw new InstanceDataLockTimeoutException(instanceId);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.QueryCanceled)
            {
                logger.InstanceDataWriteStatementTimeout(instanceId, options.StatementTimeoutMs);
                throw new InstanceDataWriteTimeoutException(instanceId);
            }
        }
    }

    /// <summary>
    /// The lock prologue as ONE network round-trip: the transaction-scoped timeouts (SET LOCAL —
    /// PgBouncer transaction-mode safe), the parent <c>Instances</c> row lock returning the row's
    /// <c>CurrentState</c> and <c>DataSequence</c> (the head's identity — the head's numeric version parts come with
    /// the head row itself), and the head read — only when the head is not the one the caller already holds.
    /// <para>
    /// The head statement joins the locked row to the data row it names
    /// (<c>d."Sequence" = i."DataSequence"</c>, served by <c>UX_InstancesData_Instance_Sequence</c>) and is filtered by
    /// <c>i."DataSequence" IS DISTINCT FROM <paramref name="knownHeadSequence"/></c>: when the head did not move since
    /// the caller loaded it, the filter rejects the one <c>Instances</c> row and <c>InstancesData</c> is never read
    /// (the caller's in-memory row is the head). A moved head — a concurrent updateData or sub-item write — or an
    /// aggregate loaded without its data (<paramref name="knownHeadSequence"/> null) is read by (InstanceId, Sequence).
    /// </para>
    /// <para>
    /// Pipelined through <see cref="NpgsqlBatch"/> (extended protocol): the statements still run
    /// strictly one after another on the server, so the head SELECT starts only after the
    /// <c>FOR UPDATE</c> has been granted and takes its own READ COMMITTED snapshot. They are NOT merged into one
    /// statement on purpose: a single <c>SELECT … FOR UPDATE</c> joining the head would read the
    /// joined rows from a snapshot taken before the lock wait ended, and a writer that committed
    /// during that wait would be missed.
    /// </para>
    /// <para>
    /// Every InstanceData writer for this instance serializes on the row lock until the enclosing
    /// transaction commits. A brand-new instance matches no row (no competitor can see it yet) and
    /// has no head. A lock wait beyond <c>lock_timeout</c> surfaces as 55P03 from the batch and is
    /// mapped by the caller exactly as before.
    /// </para>
    /// <para>
    /// A resting hop's guarded Busy → Active release (<paramref name="release"/>) is the batch's FIRST statement: it
    /// is the same set-based CAS <c>TryReleaseBusyAsync</c> sends on its own (guard in the WHERE, <c>ModifiedAt</c>, the
    /// effective status when the row owns it), placed before the timeouts so its row-lock wait is governed exactly as
    /// before; the row lock it takes is the one the <c>FOR UPDATE</c> then already holds.
    /// </para>
    /// </summary>
    private static async Task<LockedHead> LockAndReadHeadAsync(
        WorkflowDbContext context,
        string schema,
        Guid instanceId,
        long? knownHeadSequence,
        InstanceDataWriteOptions options,
        CancellationToken cancellationToken,
        BusyRelease? release = null)
    {
        using var activity = PipelineStepActivityHelper.StartOperationActivity("Db.LockAndReadHead");
        activity?.SetTag(TelemetryConstants.TagNames.InstanceId, instanceId);

        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction?)context.Database.CurrentTransaction?.GetDbTransaction();

        await using var batch = new NpgsqlBatch(connection, transaction);
        if (release is not null)
            batch.BatchCommands.Add(BuildBusyRelease(schema, instanceId, release));
        batch.BatchCommands.Add(new NpgsqlBatchCommand($"SET LOCAL lock_timeout = '{options.LockTimeoutMs}ms'"));
        batch.BatchCommands.Add(new NpgsqlBatchCommand($"SET LOCAL statement_timeout = '{options.StatementTimeoutMs}ms'"));

        var lockCommand = new NpgsqlBatchCommand(
            $"SELECT \"CurrentState\", \"DataSequence\" " +
            $"FROM \"{schema}\".\"Instances\" WHERE \"Id\" = $1 FOR UPDATE");
        lockCommand.Parameters.AddWithValue(instanceId);
        batch.BatchCommands.Add(lockCommand);

        var headCommand = new NpgsqlBatchCommand(
            $"SELECT d.\"Id\", d.\"Version\", d.\"DataHash\", d.\"Data\"::text AS \"Data\", d.\"Sequence\" " +
            $"FROM \"{schema}\".\"Instances\" i " +
            $"JOIN \"{schema}\".\"InstancesData\" d ON d.\"InstanceId\" = i.\"Id\" AND d.\"Sequence\" = i.\"DataSequence\" " +
            $"WHERE i.\"Id\" = $1 AND i.\"DataSequence\" IS DISTINCT FROM $2");
        headCommand.Parameters.AddWithValue(instanceId);
        headCommand.Parameters.Add(new NpgsqlParameter { Value = (object?)knownHeadSequence ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint });
        batch.BatchCommands.Add(headCommand);

        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);

        // The lock returns the row's CurrentState: under READ COMMITTED a FOR UPDATE that waited returns the row
        // as the writer it waited for committed it, so this is the state (and the head) at the moment of the write
        // (read by an updateData to see a chain that moved the instance under it — ParkedGateRecheck). Result sets
        // are told apart by their first column's name rather than by position, which keeps this independent of how
        // the driver surfaces the row-less SET results.
        var locked = new LockedHead(null, null, null);
        var released = false;
        try
        {
            return await ReadLockedHeadAsync();
        }
        finally
        {
            // Every result set before the lock's has been read by then; a failure leaves the release unsent.
            if (release is not null && locked.Read)
                release.Complete(released);
        }

        async Task<LockedHead> ReadLockedHeadAsync()
        {
        do
        {
            if (reader.FieldCount == 0)
                continue;

            if (reader.GetName(0) == ReleasedColumn)
            {
                released = await reader.ReadAsync(cancellationToken);
                continue;
            }

            if (reader.GetName(0) == "CurrentState")
            {
                locked = await reader.ReadAsync(cancellationToken)
                    ? new LockedHead(
                        await reader.IsDBNullAsync(0, cancellationToken) ? null : reader.GetString(0),
                        await reader.IsDBNullAsync(1, cancellationToken) ? null : reader.GetInt64(1),
                        null)
                    : locked;
                locked = locked with { Read = true };
                continue;
            }

            if (!await reader.ReadAsync(cancellationToken))
                return locked;

            return locked = locked with
            {
                Head = new InstanceDataHeadRow
                {
                    Id = reader.GetGuid(0),
                    Version = reader.GetString(1),
                    DataHash = reader.GetString(2),
                    Data = reader.GetString(3),
                    Sequence = reader.GetInt64(4)
                }
            };
        } while (await reader.NextResultAsync(cancellationToken));

        return locked;
        }
    }

    private const string ReleasedColumn = "Released";

    /// <summary>
    /// The guarded Busy → Active CAS of <c>EfCoreInstanceRepository.TryReleaseBusyAsync</c>, as a batch statement that
    /// returns one row when it matched.
    /// </summary>
    private static NpgsqlBatchCommand BuildBusyRelease(string schema, Guid instanceId, BusyRelease release)
    {
        var setEffective = release.EffectiveStatus is null ? string.Empty : ", \"EffectiveStatus\" = $5";
        var command = new NpgsqlBatchCommand(
            $"UPDATE \"{schema}\".\"Instances\" SET \"Status\" = $2, \"ModifiedAt\" = $3{setEffective} " +
            $"WHERE \"Id\" = $1 AND \"Status\" = $4 RETURNING 1 AS \"{ReleasedColumn}\"");
        command.Parameters.AddWithValue(instanceId);
        command.Parameters.AddWithValue(InstanceStatus.Active.Code);
        command.Parameters.AddWithValue(DateTime.UtcNow);
        command.Parameters.AddWithValue(InstanceStatus.Busy.Code);
        if (release.EffectiveStatus is not null)
            command.Parameters.AddWithValue(release.EffectiveStatus.Code);
        return command;
    }

    /// <summary>
    /// What the lock prologue returned: the locked row's <c>CurrentState</c> and <c>DataSequence</c>, and the head
    /// row when it was read (null when the caller's head is still current or there is no data row). <c>Read</c>: the
    /// lock's result set was reached, so every statement before it ran.
    /// </summary>
    private sealed record LockedHead(string? State, long? DataSequence, InstanceDataHeadRow? Head, bool Read = false);

    /// <summary>
    /// The persisted head a caller already holds: the hop buffer's base row, else the aggregate's loaded latest row
    /// (null when the aggregate was loaded without its data, which makes the lock prologue read the head).
    /// </summary>
    private static InstanceData? KnownHeadOf(Instance instance) =>
        instance.DataBuffer is { } buffer ? buffer.BaseRow : instance.LatestData;

    /// <summary>
    /// Puts the transaction's <c>lock_timeout</c> / <c>statement_timeout</c> back to the session's values after the
    /// data write. The lock prologue sets them with <c>SET LOCAL</c> for the remainder of the transaction, which is
    /// right for the short funnel (the transaction ends with the write) but would make them govern the rest of a hop
    /// flush — the batched <c>SaveChanges</c> of the instance, the record and the journal — with limits sized for a
    /// single-row lock and insert (<c>InstanceDataWrite:LockTimeoutMs</c> 5 000 ms,
    /// <c>StatementTimeoutMs</c> 10 000 ms by default). <c>SET LOCAL … TO DEFAULT</c> restores the session value and
    /// stays transaction-scoped, so it is PgBouncer transaction-mode safe like the prologue.
    /// </summary>
    private static void AddSessionTimeoutReset(NpgsqlBatch batch)
    {
        batch.BatchCommands.Add(new NpgsqlBatchCommand("SET LOCAL lock_timeout TO DEFAULT"));
        batch.BatchCommands.Add(new NpgsqlBatchCommand("SET LOCAL statement_timeout TO DEFAULT"));
    }

    private static async Task RestoreSessionTimeoutsAsync(WorkflowDbContext context, CancellationToken cancellationToken)
    {
        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction?)context.Database.CurrentTransaction?.GetDbTransaction();
        await using var batch = new NpgsqlBatch(connection, transaction);
        AddSessionTimeoutReset(batch);
        await batch.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Demotes the stale latest row when needed and inserts the new row DIRECTLY (never via the
    /// aggregate navigation) — the statements pipelined in ONE round-trip, executed in order.
    /// The caller takes the row into its aggregate (<see cref="AcceptIntoAggregate"/>): a direct append at
    /// once, the hop flush after its commit.
    /// <para>
    /// The INSERT assigns the row's <c>Sequence</c> itself — the instance's highest sequence + 1, an index-only probe
    /// of <c>UX_InstancesData_Instance_Sequence</c> under the row lock this writer holds — and returns it. Not the head's
    /// sequence + 1: a published version below the head takes a sequence without becoming the head, so the head is
    /// not always the highest.
    /// </para>
    /// <para>
    /// A row that takes <c>IsLatest</c> writes the instance row's head columns in the SAME statement
    /// (<c>WITH ins AS (INSERT … RETURNING) UPDATE "Instances" …</c>): the demote, the new latest row and the instance's
    /// <c>DataMajor</c>/<c>DataMinor</c>/<c>DataPatch</c>/<c>DataSequence</c> commit together on every write path, and no
    /// path pays a command for it. With <paramref name="touchInstance"/> (updateData only, see
    /// <see cref="IInstanceDataWriteService.AppendAsync"/>) that UPDATE also stamps <c>Instances.ModifiedAt</c> with the
    /// row's <c>EnteredAt</c>.
    /// </para>
    /// <para>
    /// The INSERT is written by hand rather than through <c>SaveChangesAsync</c> so it can share
    /// the round-trip with the demote; the column list is the entity's whole mapping
    /// (<c>InstancesModelCreatingExtensions</c>: no audit or concurrency columns), and the
    /// Testcontainers suite reads every row back through EF.
    /// </para>
    /// </summary>
    private async Task PersistAsync(
        WorkflowDbContext context,
        Instance instance,
        InstanceData row,
        bool demoteStaleLatest,
        bool touchInstance,
        CancellationToken cancellationToken,
        bool restoreSessionTimeouts = false,
        bool setSessionTimeouts = false)
    {
        var schema = SanitizeIdentifier(context.CurrentSchemaName ?? "public");

        using var activity = PipelineStepActivityHelper.StartOperationActivity("Db.InsertInstanceData");
        activity?.SetTag(TelemetryConstants.TagNames.InstanceId, row.InstanceId);

        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction?)context.Database.CurrentTransaction?.GetDbTransaction();

        await using var batch = new NpgsqlBatch(connection, transaction);

        // A creation append has no lock prologue to carry the transaction's timeouts: they ride this batch instead,
        // with the same values and scope the prologue gives them.
        if (setSessionTimeouts)
        {
            var options = executionOptions.Value.InstanceDataWrite;
            batch.BatchCommands.Add(new NpgsqlBatchCommand($"SET LOCAL lock_timeout = '{options.LockTimeoutMs}ms'"));
            batch.BatchCommands.Add(new NpgsqlBatchCommand($"SET LOCAL statement_timeout = '{options.StatementTimeoutMs}ms'"));
        }

        NpgsqlBatchCommand? demote = null;
        if (demoteStaleLatest)
        {
            demote = new NpgsqlBatchCommand(
                $"UPDATE \"{schema}\".\"InstancesData\" SET \"IsLatest\" = FALSE " +
                $"WHERE \"InstanceId\" = $1 AND \"IsLatest\"");
            demote.Parameters.AddWithValue(row.InstanceId);
            batch.BatchCommands.Add(demote);
        }

        batch.BatchCommands.Add(BuildInsert(schema, row, touchInstance));

        // The hop flush keeps its transaction open after the data write: the lock prologue's timeouts are sized for
        // this write, so they end with it — same round-trip, no extra command.
        if (restoreSessionTimeouts)
            AddSessionTimeoutReset(batch);

        await using (var reader = await batch.ExecuteReaderAsync(cancellationToken))
        {
            do
            {
                if (reader.FieldCount == 1 && reader.GetName(0) == nameof(InstanceData.Sequence)
                    && await reader.ReadAsync(cancellationToken))
                    row.Sequence = reader.GetInt64(0);
            } while (await reader.NextResultAsync(cancellationToken));
        }

        if (demote is { RecordsAffected: > 0 })
            logger.InstanceDataStaleLatestDemoted(row.InstanceId, row.Sequence);

        if (touchInstance && row.IsLatest)
            AcknowledgeModifiedAt(context, instance, row.EnteredAt);
    }

    /// <summary>
    /// The row's INSERT, returning its <c>Sequence</c>; for a row taking <c>IsLatest</c> wrapped so that the same
    /// statement writes the instance row's head columns (and <c>ModifiedAt</c> with <paramref name="touchInstance"/>).
    /// A data-modifying CTE runs whether or not the outer query reads it, and the outer SELECT returns the sequence
    /// even when the instance row is not there to update.
    /// </summary>
    private static NpgsqlBatchCommand BuildInsert(string schema, InstanceData row, bool touchInstance)
    {
        var insert =
            $"INSERT INTO \"{schema}\".\"InstancesData\" " +
            "(\"Id\", \"InstanceId\", \"Version\", \"Major\", \"Minor\", \"Patch\", \"Sequence\", \"IsLatest\", " +
            "\"ETag\", \"DataHash\", \"Data\", \"EnteredAt\") " +
            "VALUES ($1, $2, $3, $4, $5, $6, " +
            $"(SELECT COALESCE(MAX(m.\"Sequence\"), 0) + 1 FROM \"{schema}\".\"InstancesData\" m WHERE m.\"InstanceId\" = $2), " +
            "$7, $8, $9, CAST($10 AS jsonb), $11) RETURNING \"Sequence\"";

        var sql = row.IsLatest
            ? $"WITH ins AS ({insert}), head AS (UPDATE \"{schema}\".\"Instances\" SET " +
              "\"DataMajor\" = $4, \"DataMinor\" = $5, \"DataPatch\" = $6, \"DataSequence\" = (SELECT \"Sequence\" FROM ins)" +
              (touchInstance ? ", \"ModifiedAt\" = $11" : string.Empty) +
              " WHERE \"Id\" = $2) SELECT \"Sequence\" FROM ins"
            : insert;

        var command = new NpgsqlBatchCommand(sql);
        command.Parameters.AddWithValue(row.Id);
        command.Parameters.AddWithValue(row.InstanceId);
        command.Parameters.AddWithValue(row.Version);
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)row.Major ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Integer });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)row.Minor ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Integer });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)row.Patch ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Integer });
        command.Parameters.AddWithValue(row.IsLatest);
        command.Parameters.AddWithValue(row.ETag);
        command.Parameters.AddWithValue(row.DataHash);
        command.Parameters.AddWithValue(row.Data.Json);
        command.Parameters.AddWithValue(row.EnteredAt);
        return command;
    }

    /// <summary>
    /// Takes a row this service wrote by hand into the caller's aggregate. A direct append does it right after the
    /// insert; the hop flush only after its transaction committed (<see cref="AcceptBufferWriteAsync"/>), so a flush
    /// that rolls back leaves the aggregate and its buffer as they were and can be written again.
    /// </summary>
    private static void AcceptIntoAggregate(WorkflowDbContext context, Instance instance, InstanceData row, bool demotedStaleLatest)
    {
        // Persisted by hand, so tell the tracker so: Unchanged, never Added. When the aggregate is
        // tracked in THIS context, relationship fixup attaches the row to its collection from here —
        // AcceptPersistedData is Id-idempotent.
        context.InstancesData.Attach(row);
        instance.AcceptPersistedData(row);

        // AcceptPersistedData also flips the previous latest row's IsLatest in memory. When that row
        // is tracked (an aggregate loaded with its data), the tracker now sees a modification the
        // demote has ALREADY written, and the next SaveChanges on this context would emit a
        // second, redundant `UPDATE InstancesData SET IsLatest = false WHERE Id = …` — one more
        // write per hop (measured: once per start). Tell the tracker the column is in sync.
        if (demotedStaleLatest)
            AcknowledgeDemotedRows(context, row);

        if (row.IsLatest)
            AcknowledgeHeadColumns(context, instance);
    }

    /// <summary>
    /// The head columns AcceptPersistedData just mirrored are already persisted (the INSERT statement wrote them) and
    /// EF never writes them anyway (after-save Ignore); marking them clean keeps them from counting as a change of
    /// the row — the hop flush stamps <c>ModifiedAt</c> on a row it sees modified.
    /// </summary>
    private static void AcknowledgeHeadColumns(WorkflowDbContext context, Instance instance)
    {
        var entry = context.Entry(instance);
        if (entry.State is not (EntityState.Unchanged or EntityState.Modified))
            return;

        foreach (var name in HeadColumns)
        {
            var property = entry.Property(name);
            property.OriginalValue = property.CurrentValue;
            property.IsModified = false;
        }
    }

    private static readonly string[] HeadColumns =
        [nameof(Instance.DataMajor), nameof(Instance.DataMinor), nameof(Instance.DataPatch), nameof(Instance.DataSequence)];

    /// <summary>
    /// Mirrors the batch's <c>ModifiedAt</c> write onto the caller's aggregate. When this context tracks
    /// the aggregate the column is marked in sync: the value is already persisted, and leaving it
    /// pending would make updateData's <c>ChangeState($self)</c> save — a no-op — send an UPDATE.
    /// </summary>
    private static void AcknowledgeModifiedAt(WorkflowDbContext context, Instance instance, DateTime modifiedAt)
    {
        instance.ModifiedAt = modifiedAt;

        var entry = context.Entry(instance);
        if (entry.State is not (EntityState.Unchanged or EntityState.Modified))
            return;

        var property = entry.Property(i => i.ModifiedAt);
        property.OriginalValue = modifiedAt;
        property.IsModified = false;
    }

    private static void AcknowledgeDemotedRows(WorkflowDbContext context, InstanceData inserted)
    {
        foreach (var entry in context.ChangeTracker.Entries<InstanceData>())
        {
            if (entry.Entity.InstanceId != inserted.InstanceId || entry.Entity.Id == inserted.Id)
                continue;

            var isLatest = entry.Property(nameof(InstanceData.IsLatest));
            if (!isLatest.IsModified || entry.Entity.IsLatest)
                continue;

            isLatest.OriginalValue = false;
            isLatest.IsModified = false;
        }
    }

    /// <summary>
    /// x-storage defence in depth (spec §3): <c>content</c> produced by task outputs or subflow output mappings is
    /// offloaded (Trusted) before the row is written. Runs outside the instance write gate and the row lock.
    /// </summary>
    /// <remarks>
    /// Runs on every append, so the no-op path does no extra I/O: the fields come from the schema the append already
    /// loaded (<see cref="LoadSchemaAsync"/>; no second component-cache read) through a memo whose hit allocates
    /// nothing. No workflow or no master schema on it (same rule as validation — the caller holds the definition), a
    /// host without the Application module (workers, DbMigrator), a master schema without <c>x-storage</c> fields, or
    /// a delta with no <c>content</c> or <c>file</c> member at any <c>x-storage</c> path (read-only probe, no mutable
    /// DOM) ⇒ no span and no offload call. A master schema that could not be loaded refuses the write
    /// (<see cref="FileSchemaUnavailableException"/>, 503) when the delta could carry a file — the paths are unknown —
    /// and leaves any other delta alone. A failure throws (<see cref="FileOffloadFailure"/>: 503 store unavailable /
    /// 400 invalid node) and follows the caller's normal error path; nothing has been written.
    /// </remarks>
    private async Task<JsonData> OffloadFilesAsync(
        Instance instance,
        Definitions.Workflow? workflow,
        SchemaLoad schemaLoad,
        JsonData delta,
        CancellationToken cancellationToken)
    {
        if (workflow is null || (schemaLoad.Schema is null && schemaLoad.FailedKey is null))
            return delta;

        // Resolved lazily for the same reason as IComponentCacheStore: the service lives in the Application module.
        var offloadService = serviceProvider.GetService<IFileOffloadService>();
        if (offloadService is null)
            return delta;

        var element = delta.JsonElement;
        if (element.ValueKind != System.Text.Json.JsonValueKind.Object)
            return delta;

        if (schemaLoad.Schema is not { } schema)
        {
            return FileNodeWalker.AnyFileShapedNode(element)
                ? throw new FileSchemaUnavailableException(schemaLoad.FailedKey!)
                : delta;
        }

        var fields = offloadService.GetFields(schema);
        if (fields.Count == 0 || !FileNodeWalker.AnyContentOrFile(element, fields))
            return delta;

        using var activity = PipelineStepActivityHelper.StartOperationActivity("Files.Offload");
        var result = await offloadService.OffloadAsync(new FileOffloadRequest(
            workflow, instance.Id, element, LatestData: null, FileOffloadMode.Trusted, fields), cancellationToken);
        if (!result.IsSuccess)
        {
            activity?.SetStatus(ActivityStatusCode.Error, result.Error.Code);
            throw FileOffloadFailure.ToException(result.Error);
        }

        return result.Value!.Changed && result.Value.Payload is { } payload
            ? JsonData.FromElement(payload)
            : delta;
    }

    /// <summary>
    /// The master schema as loaded before the write gate: <see cref="FailedKey"/> is set when the workflow names a
    /// schema that could not be loaded (the head-dependent decision is taken under the lock, <see cref="ResolveSchema"/>).
    /// </summary>
    private readonly record struct SchemaLoad(SchemaDefinition? Schema, string? FailedKey);

    /// <summary>
    /// Loads the workflow's master schema once per append, before the write gate — validation, <c>x-encryption</c>
    /// and <c>x-storage</c> all read it.
    /// </summary>
    /// <remarks>
    /// The definition arrives as an argument from the caller, which already holds it (the pipeline
    /// context, the script context, the start path's own load). It used to be read from an ambient
    /// scope, and a caller running outside such a scope silently skipped validation; passing it
    /// explicitly keeps that outcome visible at each call site instead of hiding it here.
    /// </remarks>
    private async Task<SchemaLoad> LoadSchemaAsync(
        Definitions.Workflow? workflow,
        CancellationToken cancellationToken)
    {
        if (workflow?.Schema is null)
            return default;

        // Resolved lazily: IComponentCacheStore lives in the Application module, which non-HTTP
        // hosts (workers, DbMigrator) do not load. Those hosts never pass a workflow, so this line
        // is not reached there; the null-check is a belt-and-braces skip.
        var componentCacheStore = serviceProvider.GetService<IComponentCacheStore>();
        if (componentCacheStore is null)
        {
            logger.InstanceDataSchemaLoadFailed(workflow.Schema.Key, "IComponentCacheStore is not registered in this host");
            return new SchemaLoad(null, workflow.Schema.Key);
        }

        var schemaResult = await componentCacheStore.GetSchemaAsync(workflow.Schema, cancellationToken);
        if (!schemaResult.IsSuccess)
        {
            logger.InstanceDataSchemaLoadFailed(workflow.Schema.Key, schemaResult.Error.Message);
            return new SchemaLoad(null, workflow.Schema.Key);
        }

        return new SchemaLoad(schemaResult.Value, null);
    }

    /// <summary>
    /// The loaded schema, or — when it could not be loaded — skipped (logged at load) as before, unless the
    /// instance's head already carries <c>x-encryption</c> values: then the write cannot know which paths to protect
    /// and is refused (<see cref="EncryptionSchemaUnavailableException"/>, 503) instead of storing them in plaintext.
    /// </summary>
    private SchemaDefinition? ResolveSchema(SchemaLoad load, InstanceDataHeadRow? head)
        => load.FailedKey is { } key ? SchemaUnavailable(key, head) : load.Schema;

    // An instance whose head already carries x-encryption values is known to use them: without the schema the
    // write cannot know which paths to protect, so it is refused rather than stored in plaintext.
    private SchemaDefinition? SchemaUnavailable(string schemaKey, InstanceDataHeadRow? head) =>
        protector is not null && head is not null && EncryptedValueFormat.MayContainReserved(head.Data)
            ? throw new EncryptionSchemaUnavailableException(schemaKey)
            : null;

    /// <summary>
    /// Validates the (plaintext) content against the resolved master schema — the same contract the old
    /// aggregate mutation methods enforced.
    /// </summary>
    private Task ValidateAgainstSchemaAsync(SchemaDefinition? schema, JsonData content)
    {
        if (schema is null)
            return Task.CompletedTask;

        var validationResult = jsonSchemaValidator.Validate(schema.Schema, content.JsonElement);
        if (!validationResult.IsSuccess)
        {
            throw new SchemaValidationException(
                validationResult.Error.Message ?? "Schema Validation Error",
                validationResult.Error.ValidationErrors?.ToList().AsReadOnly());
        }

        return Task.CompletedTask;
    }

    // ── x-computed ───────────────────────────────────────────────────────────

    /// <summary>
    /// Drops the master schema's runtime <c>x-computed</c> fields from what is about to be stored: they are evaluated on
    /// every read (<c>IComputedFieldReadService</c>) and never persisted, so a value a client echoes back — or a stale
    /// one in a mapping's output — never reaches instance data.
    /// </summary>
    private static JsonData StripComputedFields(SchemaDefinition? schema, JsonData data)
    {
        if (schema is null)
            return data;

        var rules = Definitions.Schemas.ComputedFieldParser.GetRules(schema);
        if (rules.Count == 0 || data.JsonElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            return data;

        System.Text.Json.Nodes.JsonObject? root = null;
        foreach (var rule in rules)
        {
            root ??= System.Text.Json.Nodes.JsonNode.Parse(data.Json)!.AsObject();
            System.Text.Json.Nodes.JsonNode? parent = root;
            foreach (var segment in rule.ParentPath.Length == 0 ? [] : rule.ParentPath.Split('.'))
                parent = parent is System.Text.Json.Nodes.JsonObject obj && obj.TryGetPropertyValue(segment, out var next) ? next : null;

            (parent as System.Text.Json.Nodes.JsonObject)?.Remove(rule.Name);
        }

        var stripped = System.Text.Json.JsonSerializer.SerializeToElement(root);
        return System.Text.Json.JsonElement.DeepEquals(stripped, data.JsonElement) ? data : JsonData.FromElement(stripped);
    }

    // ── x-encryption (hash, encrypt) ─────────────────────────────────────────

    /// <summary>What an append has to do about <c>x-encryption</c>.</summary>
    private sealed record EncryptionPlan(ProtectedPaths Paths, InstanceDataView? HeadView, InstanceSecretMaterial? Secret)
    {
        public static readonly EncryptionPlan None = new(ProtectedPaths.None, null, null);

        /// <summary>The new row's DataHash is keyed when the row can carry encrypt tokens.</summary>
        public bool KeyedHash => Secret is not null && Paths.Encrypt.Count > 0;
    }

    /// <summary>
    /// Resolves the instance's secret (creating it on the first protected write, under the row lock), opens the head so
    /// the merge, dedup and validation work on the engine's view, and rejects any reserved-prefix value the delta
    /// introduces other than the value already stored at the same path. Returns the plan, the head in its opened form and
    /// the sanitized delta.
    /// </summary>
    private async Task<(EncryptionPlan Plan, InstanceDataHeadRow? Head, JsonData Delta)> PrepareEncryptionAsync(
        WorkflowDbContext context,
        Guid instanceId,
        SchemaDefinition? schema,
        InstanceDataHeadRow? head,
        JsonData delta,
        CancellationToken cancellationToken)
    {
        if (protector is null)
            return (EncryptionPlan.None, head, delta);

        var paths = schema is null ? ProtectedPaths.None : GetProtectedPaths(schema);
        var writes = paths.Any && (encryptionOptions?.Value.EncryptWrites ?? true);
        var headHasTokens = head is not null && EncryptedValueFormat.MayContainToken(head.Data);

        InstanceSecretMaterial? secret = null;
        if (writes)
            secret = await protector.Secrets.GetOrCreateAsync(context, instanceId, cancellationToken);
        else if (headHasTokens)
            await protector.Secrets.PreloadAsync(context, [instanceId], cancellationToken);

        InstanceDataView? headView = null;
        JsonData? headStored = null;
        if (head is not null)
        {
            headStored = new JsonData(head.Data);
            headView = await protector.UnprotectAsync(context.CurrentSchemaName, instanceId, headStored, cancellationToken);
            if (headView.HasTokens)
                head = new InstanceDataHeadRow { Version = head.Version, DataHash = head.DataHash, Data = headView.Plain.Json };
        }

        delta = protector.SanitizeDelta(instanceId, delta, headStored, headView, paths.Hash);

        // Writes switched off (operator rollback): plaintext on purpose; existing tokens were still opened above.
        return (writes ? new EncryptionPlan(paths, headView, secret) : new EncryptionPlan(ProtectedPaths.None, headView, null),
                head, delta);
    }

    /// <summary>The schema's <c>x-encryption</c> paths, parsed once per resolved schema object.</summary>
    private static ProtectedPaths GetProtectedPaths(SchemaDefinition schema) =>
        ProtectedPathMemo.GetValue(schema, static s =>
        {
            var exposure = Definitions.Schemas.SchemaRolesParser.ParseExposure(s.Schema);
            return new ProtectedPaths(exposure.EncryptPaths, exposure.HashPaths);
        });

    /// <summary>The row as it is stored: the merged content with its <c>encrypt</c> paths sealed.</summary>
    private JsonData Seal(Guid instanceId, JsonData content, EncryptionPlan encryption) =>
        encryption.Secret is { } secret
            ? protector!.Protect(instanceId, content, encryption.Paths.Encrypt, encryption.HeadView, secret).Stored
            : content;

    private static string SanitizeIdentifier(string identifier)
        => identifier.Replace("\"", "", StringComparison.Ordinal);

    /// <summary>
    /// Starts the <c>Instance.AppendData</c> span around an instance-data append, tagged with
    /// the semantic version and the serialized (UTF-8) byte size of the row being written —
    /// never the payload content itself. Extracted from <see cref="AppendCoreAsync"/> /
    /// <see cref="AppendExplicitCoreAsync"/> so the wiring is unit-testable without constructing
    /// this Npgsql-backed service (DbContext, transactions, row locks).
    /// </summary>
    internal static Activity? StartAppendActivity(string version, long sizeBytes)
    {
        var activity = PipelineStepActivityHelper.StartOperationActivity("Instance.AppendData");
        activity?.SetTag(TelemetryConstants.TagNames.DataVersion, version);
        activity?.SetTag(TelemetryConstants.TagNames.DataSizeBytes, sizeBytes);
        return activity;
    }
}

/// <summary>
/// Projection of the current latest InstanceData row, read under the FOR UPDATE lock.
/// Property names match the quoted column names/aliases in the raw query.
/// </summary>
internal sealed class InstanceDataHeadRow
{
    /// <summary>The head row's id. <c>Guid.Empty</c> on the in-memory heads the buffer and the encryption view build.</summary>
    public Guid Id { get; set; }
    public string Version { get; set; } = string.Empty;
    public string DataHash { get; set; } = string.Empty;
    public string Data { get; set; } = string.Empty;

    /// <summary>The head row's per-instance write order.</summary>
    public long Sequence { get; set; }

    /// <summary>The head as the caller already holds it in memory (null passes through).</summary>
    public static InstanceDataHeadRow? From(InstanceData? row) =>
        row is null
            ? null
            : new InstanceDataHeadRow
            {
                Id = row.Id, Version = row.Version, DataHash = row.DataHash, Data = row.Data.Json, Sequence = row.Sequence
            };
}

/// <summary>
/// The identity of a strategy append computed from the authoritative head: merged content,
/// dedup verdict, and the semantic version the new row will carry. The row's Sequence
/// is assigned by its INSERT.
/// </summary>
internal readonly record struct AppendPlan(
    JsonData Content,
    string Version,
    bool IsDuplicate);
