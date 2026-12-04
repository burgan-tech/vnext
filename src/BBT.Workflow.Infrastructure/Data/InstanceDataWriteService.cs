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
/// The single InstanceData writer (architecture decision: immediate per-record persistence, no
/// aggregate-side data mutation). Serializes concurrent writers with the per-instance PostgreSQL
/// <c>FOR UPDATE</c> row lock and computes the ROW'S WHOLE IDENTITY under that lock from the
/// authoritative head: <c>Version</c> = head version + strategy, <c>VersionNo</c> = the next
/// ordinal WITHIN that Version line (1-based; each new semantic version restarts at 1), and
/// the no-change dedup from the merged content's hash. The row is inserted directly (never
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
    /// Serializes appends that arrive on the SAME DbContext concurrently. Parallel task
    /// branches each get their own DI scope, but the ambient (AsyncLocal) UnitOfWork flows
    /// into every branch and hands them all the same schema-bound context — and a Npgsql
    /// connection cannot run two commands at once (NpgsqlOperationInProgressException).
    /// Writers on different contexts are untouched; those serialize on the FOR UPDATE
    /// row lock as designed.
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<WorkflowDbContext, SemaphoreSlim>
        ContextGates = new();

    // The striped per-instance gate (InstanceWriteGate) is taken BEFORE the context is even
    // resolved: GetDbContextAsync itself can touch the shared connection (context/schema
    // materialization in the ambient UnitOfWork), so two branches of the same instance must not
    // enter it concurrently either ("A second operation was started on this context instance").
    //
    // It lives in InstanceWriteGate rather than here because this service is NOT the only writer
    // of an instance's state: SubProcessTaskExecutor.CreateCorrelationAsync read-modify-writes the
    // same parent aggregate from a parallel fan-out branch, and a per-item correlation write and
    // this data append genuinely overlap. Both MUST take the same semaphore — a private gate array
    // here would serialize this service against itself and against nothing else, and the collision
    // would come straight back. Splitting it back into two arrays reintroduces the bug.
    /// <inheritdoc />
    public Task<InstanceData?> AppendAsync(
        Instance instance,
        JsonData delta,
        VersionStrategy? versionStrategy,
        CancellationToken cancellationToken = default,
        Definitions.Workflow? workflow = null,
        bool touchInstance = false) =>
        AppendCoreWithAsync(instance, delta, versionStrategy, null, workflow, touchInstance, cancellationToken);

    /// <inheritdoc />
    public Task<InstanceData?> AppendWithAsync(
        Instance instance,
        JsonData delta,
        VersionStrategy? versionStrategy,
        Func<CancellationToken, Task> inSameTransaction,
        CancellationToken cancellationToken = default,
        Definitions.Workflow? workflow = null,
        bool touchInstance = false) =>
        AppendCoreWithAsync(instance, delta, versionStrategy, inSameTransaction, workflow, touchInstance, cancellationToken);

    private async Task<InstanceData?> AppendCoreWithAsync(
        Instance instance,
        JsonData delta,
        VersionStrategy? versionStrategy,
        Func<CancellationToken, Task>? inSameTransaction,
        Definitions.Workflow? workflow,
        bool touchInstance,
        CancellationToken cancellationToken)
    {
        // Instance data is a JSON object every write is merged into key by key. A non-object delta (a mapping or task
        // output that returned an array, a string, a number or a boolean) would be written as the whole document
        // (JsonCanonicalizer's non-object branch, and the raw first row): refused before anything is read or locked.
        // A JSON null carries nothing to merge — it is the empty object, the same as no output at all (a null never
        // clears a key). Client bodies never get here: intake refuses them with the same code (TransitionValidationService).
        delta = RequireObjectDelta(instance.Id, delta);

        // Before the gate: the master schema is loaded once (validation, x-encryption and x-storage all read it), and
        // the x-storage offload runs here — no binding I/O under the instance gate or the row lock, and the buffered
        // (history: none) path below never sees the bytes either.
        var schema = await LoadSchemaAsync(workflow, cancellationToken);
        delta = await OffloadFilesAsync(instance, workflow, schema, delta, cancellationToken);

        using var gate = await InstanceWriteGate.AcquireAsync(instance.Id, cancellationToken);

        // A buffered (history: none) append writes nothing yet; the flush happens at the instance's
        // Finish, SubFlow handoff or fault, whose own outcome stamps it.
        if (instance.DataBuffer is { } buffer)
        {
            var buffered = await AppendBufferedAsync(instance, buffer, delta, versionStrategy, schema);
            if (inSameTransaction is not null)
                await inSameTransaction(cancellationToken);
            return buffered;
        }

        return await AppendCoreAsync(
            instance, delta, versionStrategy, schema, cancellationToken,
            afterPersist: inSameTransaction, touchInstance: touchInstance);
    }

    /// <summary>
    /// The delta as an object: itself when it is one, the empty object for a JSON null, otherwise
    /// <see cref="InstanceDataNotAnObjectException"/> (nothing is read, locked or written).
    /// </summary>
    internal static JsonData RequireObjectDelta(Guid instanceId, JsonData delta)
    {
        var kind = delta.JsonElement.ValueKind;
        if (InstanceDataShape.NonObjectKind(kind) is { } refused)
            throw new InstanceDataNotAnObjectException(instanceId, refused);

        return kind == System.Text.Json.JsonValueKind.Object ? delta : JsonData.Empty;
    }

    /// <inheritdoc />
    public async Task<InstanceData?> FlushAsync(
        Instance instance,
        Definitions.Workflow? workflow,
        Func<CancellationToken, Task>? inSameTransaction = null,
        CancellationToken cancellationToken = default)
    {
        var buffer = instance.DataBuffer;
        if (buffer is null || !buffer.HasPendingChanges)
        {
            if (inSameTransaction is not null)
                await inSameTransaction(cancellationToken);
            return null;
        }

        var schema = await LoadSchemaAsync(workflow, cancellationToken);
        using var gate = await InstanceWriteGate.AcquireAsync(instance.Id, cancellationToken);
        var baseVersion = buffer.BaseRow?.Version;

        // The accumulated delta is merged onto the PERSISTED head, so encryption, hashing, sanitizing
        // and validation run exactly as for a direct append; only the version is folded from the
        // strategies the buffer accepted.
        var row = await AppendCoreAsync(
            instance,
            buffer.AccumulatedDelta!,
            VersionStrategy.None,
            schema,
            cancellationToken,
            versionResolver: head =>
            {
                if (!string.Equals(head?.Version, baseVersion, StringComparison.Ordinal))
                    logger.InstanceDataBufferDrift(instance.Id, baseVersion, head?.Version);
                return buffer.ResolveVersion(head?.Version);
            },
            afterPersist: inSameTransaction);

        buffer.MarkFlushed(row);
        logger.InstanceDataBufferFlushed(instance.Id, row?.Version, row is not null);
        return row;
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
        SchemaLoad schemaLoad)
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

        var numberPolicy = writeOptions.PreserveNumericPrecision ? JsonNumberPolicy.PreservePrecision : JsonNumberPolicy.Legacy;
        var accumulated = buffer.AccumulatedDelta is { } previous
            ? JsonData.FromNormalized(JsonCanonicalizer.MergeAndCanonicalize(
                previous.JsonElement, delta.JsonElement, numberPolicy).NormalizedJson)
            : delta;

        var row = buffer.Accept(
            instance.Id, plan.Content, InstanceData.ComputeDataHash(plan.Content), plan.Version, accumulated, versionStrategy);
        logger.InstanceDataBuffered(instance.Id, row.Version);
        return row;
    }

    private async Task<InstanceData?> AppendCoreAsync(
        Instance instance,
        JsonData delta,
        VersionStrategy? versionStrategy,
        SchemaLoad schemaLoad,
        CancellationToken cancellationToken,
        Func<InstanceDataHeadRow?, string>? versionResolver = null,
        Func<CancellationToken, Task>? afterPersist = null,
        bool touchInstance = false)
    {
        var context = await dbContextProvider.GetDbContextAsync(cancellationToken);

        return await RunLockedAsync(context, instance.Id, async head =>
        {
            var row = await AppendLockedAsync(
                context, instance, head, delta, versionStrategy, schemaLoad, versionResolver, touchInstance, cancellationToken);

            // Runs inside the row-lock transaction, so a flush and the caller's own save commit together.
            if (afterPersist is not null)
                await afterPersist(cancellationToken);

            return row;
        }, cancellationToken);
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
        CancellationToken cancellationToken)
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

        return await WritePlannedAsync(
            context, instance, head, schema, plan, encryption, PlannedWrite.Merge, touchInstance, cancellationToken);
    }

    /// <summary>What a planned write does beyond a merge's tail: dedup or not, and the caller's check of the result.</summary>
    private sealed record PlannedWrite(bool Deduplicate, Func<System.Text.Json.JsonElement, Result>? Verify)
    {
        public static readonly PlannedWrite Merge = new(Deduplicate: true, Verify: null);
    }

    /// <summary>
    /// The tail every append shares once its content is planned on the opened head: hashes, dedup, the caller's check,
    /// the master schema, the seal and the insert.
    /// </summary>
    private async Task<InstanceData?> WritePlannedAsync(
        WorkflowDbContext context,
        Instance instance,
        InstanceDataHeadRow? head,
        SchemaDefinition? schema,
        AppendPlan plan,
        EncryptionPlan encryption,
        PlannedWrite write,
        bool touchInstance,
        CancellationToken cancellationToken)
    {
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

        if (isDuplicate && write.Deduplicate)
        {
            return null;
        }

        // The caller's check reads the result as written, before x-encryption hashes it — the plaintext the preview read.
        if (write.Verify?.Invoke(plan.Content.JsonElement) is { IsSuccess: false } refused)
            throw new InstanceDataPatchRefusedException(refused.Error);

        await ValidateAgainstSchemaAsync(schema, content);

        var stored = Seal(instance.Id, content, encryption);

        // A strategy append always sits at or above the head → it takes the latest flag.
        // VersionNo is line-scoped: the next ordinal WITHIN the target Version string.
        var row = new InstanceData(Guid.NewGuid(), instance.Id, plan.Version, stored, dataHash, isLatest: true)
        {
            // A new semantic-version line always starts at one. A same-version append continues
            // the head's line, whose MAX(VersionNo) the head read already carried (LineMax) —
            // no second query under the lock.
            VersionNo = head is null || !string.Equals(plan.Version, head.Version, StringComparison.Ordinal)
                ? 1
                : head.LineMax + 1
        };

        await PersistAsync(context, instance, row, demoteStaleLatest: head is not null, touchInstance, cancellationToken);
        return row;
    }

    // ── JSON Patch (vnext#1233) ─────────────────────────────────────────────

    private static readonly System.Text.Json.JsonElement EmptyObject =
        System.Text.Json.JsonDocument.Parse("{}").RootElement.Clone();

    /// <inheritdoc />
    public async Task<InstanceData?> AppendPatchAsync(
        Instance instance,
        InstanceDataPatch patch,
        VersionStrategy? versionStrategy,
        Definitions.Workflow? workflow,
        bool touchInstance,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(patch);

        // history: none admits no updateData (WorkflowValidator), the one transition that takes a patch. Its buffer can
        // only fold merges, so a patch is refused rather than turned into one.
        if (instance.DataBuffer is not null)
        {
            throw new InstanceDataPatchRefusedException(Error.Validation(
                WorkflowErrorCodes.JsonPatchInvalid,
                "A JSON Patch document cannot be applied to an instance whose data is buffered (history: none).",
                "body"));
        }

        // No x-storage offload: the field-security guard refuses every operation related to an x-storage path, so a
        // patch carries no file content to swap.
        var schema = await LoadSchemaAsync(workflow, cancellationToken);

        using var gate = await InstanceWriteGate.AcquireAsync(instance.Id, cancellationToken);
        var context = await dbContextProvider.GetDbContextAsync(cancellationToken);

        return await RunLockedAsync(
            context,
            instance.Id,
            head => AppendPatchLockedAsync(context, instance, head, patch, versionStrategy, schema, touchInstance, cancellationToken),
            cancellationToken,
            savepointWhenAmbient: true);
    }

    private async Task<InstanceData?> AppendPatchLockedAsync(
        WorkflowDbContext context,
        Instance instance,
        InstanceDataHeadRow? head,
        InstanceDataPatch patch,
        VersionStrategy? versionStrategy,
        SchemaLoad schemaLoad,
        bool touchInstance,
        CancellationToken cancellationToken)
    {
        var schema = ResolveSchema(schemaLoad, head);
        var numberPolicy = NumberPolicy();

        // The head in the key form a patch addresses — the form any merge writes it in — with its tokens and digests as
        // stored: the patch sees the document's shape, never a plaintext it would have to protect again.
        var canonicalHead = head is null
            ? null
            : new InstanceDataHeadRow
            {
                Id = head.Id,
                Version = head.Version,
                DataHash = head.DataHash,
                Data = Canonical(new JsonData(head.Data).JsonElement, numberPolicy).Json,
                LineMax = head.LineMax
            };
        var stored = canonicalHead is null ? null : new JsonData(canonicalHead.Data);

        var applied = ApplyPatch(stored, patch.Document);
        if (!applied.IsSuccess)
            throw new InstanceDataPatchRefusedException(WorkflowErrors.JsonPatchRefused(applied.Error!));

        var patched = applied.Value!;
        RefuseIntroducedReservedValue(instance.Id, patched, stored);
        patched = StripComputedFields(schema, patched);

        // Opens the head and turns every echoed token back into its plaintext, so the result is the engine's view: the
        // tail hashes, validates and seals it exactly as it does a merged document.
        var (encryption, _, sanitized) =
            await PrepareEncryptionAsync(context, instance.Id, schema, canonicalHead, patched, cancellationToken);

        var plan = PlanPatch(head, sanitized, versionStrategy, numberPolicy);
        return await WritePlannedAsync(
            context, instance, head, schema, plan, encryption,
            new PlannedWrite(Deduplicate: !patch.NeverDeduplicate, patch.VerifyResult), touchInstance, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Result> PreviewPatchAsync(
        Instance instance,
        InstanceDataPatch patch,
        Definitions.Workflow workflow,
        string? culture = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(patch);

        // What the operations do to the data does not depend on anything that can be unavailable: a conflict is answered
        // here, before the request is accepted.
        var numberPolicy = NumberPolicy();
        var stored = instance.LatestData is { } latest ? Canonical(latest.Data.JsonElement, numberPolicy) : null;

        var applied = ApplyPatch(stored, patch.Document);
        if (!applied.IsSuccess)
            return Result.Fail(WorkflowErrors.JsonPatchRefused(applied.Error!));

        var patched = applied.Value!;
        if (EncryptedValueFormat.MayContainReserved(patched.Json)
            && EncryptedValueFormat.FindIntroducedToken(patched.JsonElement, stored?.JsonElement) is { } path)
        {
            return Result.Fail(WorkflowErrors.EncryptedValueReserved(path));
        }

        try
        {
            return await PreviewPatchedAsync(instance, patch, patched, workflow, culture, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The rest is an early refusal, never the authority: what it cannot evaluate here (a token it cannot open, a
            // schema that does not build, a cache failure) is decided by the apply, under the row lock.
            logger.IntakeMasterSchemaPreviewSkipped(ex, instance.Id, workflow.Schema?.Key);
            return Result.Ok();
        }
    }

    /// <summary>The caller's check and the master schema over a patched document, as far as they can run without the lock.</summary>
    private async Task<Result> PreviewPatchedAsync(
        Instance instance,
        InstanceDataPatch patch,
        JsonData patched,
        Definitions.Workflow workflow,
        string? culture,
        CancellationToken cancellationToken)
    {
        var schema = (await LoadSchemaAsync(workflow, cancellationToken)).Schema;
        var content = StripComputedFields(schema, patched);

        // The caller's check reads plaintext, as at the apply: stored tokens are opened (a read, like any GET).
        var view = content;
        if (protector is not null && EncryptedValueFormat.MayContainToken(content.Json))
        {
            var context = await dbContextProvider.GetDbContextAsync(cancellationToken);
            view = (await protector.UnprotectAsync(context.CurrentSchemaName, instance.Id, content, cancellationToken)).Plain;
        }

        if (patch.VerifyResult?.Invoke(view.JsonElement) is { IsSuccess: false } refused)
            return refused;

        // The master schema as the merge preview runs it: not over protected values, which the apply hashes and seals
        // with the instance secret first.
        if (!executionOptions.Value.InstanceDataWrite.IntakeMasterSchemaPreview || schema is null
            || (protector is not null && GetProtectedPaths(schema).Any)
            || EncryptedValueFormat.MayContainReserved(content.Json))
        {
            return Result.Ok();
        }

        using var activity = PipelineStepActivityHelper.StartOperationActivity("Schema.ValidateMaster");
        var plan = PlanPatch(head: null, content, versionStrategy: null, NumberPolicy());
        var result = jsonSchemaValidator.Validate(
            schema.Schema,
            plan.Content.JsonElement,
            new SchemaValidationOptions(Culture: culture, IncludeVocabularyDetails: true));
        if (!result.IsSuccess)
            activity?.SetStatus(ActivityStatusCode.Error, result.Error.Message);

        return result;
    }

    /// <summary>
    /// A reserved-prefix value in the patched document must be an echo of a value stored under the same rule key, at most
    /// as many times as it is stored there — the request rule (<see cref="EncryptedValueFormat.FindIntroducedToken"/>).
    /// Checked under the lock on the head it reads, because a patch carries the stored values it does not touch.
    /// </summary>
    private void RefuseIntroducedReservedValue(Guid instanceId, JsonData patched, JsonData? stored)
    {
        if (!EncryptedValueFormat.MayContainReserved(patched.Json)
            || EncryptedValueFormat.FindIntroducedToken(patched.JsonElement, stored?.JsonElement) is not { } path)
        {
            return;
        }

        logger.EncryptedValueRejectedOnWrite(instanceId, path);
        throw new EncryptedValueReservedException(path);
    }

    /// <summary>The patch applied to <paramref name="stored"/> (an empty object when the instance has no data yet).</summary>
    private static Shared.Patching.JsonPatchResult<JsonData> ApplyPatch(JsonData? stored, Shared.Patching.JsonPatchDocument document)
    {
        System.Text.Json.Nodes.JsonNode root = stored is null
            ? new System.Text.Json.Nodes.JsonObject()
            : System.Text.Json.Nodes.JsonNode.Parse(stored.Json)!;

        var applied = Shared.Patching.JsonPatchApplier.Apply(root, document);
        return applied.IsSuccess
            ? Shared.Patching.JsonPatchResult<JsonData>.Ok(
                JsonData.FromElement(System.Text.Json.JsonSerializer.SerializeToElement(applied.Value)))
            : Shared.Patching.JsonPatchResult<JsonData>.Fail(applied.Error!);
    }

    /// <summary>
    /// The plan of a patch write: the result is the whole new document, written in the canonical form a merge writes
    /// (camelCase keys, sorted, the instance's number policy) and hashed the same way, so a patch and a merge that produce
    /// the same data produce the same row hash. The version moves as for a merge; the first row takes the default.
    /// </summary>
    internal static AppendPlan PlanPatch(
        InstanceDataHeadRow? head,
        JsonData result,
        VersionStrategy? versionStrategy,
        JsonNumberPolicy numberPolicy)
    {
        var canonical = JsonCanonicalizer.MergeAndCanonicalize(EmptyObject, result.JsonElement, numberPolicy);
        var content = JsonData.FromNormalized(canonical.NormalizedJson);
        if (head is null)
            return new AppendPlan(content, WorkflowConstants.DefaultVersion, IsDuplicate: false);

        return new AppendPlan(
            content,
            InstanceData.IncrementVersion(head.Version, versionStrategy ?? VersionStrategy.None),
            string.Equals(canonical.DataHash, head.DataHash, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary><paramref name="data"/> in the canonical form a merge writes.</summary>
    private static JsonData Canonical(System.Text.Json.JsonElement data, JsonNumberPolicy numberPolicy)
        => JsonData.FromNormalized(JsonCanonicalizer.MergeAndCanonicalize(EmptyObject, data, numberPolicy).NormalizedJson);

    private JsonNumberPolicy NumberPolicy()
        => executionOptions.Value.InstanceDataWrite.PreserveNumericPrecision
            ? JsonNumberPolicy.PreservePrecision
            : JsonNumberPolicy.Legacy;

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

        var context = await dbContextProvider.GetDbContextAsync(cancellationToken);

        var result = await RunLockedAsync<InstanceData>(context, instance.Id, async head =>
        {
            // Publish-path dedup: the same explicit version is written once, ever.
            var existing = await context.InstancesData
                .Where(d => d.InstanceId == instance.Id && d.Version == version)
                .OrderByDescending(d => d.VersionNo)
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

            var row = new InstanceData(id, instance.Id, version, stored, dataHash, takesLatest)
            {
                // The head read carries its own line's maximum; any other line is read here (publish
                // path, rare — an explicit version is usually a new line).
                VersionNo = head is not null && string.Equals(version, head.Version, StringComparison.Ordinal)
                    ? head.LineMax + 1
                    : await ReadLineMaxAsync(context, instance.Id, version, cancellationToken) + 1
            };

            await PersistAsync(
                context, instance, row, demoteStaleLatest: takesLatest && head is not null, touchInstance: false, cancellationToken);
            return row;
        }, cancellationToken);

        return result!;
    }

    /// <summary>
    /// Computes a strategy append's identity from the authoritative head: the full merged
    /// content, the no-change dedup verdict (hash of the MERGED result against the head's hash —
    /// a delta-only duplicate never matches raw), and the semantic version. Pure so the contract
    /// is unit-testable; <see cref="AppendAsync"/> calls it under the row lock and then assigns
    /// the line-scoped VersionNo from the target version line's current maximum.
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
        Guid instanceId,
        Func<InstanceDataHeadRow?, Task<T?>> body,
        CancellationToken cancellationToken,
        bool savepointWhenAmbient = false) where T : class
    {
        var gate = ContextGates.GetValue(context, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!savepointWhenAmbient || context.Database.CurrentTransaction is not { SupportsSavepoints: true } ambient)
                return await RunLockedCoreAsync(context, instanceId, body, cancellationToken);

            return await RunInSavepointAsync(ambient, () => RunLockedCoreAsync(context, instanceId, body, cancellationToken), cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> inside a savepoint of the caller's transaction, for a write whose refusal must leave
    /// nothing behind (a JSON Patch, vnext#1233): on any exception the savepoint is rolled back — the row lock, a secret
    /// created for the write and the aborted-transaction state with it — and the caller's transaction stays usable.
    /// Outside an ambient transaction the funnel owns its transaction, and a refusal rolls all of it back instead.
    /// </summary>
    private static async Task<T?> RunInSavepointAsync<T>(
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction ambient,
        Func<Task<T?>> work,
        CancellationToken cancellationToken) where T : class
    {
        var savepoint = $"vnext_patch_{Guid.NewGuid():N}";
        await ambient.CreateSavepointAsync(savepoint, cancellationToken);
        try
        {
            var result = await work();
            await ambient.ReleaseSavepointAsync(savepoint, cancellationToken);
            return result;
        }
        catch (Exception)
        {
            // CancellationToken.None: the rollback must run even when the write failed because the caller cancelled.
            await ambient.RollbackToSavepointAsync(savepoint, CancellationToken.None);
            throw;
        }
    }

    private async Task<T?> RunLockedCoreAsync<T>(
        WorkflowDbContext context,
        Guid instanceId,
        Func<InstanceDataHeadRow?, Task<T?>> body,
        CancellationToken cancellationToken) where T : class
    {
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
                var head = await LockAndReadHeadAsync(context, schema, instanceId, options, cancellationToken);

                var result = await body(head);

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
    /// PgBouncer transaction-mode safe), the parent <c>Instances</c> row lock, and the authoritative
    /// head read — semantic version, content, its hash and the head line's current MAX(VersionNo),
    /// which the merge, the no-change dedup, the version increment and the ordinal all need.
    /// <para>
    /// Pipelined through <see cref="NpgsqlBatch"/> (extended protocol): the statements still run
    /// strictly one after another on the server, so the head SELECT starts only after the
    /// <c>FOR UPDATE</c> has been granted and takes its own READ COMMITTED snapshot — exactly the
    /// ordering three separate commands gave, minus two round-trips. They are NOT merged into one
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
    /// </summary>
    private static async Task<InstanceDataHeadRow?> LockAndReadHeadAsync(
        WorkflowDbContext context,
        string schema,
        Guid instanceId,
        InstanceDataWriteOptions options,
        CancellationToken cancellationToken)
    {
        using var activity = PipelineStepActivityHelper.StartOperationActivity("Db.LockAndReadHead");
        activity?.SetTag(TelemetryConstants.TagNames.InstanceId, instanceId);

        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction?)context.Database.CurrentTransaction?.GetDbTransaction();

        await using var batch = new NpgsqlBatch(connection, transaction);
        batch.BatchCommands.Add(new NpgsqlBatchCommand($"SET LOCAL lock_timeout = '{options.LockTimeoutMs}ms'"));
        batch.BatchCommands.Add(new NpgsqlBatchCommand($"SET LOCAL statement_timeout = '{options.StatementTimeoutMs}ms'"));

        var lockCommand = new NpgsqlBatchCommand(
            $"SELECT 1 FROM \"{schema}\".\"Instances\" WHERE \"Id\" = $1 FOR UPDATE");
        lockCommand.Parameters.AddWithValue(instanceId);
        batch.BatchCommands.Add(lockCommand);

        var headCommand = new NpgsqlBatchCommand(
            $"SELECT d.\"Id\", d.\"Version\", d.\"DataHash\", d.\"Data\"::text, " +
            $"(SELECT COALESCE(MAX(m.\"VersionNo\"), 0) FROM \"{schema}\".\"InstancesData\" m " +
            $" WHERE m.\"InstanceId\" = d.\"InstanceId\" AND m.\"Version\" = d.\"Version\") " +
            $"FROM \"{schema}\".\"InstancesData\" d WHERE d.\"InstanceId\" = $1 AND d.\"IsLatest\"");
        headCommand.Parameters.AddWithValue(instanceId);
        batch.BatchCommands.Add(headCommand);

        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);

        // The head is the only result set with five columns; walking by shape rather than by
        // position keeps this independent of how the driver surfaces the row-less SET results.
        do
        {
            if (reader.FieldCount != HeadColumnCount)
                continue;

            if (!await reader.ReadAsync(cancellationToken))
                return null;

            return new InstanceDataHeadRow
            {
                Id = reader.GetGuid(0),
                Version = reader.GetString(1),
                DataHash = reader.GetString(2),
                Data = reader.GetString(3),
                LineMax = reader.GetInt64(4)
            };
        } while (await reader.NextResultAsync(cancellationToken));

        return null;
    }

    private const int HeadColumnCount = 5;

    /// <summary>
    /// Reads the target version line's current maximum VersionNo under the lock. VersionNo is
    /// line-scoped: an ordinal WITHIN one semantic Version string (1-based), not an
    /// instance-global sequence. Strategy appends whose planned version differs from the head
    /// start directly at 1; only same-version appends reach this query.
    /// </summary>
    private static async Task<long> ReadLineMaxAsync(
        WorkflowDbContext context,
        Guid instanceId,
        string version,
        CancellationToken cancellationToken)
    {
        var schema = SanitizeIdentifier(context.CurrentSchemaName ?? "public");
        // The schema is an identifier (sanitized, it cannot be a parameter); the values are parameters.
#pragma warning disable EF1003
        return await context.Database.SqlQueryRaw<long>(
                $"SELECT COALESCE(MAX(\"VersionNo\"), 0) AS \"Value\" " +
                $"FROM \"{schema}\".\"InstancesData\" WHERE \"InstanceId\" = {{0}} AND \"Version\" = {{1}}",
                instanceId, version)
            .FirstAsync(cancellationToken);
#pragma warning restore EF1003
    }

    /// <summary>
    /// Demotes the stale latest row when needed and inserts the new row DIRECTLY (never via the
    /// aggregate navigation) — the two statements pipelined in ONE round-trip, executed in order —
    /// then attaches the row to the context as already persisted and refreshes the caller's
    /// aggregate in-memory state.
    /// <para>
    /// The INSERT is written by hand rather than through <c>SaveChangesAsync</c> so it can share
    /// the round-trip with the demote; the column list is the entity's whole mapping
    /// (<c>InstancesModelCreatingExtensions</c>: no audit or concurrency columns), and the
    /// Testcontainers suite reads every row back through EF. The row is attached as
    /// <c>Unchanged</c> afterwards for the same reason <c>Add</c> + save used to leave it tracked:
    /// when the aggregate is tracked in THIS context, relationship fixup must see the row as
    /// persisted, or the next save would try to insert it again.
    /// </para>
    /// <para>
    /// With <paramref name="touchInstance"/> (updateData only, see
    /// <see cref="IInstanceDataWriteService.AppendAsync"/>) a third statement stamps
    /// <c>Instances.ModifiedAt</c> with the row's <c>EnteredAt</c>.
    /// </para>
    /// </summary>
    private async Task PersistAsync(
        WorkflowDbContext context,
        Instance instance,
        InstanceData row,
        bool demoteStaleLatest,
        bool touchInstance,
        CancellationToken cancellationToken)
    {
        var schema = SanitizeIdentifier(context.CurrentSchemaName ?? "public");

        using var activity = PipelineStepActivityHelper.StartOperationActivity("Db.InsertInstanceData");
        activity?.SetTag(TelemetryConstants.TagNames.InstanceId, row.InstanceId);

        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction?)context.Database.CurrentTransaction?.GetDbTransaction();

        await using var batch = new NpgsqlBatch(connection, transaction);

        NpgsqlBatchCommand? demote = null;
        if (demoteStaleLatest)
        {
            demote = new NpgsqlBatchCommand(
                $"UPDATE \"{schema}\".\"InstancesData\" SET \"IsLatest\" = FALSE " +
                $"WHERE \"InstanceId\" = $1 AND \"IsLatest\"");
            demote.Parameters.AddWithValue(row.InstanceId);
            batch.BatchCommands.Add(demote);
        }

        var insert = new NpgsqlBatchCommand(
            $"INSERT INTO \"{schema}\".\"InstancesData\" " +
            "(\"Id\", \"InstanceId\", \"Version\", \"VersionNo\", \"IsLatest\", \"ETag\", \"DataHash\", \"Data\", \"EnteredAt\") " +
            "VALUES ($1, $2, $3, $4, $5, $6, $7, CAST($8 AS jsonb), $9)");
        insert.Parameters.AddWithValue(row.Id);
        insert.Parameters.AddWithValue(row.InstanceId);
        insert.Parameters.AddWithValue(row.Version);
        insert.Parameters.AddWithValue(row.VersionNo);
        insert.Parameters.AddWithValue(row.IsLatest);
        insert.Parameters.AddWithValue(row.ETag);
        insert.Parameters.AddWithValue(row.DataHash);
        insert.Parameters.AddWithValue(row.Data.Json);
        insert.Parameters.AddWithValue(row.EnteredAt);
        batch.BatchCommands.Add(insert);

        // Same round-trip and same transaction as the insert, and the instance row is already held
        // FOR UPDATE by this writer (LockAndReadHeadAsync): no extra lock, no extra commit.
        if (touchInstance)
        {
            var touch = new NpgsqlBatchCommand(
                $"UPDATE \"{schema}\".\"Instances\" SET \"ModifiedAt\" = $2 WHERE \"Id\" = $1");
            touch.Parameters.AddWithValue(row.InstanceId);
            touch.Parameters.AddWithValue(row.EnteredAt);
            batch.BatchCommands.Add(touch);
        }

        await batch.ExecuteNonQueryAsync(cancellationToken);
        if (demote is { RecordsAffected: > 0 })
            logger.InstanceDataStaleLatestDemoted(row.InstanceId, row.VersionNo);

        // Persisted by hand, so tell the tracker so: Unchanged, never Added. When the aggregate is
        // tracked in THIS context, relationship fixup attaches the row to its collection from here —
        // AcceptPersistedData is Id-idempotent.
        context.InstancesData.Attach(row);
        instance.AcceptPersistedData(row);

        // AcceptPersistedData also flips the previous latest row's IsLatest in memory. When that row
        // is tracked (an aggregate loaded with its data), the tracker now sees a modification the
        // demote above has ALREADY written, and the next SaveChanges on this context would emit a
        // second, redundant `UPDATE InstancesData SET IsLatest = false WHERE Id = …` — one more
        // autocommit per hop (measured: once per start). Tell the tracker the column is in sync.
        if (demoteStaleLatest)
            AcknowledgeDemotedRows(context, row);

        if (touchInstance)
            AcknowledgeModifiedAt(context, instance, row.EnteredAt);
    }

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

    /// <summary>
    /// MAX(VersionNo) of the head's own version line, read in the same statement as the head. A
    /// same-version append continues at <c>LineMax + 1</c> without a second query under the lock.
    /// </summary>
    public long LineMax { get; set; }
}

/// <summary>
/// The identity of a strategy append computed from the authoritative head: merged content,
/// dedup verdict, and the semantic version the new row will carry. The line-scoped VersionNo
/// is assigned separately, from the target version line's current maximum.
/// </summary>
internal readonly record struct AppendPlan(
    JsonData Content,
    string Version,
    bool IsDuplicate);
