using BBT.Workflow.Execution.Pipeline;

namespace BBT.Workflow.BackgroundJobs.Options;

public sealed class WorkflowExecutionOptions
{
    public const string SectionName = "WorkflowExecution";

    public int TransitionJobTimeoutSeconds { get; set; } = 300;

    public TransitionJobFailurePolicyOptions FailurePolicy { get; set; } = new();

    /// <summary>
    /// Legacy configuration retained for binding compatibility; ignored by execution.
    /// Automatic continuations always run in-process and are awaited by the caller or entry job.
    /// </summary>
    public bool TransitionPerJob { get; set; }

    /// <summary>
    /// Governs how async entry requests enqueue their initial transition job.
    /// <para>
    /// ON (default): enqueue the Dapr job DIRECTLY (no outbox/inbox poll hop) for lower latency;
    /// if the direct Dapr enqueue fails, fall back to publishing a <c>TransitionContinuationRequested</c>
    /// event through the transactional outbox so durability is preserved.
    /// </para>
    /// <para>
    /// OFF: always publish the continuation via the transactional outbox (legacy behavior) — fully
    /// transactional at the cost of the outbox/inbox poll hop.
    /// </para>
    /// The durable <c>InstanceJob</c> intent is inserted in the ambient transition UoW in both modes.
    /// </summary>
    public bool DirectEnqueueContinuations { get; set; } = true;

    /// <summary>
    /// When enabled, aggregate instance loads include only the IsLatest data row instead of the
    /// full version history — the full-merge model makes the latest row self-sufficient for
    /// pipeline merges, script context and polling, turning O(history) IO per load into O(1).
    /// History-dependent operations must use the repository full-history APIs; the aggregate
    /// fails fast otherwise. Default: false (canary rollout — enable per environment, compare
    /// baseline metrics, then flip the default).
    /// </summary>
    public bool LatestOnlyInstanceLoading { get; set; }

    /// <summary>
    /// Lease duration in seconds for the auxiliary transition lock scopes that are NOT the
    /// short status lock — the per-subInstance terminal locks in the SubFlow completion /
    /// fault / cancellation services and the async accept (enqueue) lock. When 0 (default),
    /// the effective lease is derived as <see cref="TransitionJobTimeoutSeconds"/> + 30.
    /// </summary>
    public int TransitionLockLeaseSeconds { get; set; }

    /// <summary>
    /// Resolves the effective auxiliary lock lease: the configured
    /// <see cref="TransitionLockLeaseSeconds"/> when positive, otherwise
    /// <see cref="TransitionJobTimeoutSeconds"/> + 30.
    /// </summary>
    public int GetEffectiveLockLeaseSeconds() =>
        TransitionLockLeaseSeconds > 0
            ? TransitionLockLeaseSeconds
            : TransitionJobTimeoutSeconds + 30;

    /// <summary>
    /// Lease duration in seconds for the short status lock guarding instance status transitions
    /// (Active→Busy reserve/takeover and Busy→Active/Faulted settlement). The critical section
    /// is a single-row check-and-set committed in a RequiresNew UoW — real hold time is
    /// milliseconds; the lease only needs to outlive transient DB latency as a crash-safety
    /// net, not an execution budget. Default: 5.
    /// </summary>
    public int StatusLockLeaseSeconds { get; set; } = 5;

    
    /// <summary>
    /// PostgreSQL timeouts for the InstanceData write funnel: every SaveChanges that inserts
    /// InstanceData rows takes a per-instance <c>FOR UPDATE</c> row lock and runs with these
    /// transaction-scoped (<c>SET LOCAL</c>) limits.
    /// </summary>
    public InstanceDataWriteOptions InstanceDataWrite { get; set; } = new();

    /// <summary>
    /// How the pipeline's bookkeeping rows (task journal, transition record) are committed. See
    /// <see cref="BookkeepingWriteOptions"/>.
    /// </summary>
    public BookkeepingWriteOptions Bookkeeping { get; set; } = new();

    /// <summary>
    /// When enabled, same-domain subflow forwarding/resume runs in-process through the canonical
    /// TransitionRunner entry (child scope, RequiresNew, reload-by-id, ambient context re-established)
    /// instead of over Dapr. Cross-domain always uses Dapr. Default: false (S9). The full in-process
    /// routing of ForwardToSubflowJob is pending compiler-in-the-loop work; the reload-by-id isolation
    /// fix in the resume/revert path is already applied.
    /// </summary>
    public bool InProcessSameDomainForwarding { get; set; }

    /// <summary>
    /// In-handler retry policy for transient instance-lock conflicts inside transition jobs.
    /// The Dapr job can fire while a competing holder (e.g. the enqueue accept lock or a
    /// finishing chain) still holds the instance execution lock for a few milliseconds;
    /// a short bounded retry absorbs that instead of losing the transition.
    /// </summary>
    public LockConflictRetryOptions LockConflictRetry { get; set; } = new();

    /// <summary>
    /// Bounded wait applied when acquiring the per-subInstance terminal lock in the SubFlow
    /// completion / fault / cancellation services.
    /// <para>
    /// Terminal sub-item signals are delivered at least twice by design (DurablePostCommit hook
    /// plus the Inbox worker). A duplicate that arrives while the original is still inside its
    /// transaction cannot see the pending write, so it must wait the short critical section out
    /// rather than fail fast into a full broker re-delivery cycle.
    /// </para>
    /// <para>
    /// The backoff is linear in the base delay (<c>base * attempt + jitter(0..base)</c>), so the
    /// base decides what the FIRST retry costs. It was 4 × 120 ms: the backup that lands while the
    /// relay still holds the lock slept 120–240 ms before its first retry, for a critical section
    /// of a few tens of milliseconds, and then did nothing (digital-investment, 2026-11-02: 2 of 11
    /// sequential starts, 154 and 169 ms each). 10 × 20 ms keeps the same ~1 s budget with a
    /// 20–40 ms first retry; the services also re-probe the correlation between attempts
    /// (<c>LockAcquireWait.KeepWaiting</c>) and stop waiting as soon as the holder has committed.
    /// </para>
    /// <para>
    /// 20 × 5 ms since the subflow transition cost work (morph-idm report, 2026-11-27): the holder
    /// the RELAY delivery meets is usually not its backup but the child's creation-time
    /// <c>sub:state-changed</c> (<c>SubflowStateService</c>, same per-sub-item key), which holds the
    /// lock for one short transaction (4 ms p50 locally). The relay sits on the client's synchronous
    /// request, so the 20–40 ms first retry was paid there in full: on subflow-cost-lab every waiting
    /// relay waited on that holder, 24.8 ms p50 / 45 ms max with the 20 ms base, 9.5–10.6 ms p50 /
    /// 16–20 ms max with this one. How often the two collide is a race (18–60 % of starts across
    /// runs) that this setting does not change; removing it is a separate decision. The
    /// budget stays ~1 s (<c>5·(1+…+19)</c> + jitter); a waiter whose holder really is the other
    /// delivery still abandons through the re-probe, now after a few more short sleeps.
    /// </para>
    /// </summary>
    public LockConflictRetryOptions SubItemTerminalLockRetry { get; set; } = new()
    {
        MaxAttempts = 20,
        BaseDelayMilliseconds = 5
    };

    /// <summary>
    /// Bounded wait applied when <c>SubflowStateService</c> acquires the same per-subInstance lock
    /// to apply a child's <c>sub:state-changed</c> to its parent.
    /// <para>
    /// Separate from <see cref="SubItemTerminalLockRetry"/>: the holder on this channel is almost
    /// always the other delivery of the same event (post-commit relay vs. its Inbox backup), holding
    /// the lock for a few milliseconds, and the relay leg sits on a client's synchronous request —
    /// so the first retry has to be in the 10–20 ms range. Measured on subflow-depth-lab while the
    /// terminal base was still 120 ms: 23 of 883 acquisitions waited, max 241 ms — one retry at the
    /// top of the jitter. Budget ~0.6 s here vs ~1 s for the terminal wait.
    /// </para>
    /// </summary>
    public LockConflictRetryOptions SubItemStateLockRetry { get; set; } = new()
    {
        MaxAttempts = 10,
        BaseDelayMilliseconds = 10
    };
}

public sealed class TransitionJobFailurePolicyOptions
{
    public int MaxRetries { get; set; } = 5;
    public int IntervalSeconds { get; set; } = 30;
}

/// <summary>
/// Commit policy of the pipeline's bookkeeping writes — the task journal row
/// (<c>InstanceTasks</c>) and the transition record (<c>InstanceTransitions</c> insert and
/// completion). Section <c>WorkflowExecution:Bookkeeping</c>.
/// <para>
/// The hop's unit of work is not transactional, so every one of these writes is its own
/// autocommit transaction and pays a WAL fsync. Measured on digital-investment under 14 starts/s:
/// 48 writes per start, write commands 3–3.5× slower than reads (4.4 ms vs 1.3 ms), 79 % of the
/// request's database time. Instance state, data and outbox rows are never affected by this policy.
/// </para>
/// </summary>
public sealed class BookkeepingWriteOptions
{
    /// <summary>
    /// <c>true</c> wraps each bookkeeping write in a transaction that commits with
    /// <c>synchronous_commit = off</c> (PostgreSQL asynchronous commit): the row is visible at
    /// once but its WAL is flushed by the WAL writer (<c>wal_writer_delay</c>, 200 ms default) or by
    /// the next synchronous commit on the connection, so a database crash can lose the last few
    /// hundred milliseconds of journal / transition-record rows — never instance state or data.
    /// Retry re-executes a task whose journal row is missing; its data append then dedups.
    /// <para>
    /// Cost model: the wrapper is BEGIN + SET LOCAL + write + COMMIT (four round-trips) with no
    /// fsync, against one round-trip plus an fsync. It pays off when the fsync latency exceeds
    /// roughly three network round-trips — true on local disks and most SANs, not on a database
    /// behind a high-latency link. Default off; measure before enabling in an environment.
    /// </para>
    /// </summary>
    public bool AsynchronousCommit { get; set; }
}

/// <summary>
/// Timeouts for the InstanceData write funnel (<c>WorkflowDbContext</c> SaveChanges path).
/// Both are applied with <c>SET LOCAL</c>, i.e. scoped to the writing transaction —
/// PgBouncer-transaction-mode safe. <c>StatementTimeoutMs</c> applies to every statement for
/// the remainder of that transaction (single-statement cap, not a whole-transaction budget).
/// </summary>
public sealed class InstanceDataWriteOptions
{
    /// <summary>
    /// Maximum time a writer waits on the per-instance <c>FOR UPDATE</c> row lock before the
    /// write fails with <c>Instance:100035</c> (409). Default: 5000ms (POC parity).
    /// </summary>
    public int LockTimeoutMs { get; set; } = 5000;

    /// <summary>
    /// Maximum runtime for any single statement in the writing transaction; exceeding it
    /// cancels the statement and fails the write with <c>Instance:100036</c> (503).
    /// Default: 10000ms (POC parity).
    /// </summary>
    public int StatementTimeoutMs { get; set; } = 10000;

    /// <summary>
    /// Kill-switch: true ⇒ append uses the old multi-pass path (<c>JsonData.Merge</c> →
    /// <c>NormalizedJson</c> → <c>ComputeDataHash</c>). The new default path merges, canonicalizes,
    /// and hashes in a single <c>Utf8JsonWriter</c> pass via <c>JsonCanonicalizer</c>, byte-parity
    /// proven against the old path. Flip to true as a rollback safety net if the single-pass path
    /// ever misbehaves in production. Default: false. Removal is a future version's work.
    /// </summary>
    public bool LegacyAppendPipeline { get; set; }

    /// <summary>
    /// Opt-in: true ⇒ append canonicalizes numbers losslessly (integers that fit <c>int64</c>
    /// round-trip exactly; decimals that fit <c>decimal</c> are written in plain, trailing-zero-free
    /// form). Default (false) preserves historical behavior across three affected classes:
    /// precision loss beyond <c>int32</c>/15-16 significant digits, exponent notation for small
    /// magnitudes (e.g. <c>0.00001</c> stays exponential instead of the plain form), and fractional
    /// negative zero (<c>-0.0</c> stays <c>-0.0</c> instead of normalizing to <c>0</c>). Values
    /// beyond <c>decimal</c>'s ~28-29 significant digits still fall back to <c>double</c> and are
    /// still rounded under either setting — this flag narrows, but does not eliminate, that case.
    /// Runtime cost is nil — the merge runs through
    /// <see cref="BBT.Workflow.Shared.Merging.JsonCanonicalizer"/> either way and only the
    /// number-formatting policy handed to it changes. What flipping this DOES cost is a one-time
    /// content-hash change, per instance, on that instance's next append: an instance holding a
    /// value in any of the three classes above hashes differently than it did, which yields one
    /// extra version row and one phantom diff in Monitor for it. No data is lost and no stored row
    /// is rewritten; turning the flag back off restores the previous hashes. Default: false.
    /// <para>
    /// <see cref="LegacyAppendPipeline"/> true ⇒ this flag is IGNORED: the kill-switch path
    /// restores historical behavior verbatim and is deliberately untouched by it.
    /// </para>
    /// </summary>
    public bool PreserveNumericPrecision { get; set; }

    /// <summary>
    /// Kill-switch for the master-schema preview at transition intake (vnext#1255): true ⇒ a manual
    /// request's body is merged onto the latest data in memory and the result validated against the
    /// flow's master schema BEFORE admission, so a body the write funnel would refuse answers
    /// <c>400</c> with <c>validationErrors</c> and the instance is untouched. false ⇒ only the write
    /// funnel validates, inside the pipeline, where the same failure faults the instance. The funnel's
    /// own validation runs under either setting. Default: true.
    /// </summary>
    public bool IntakeMasterSchemaPreview { get; set; } = true;

    /// <summary>
    /// Kill-switch for JSON Patch input (vnext#1233): true ⇒ an <c>updateData</c> transition declared
    /// <c>inputFormat: { type: json-patch }</c> takes an RFC 6902 document. false ⇒ such a request is refused with
    /// <c>Instance:100063</c> (400); it is never read as a merge body instead. Default: true.
    /// </summary>
    public bool JsonPatchInput { get; set; } = true;

    /// <summary>
    /// Most operations one JSON Patch document may carry (vnext#1233); more is refused with <c>Instance:100059</c> (400)
    /// before any is read. Clamped to 1–1000. Default: 100.
    /// </summary>
    public int JsonPatchMaxOperations { get; set; } = 100;
}

/// <summary>
/// Bounded retry settings for lock contention.
/// <para>
/// Used by <c>TransitionJobHandler</c> for instance-lock conflicts (exponential backoff; worst
/// case with its defaults: 100 + 200 + 400 + 800 = 1.5s across 5 attempts), and by the SubFlow
/// terminal services for the per-subInstance lock (linear backoff plus jitter; worst case with
/// its defaults: 5 + 10 + … + 95 ms plus jitter across 20 attempts, about 1 s).
/// </para>
/// </summary>
public sealed class LockConflictRetryOptions
{
    /// <summary>Maximum pipeline execution attempts (first try included). Default: 5.</summary>
    public int MaxAttempts { get; set; } = 5;

    /// <summary>Base delay before the first retry; doubles per attempt. Default: 100ms.</summary>
    public int BaseDelayMilliseconds { get; set; } = 100;
}

/// <summary>
/// Conversions from configured retry settings to the lock-acquisition contract.
/// </summary>
public static class LockConflictRetryOptionsExtensions
{
    /// <summary>
    /// Projects the configured retry settings onto a <see cref="LockAcquireWait"/>, clamping
    /// misconfigured values so a bad setting can never produce a negative delay or zero attempts.
    /// </summary>
    public static LockAcquireWait ToLockAcquireWait(this LockConflictRetryOptions options)
        => new(
            Math.Max(1, options.MaxAttempts),
            TimeSpan.FromMilliseconds(Math.Max(0, options.BaseDelayMilliseconds)));
}
