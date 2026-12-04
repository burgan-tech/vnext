using BBT.Aether.Results;

namespace BBT.Workflow.Instances;

/// <summary>
/// The ONLY way an <see cref="InstanceData"/> version is written (architecture decision: no
/// aggregate-side data mutation). Two paths:
/// <list type="bullet">
/// <item><description><b>Transition hop</b> (<see cref="Instance.IsDataBuffered"/>): an append merges into the hop's
/// in-memory <see cref="InstanceDataBuffer"/>; the hop's flush writes the accumulated delta as ONE version
/// (<see cref="WriteBufferAsync"/> inside the flush transaction, <see cref="AcceptBufferWriteAsync"/> after its
/// commit).</description></item>
/// <item><description><b>Short funnel</b> (updateData, SubFlow output mapping, publish, instance creation): the append
/// is persisted IMMEDIATELY.</description></item>
/// </list>
/// Either way the row's whole identity is computed UNDER the per-instance database row lock from the authoritative
/// head: <see cref="InstanceData.Sequence"/> = the instance's highest sequence + 1, <see cref="InstanceData.Version"/> = head version + strategy,
/// and the no-change dedup hash from the merged content.
/// </summary>
/// <remarks>
/// Per write, inside the ambient transaction when one is open (otherwise inside a local one):
/// the parent Instances row is locked (<c>FOR UPDATE</c>), the head row (version identity +
/// content hash + content) is read under the lock, the delta is merged onto the head content,
/// identical content is deduplicated (no row), the new row is inserted directly and the given
/// aggregate's in-memory latest snapshot is refreshed. Lock/statement timeouts surface as
/// <c>Instance:100035</c> (409) / <c>Instance:100036</c> (503). The partial unique indexes on
/// <c>InstancesData</c> remain the database-level backstop.
/// </remarks>
public interface IInstanceDataWriteService
{
    /// <summary>
    /// Appends a strategy-versioned data delta: merges it onto the head content read under the
    /// row lock, skips the write entirely when the merged content is byte-identical to the head
    /// (returns <c>null</c>), otherwise computes the version from the head + strategy
    /// (<see cref="VersionStrategy.None"/> keeps the head's version string; a missing strategy
    /// means None) and persists the row immediately. The <paramref name="instance"/> aggregate
    /// (live or snapshot) has its in-memory latest refreshed with the persisted row.
    /// <para>
    /// A buffered aggregate (a transition hop) is not written: the delta merges onto the buffer's in-memory head with
    /// the same rules and validation, becomes the pending latest that later tasks and rules read, and returns the
    /// pending (not persisted) row; the hop's flush writes it (<see cref="WriteBufferAsync"/>).
    /// </para>
    /// </summary>
    /// <param name="instance">The aggregate whose data line is appended; also refreshed in memory.</param>
    /// <param name="delta">The data delta produced by the caller (payload mapping, task output…).</param>
    /// <param name="versionStrategy">Semantic version strategy; null behaves as None.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="workflow">
    /// The instance's workflow definition, supplied by the caller so the merged content can be
    /// validated against the flow's master schema. Callers that have no definition in hand (the
    /// publish path, system writes) pass <c>null</c> and the validation is skipped — the same
    /// outcome those paths already had when the definition was read from an ambient scope.
    /// </param>
    /// <param name="touchInstance">
    /// <c>true</c> when this append IS the instance's modification: a data row written by
    /// <c>updateData</c> (its request body or one of its tasks' output), the one transition whose outcome
    /// writes nothing to the instance row. The row's <c>EnteredAt</c> is then stamped as
    /// <c>Instances.ModifiedAt</c> in the same batch and transaction as the insert, and a tracked
    /// aggregate is left in sync. <c>false</c> (default) for an append made inside any other
    /// transition: its own outcome stamps the instance once, so a per-append stamp would only add row
    /// versions to the hottest table. A duplicate payload writes no row and stamps nothing.
    /// </param>
    /// <returns>The persisted row, or <c>null</c> when the merge produced no content change.</returns>
    Task<InstanceData?> AppendAsync(
        Instance instance,
        JsonData delta,
        VersionStrategy? versionStrategy,
        CancellationToken cancellationToken = default,
        Definitions.Workflow? workflow = null,
        bool touchInstance = false);

    /// <summary>
    /// Writes the initial data version of an instance the CURRENT transaction has just inserted (instance creation).
    /// The same row as <see cref="AppendAsync"/> would write — same merge, dedup, validation, x-encryption and
    /// x-storage handling, same head columns — without the row-lock prologue: the instance row is not committed, so
    /// no other writer can see it, and it has no head. The transaction-scoped timeouts and the INSERT go in ONE round
    /// trip.
    /// <para>
    /// When no transaction is open or the aggregate already holds a data row, the append is not a creation and takes
    /// the locked path of <see cref="AppendAsync"/> instead.
    /// </para>
    /// </summary>
    /// <param name="instance">The just-inserted aggregate; refreshed in memory with the persisted row.</param>
    /// <param name="delta">The mapped start payload.</param>
    /// <param name="versionStrategy">The start transition's version strategy; null behaves as None.</param>
    /// <param name="workflow">The instance's workflow definition (master-schema validation).</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <returns>The persisted row, or <c>null</c> when the payload produced no content.</returns>
    Task<InstanceData?> AppendCreatedAsync(
        Instance instance,
        JsonData delta,
        VersionStrategy? versionStrategy,
        Definitions.Workflow? workflow,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Appends a row with an EXPLICIT, caller-authored version (the definition publish path):
    /// no merge — the payload is stored as authored. Under the same row lock, an existing row
    /// with the same version short-circuits (returns it, no write); otherwise the head
    /// comparison decides whether the new row takes the latest flag (an older-line version
    /// never steals it). The aggregate's in-memory state is refreshed with the persisted row.
    /// </summary>
    /// <param name="instance">The aggregate whose data line is appended; also refreshed in memory.</param>
    /// <param name="id">The id for the new row.</param>
    /// <param name="version">The explicit semantic version to store.</param>
    /// <param name="data">The payload, stored as authored (no merge).</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="workflow">
    /// The instance's workflow definition for master-schema validation; <c>null</c> skips it.
    /// See <see cref="AppendAsync"/>.
    /// </param>
    /// <returns>The persisted row, or the pre-existing row when the version already exists.</returns>
    Task<InstanceData> AppendExplicitAsync(
        Instance instance,
        Guid id,
        string version,
        JsonData data,
        CancellationToken cancellationToken = default,
        Definitions.Workflow? workflow = null);

    /// <summary>
    /// Writes the buffered data of a transition hop as ONE row, inside the hop flush's open transaction: the
    /// accumulated delta is merged onto the head read under the instance row lock (encryption, hashing and validation
    /// as for <see cref="AppendAsync"/>; the version is ONE bump of the persisted head by the strongest strategy the
    /// buffer accepted — no version gaps). A head that moved since the hop loaded its base — a concurrent <c>updateData</c> or sub-item write —
    /// is detected and kept: the hop's delta lands on top of it. Neither the aggregate nor the buffer changes here;
    /// call <see cref="AcceptBufferWriteAsync"/> once the transaction committed.
    /// </summary>
    /// <param name="instance">The hop's aggregate; its <see cref="Instance.DataBuffer"/> is written.</param>
    /// <param name="workflow">The instance's workflow definition, naming the master schema.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <param name="release">
    /// The resting hop's guarded Busy → Active release, sent as the first statement of the lock prologue's round trip
    /// (before its timeouts, so the CAS waits for the row exactly as it would on its own) and completed with its
    /// outcome; the caller takes its in-memory consequences (<see cref="IInstanceRepository.AcceptBusyReleaseAsync"/>).
    /// Null: no release.
    /// </param>
    /// <returns>The written row, or <c>null</c> when nothing was pending or the merge changed nothing.</returns>
    /// <exception cref="InvalidOperationException">No transaction is open on the flow's context.</exception>
    Task<InstanceData?> WriteBufferAsync(
        Instance instance,
        Definitions.Workflow? workflow,
        CancellationToken cancellationToken = default,
        BusyRelease? release = null);

    /// <summary>
    /// Completes a committed <see cref="WriteBufferAsync"/>: the written row becomes the aggregate's latest and the
    /// buffer is rebased onto it (an empty buffer for the next hop).
    /// </summary>
    /// <param name="instance">The hop's aggregate.</param>
    /// <param name="written">What <see cref="WriteBufferAsync"/> returned.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    Task AcceptBufferWriteAsync(
        Instance instance,
        InstanceData? written,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Side-effect-free preview of <see cref="AppendAsync"/> (vnext#1255): merges
    /// <paramref name="delta"/> onto the aggregate's in-memory latest data with the append's own
    /// rules and validates the result against the flow's master schema. Nothing is locked, written
    /// or changed on <paramref name="instance"/>. Used at transition intake so a request body the
    /// append would refuse is answered as a validation failure before admission.
    /// </summary>
    /// <remarks>
    /// An early refusal only, never the authority: the head is the caller's loaded snapshot, not the
    /// one read under the row lock, and <see cref="AppendAsync"/> validates again. Whenever the preview
    /// cannot reproduce what the append would validate it accepts and leaves the verdict to the append:
    /// no master schema or one that failed to load, a schema with <c>x-encryption</c> paths or data
    /// already carrying protected values, a delta carrying a file node (<c>x-storage</c> is swapped
    /// after validation), a non-object delta, or a merge that changes nothing (the append writes and
    /// validates nothing then). An unexpected failure of the preview itself is accepted the same way
    /// and logged (<c>IntakeMasterSchemaPreviewSkipped</c>); only cancellation propagates.
    /// </remarks>
    /// <param name="instance">The aggregate whose latest data is the merge base; not modified.</param>
    /// <param name="delta">The data the append would receive.</param>
    /// <param name="workflow">The instance's workflow definition, naming the master schema.</param>
    /// <param name="culture">Culture for the validation messages; <c>null</c> uses the default.</param>
    /// <param name="cancellationToken">Token to monitor for cancellation requests.</param>
    /// <returns>Success, or the master-schema validation failure with its validation errors.</returns>
    Task<Result> PreviewAppendAsync(
        Instance instance,
        JsonData delta,
        Definitions.Workflow workflow,
        string? culture = null,
        CancellationToken cancellationToken = default);
}
