using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using BBT.Aether.DistributedCache;
using BBT.Aether.Users;
using BBT.Workflow.Caching;
using BBT.Workflow.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BBT.Workflow.Instances.Caching;

/// <summary>
/// Distributed-cache implementation of <see cref="IStateFunctionCache"/> backed by
/// <see cref="IDistributedCacheService"/>. Entries expire after the configured TTL
/// (default 60s — the client long-poll timeout); state/status freshness within the TTL
/// is guaranteed by the caller's fingerprint-ETag validation, not by this store.
/// All cache failures degrade to a miss — a broken cache must never fail a poll request.
/// </summary>
public sealed class StateFunctionCache(
    IDistributedCacheService cache,
    ICurrentUser currentUser,
    IOptions<StateFunctionCacheOptions> options,
    ILogger<StateFunctionCache> logger) : IStateFunctionCache
{
    private const string ComponentType = "state-fn";

    /// <summary>
    /// Response-shape version of the state function body. The ETag material below is derived from the
    /// instance fingerprint and the caller scope only — it does not cover the response body's shape.
    /// So whenever a runtime change alters what the body contains for an unchanged instance (for
    /// example v2, which started listing the workflow-level <c>updateData</c> and <c>exit</c>
    /// transitions; v3, which added the workflow's <c>functions</c> discovery links; v4, which
    /// replaced that inline list with a <c>hasFunctions</c> flag plus a link to the <c>catalog</c>
    /// function; or v6, which started listing the runtime-armed scheduled transitions inside
    /// <c>transitions</c> as <c>kind: "scheduled"</c> entries carrying <c>executeAtUtc</c>), this constant
    /// must be bumped: it invalidates every previously issued ETag and every cached body, and without
    /// it a client long-polling an instance whose state never changes would keep receiving
    /// <c>304 Not Modified</c> and never observe the new shape.
    /// </summary>
    /// <remarks>
    /// Note the asymmetry this constant exists to cover: <c>functions.hasFunctions</c> is deliberately
    /// absent from the ETag material, because it is a property of the flow version — which
    /// <see cref="InstanceStateFingerprint.FlowVersion"/> already covers — and so cannot change while an
    /// instance is parked. What needed invalidating was the shape change, once, not the value.
    /// </remarks>
    /// <remarks>
    /// History: v7 gave the scheduled entries the uniform <c>href</c>/<c>view</c>/<c>schema</c> link
    /// objects (capability flags hardcoded false) and, being a key segment, also retired entries
    /// written before caller roles became provider-resolved. v8 added the always-present
    /// <c>incident</c> block (<c>hasActiveIncident</c>, an embedded <c>active</c> summary,
    /// <c>historyHref</c>) together with <see cref="InstanceStateFingerprint.HasActiveIncident"/> in
    /// the ETag material. v9 replaced that block's content with links —
    /// <c>{ hasActiveIncident, active: { href }, history: { href } }</c>, <c>active</c> omitted when
    /// no incident is open — which also closed the resolve-A-then-raise-B staleness hole the embedded
    /// summary had: the body now carries only the flag, and the flag is fingerprint material.
    /// v10 added the <c>timeout</c> block — <c>{ key, target, executeAtUtc }</c>, omitted entirely
    /// when no workflow deadline is armed or once the instance's own status is terminal. It needs no
    /// fingerprint member: the instant is fixed when the scheduler is armed and never moves, and the
    /// block's presence is governed by the instance status, which the fingerprint already covers —
    /// so unlike the scheduled entries beside it, this block carries no issue-#864 staleness gap.
    /// v11 narrowed when the <c>interaction</c> block appears: it is now emitted only while an
    /// acknowledgement is actually outstanding (<c>Instance.IsAwaitingLongPollAck</c>), not whenever
    /// the state's definition declares a long poll. The fields are unchanged — what changed is the
    /// presence condition, which is still a change to what the body carries for a given instance, so
    /// it takes a version. Moving <c>Status</c> was once thought to cover the token clear (both an
    /// acknowledge and the fallback job resume the pipeline), but the resume commits the status flip
    /// before the token clear, so a poll rebuilding between the two cached the armed block under the
    /// final ETag; <see cref="InstanceStateFingerprint.IsAwaitingLongPollAck"/> is now ETag material.
    /// v12 started carrying <c>annotations</c> on the <c>kind: "scheduled"</c> entries (from the
    /// transition definition, resolved via the job's source state) and on the <c>timeout</c> block
    /// (from the effective timeout, parent override included). Both are properties of the flow
    /// version, which <see cref="InstanceStateFingerprint.FlowVersion"/> already covers, so — like
    /// <c>hasFunctions</c> — only the shape change needed invalidating, not the value.
    /// v13 restored the <c>interaction</c> block for a NON-terminating long poll
    /// (<c>terminate: false</c>). v11's outstanding-ack condition is right only for a terminating
    /// state: a non-terminating one never pauses the pipeline, so the marker is never armed and the
    /// block had vanished for it entirely. It is now emitted whenever the instance is in the declaring
    /// state and the caller passes the gate, without an ack href. Its presence follows
    /// <c>CurrentState</c>, already a fingerprint member.
    /// v14 started carrying <c>labels</c> and a <c>target</c> object (<c>key</c>, <c>stateType</c>,
    /// <c>stateSubType</c>, <c>labels</c>, <c>subFlow</c>) on every <c>transitions[]</c> entry, plus the
    /// top-level <c>stateSubType</c> and <c>stateLabels</c> of the displayed state, and turned the
    /// <c>timeout</c> block's <c>target</c> string into the same object. All of it comes from
    /// definitions — a property of the flow version that <see cref="InstanceStateFingerprint.FlowVersion"/>
    /// already covers, or, for a subflow's state, part of the live descended body that the
    /// displayed-state member of the subflow ETag variant covers — so, like v12's annotations, only the
    /// shape change needed invalidating.
    /// v15 made each <c>transitions[]</c> entry's <c>view.loadData</c> carry the value declared on
    /// the transition's view binding (#1266); before it, a transition outside an active subflow
    /// always answered <c>true</c> and a parent-added shared transition always <c>false</c>. The value
    /// comes from the flow version, so only the change in what the field means needed invalidating.
    /// v16 added <see cref="InstanceStateFingerprint.DataSequence"/> to the material: the body's
    /// <c>entityEtag</c> is the head data row's, and a data-only write left the cached body (and its
    /// stale <c>entityEtag</c>) valid behind a 304.
    /// </remarks>
    private const string ResponseShapeVersion = "v16";

    private const string KeyPrefix = $"state-fn:{ResponseShapeVersion}:";

    /// <summary>
    /// Length of the fingerprint ETag (hex chars of the SHA-256 digest — 128 bits).
    /// </summary>
    private const int EtagLength = 32;

    /// <inheritdoc />
    public bool Enabled => options.Value.Enabled;

    public TimeSpan ActiveSubflowTtl =>
        TimeSpan.FromMilliseconds(Math.Max(1, options.Value.ActiveSubflowTtlMilliseconds));

    /// <inheritdoc />
    public string BuildKey(GetInstanceStateInput input) =>
        $"{KeyPrefix}{input.Domain}:{input.Workflow}:{input.Instance}:{BuildCallerHash(input)}";

    /// <inheritdoc />
    public string ComputeEtag(GetInstanceStateInput input, InstanceStateFingerprint fingerprint) =>
        ComputeEtagCore(input, fingerprint, displayedState: null, displayedStatus: null);

    /// <inheritdoc />
    public string ComputeEtag(GetInstanceStateInput input, InstanceStateFingerprint fingerprint,
        GetInstanceStateOutput subFlowOutput) =>
        ComputeEtagCore(input, fingerprint, subFlowOutput.State, subFlowOutput.Status?.Code);

    private string ComputeEtagCore(
        GetInstanceStateInput input,
        InstanceStateFingerprint fingerprint,
        string? displayedState,
        string? displayedStatus)
    {
        // The correlation members participate because the response body carries the full correlation
        // set: a sub item starting, terminating or advancing its state changes the body without
        // touching the instance's own state or status, and must still invalidate the caller's ETag.
        // Scheduled-job changes deliberately do NOT participate (team decision, issue #864): a
        // same-state re-arm can leave the kind:"scheduled" transition entries stale behind a 304 —
        // accepted as a known gap; see the ETag doc.
        // string[] overload, not params object[]: the counts and the incident flag used to be boxed
        // on every poll. Each value is rendered with the same parameterless ToString() that
        // string.Join(object[]) called, so the material — and therefore the ETag — is byte-identical
        // (pinned by StateFunctionCacheTests.BuildKey_and_ComputeEtag_are_byte_identical_for_fixed_inputs).
        var material = string.Join('|',
        [
            ResponseShapeVersion,
            fingerprint.Id.ToString(),
            fingerprint.EffectiveState ?? string.Empty,
            fingerprint.Status.Code,
            // The client-visible status. The instance's own Status cannot move when the accept
            // reserves a chain below it — only the leaf's row is flipped — so without this member
            // an active-subflow snapshot stays valid across exactly the transition it must not
            // survive. See Instance.EffectiveStatus.
            fingerprint.EffectiveStatus.Code,
            fingerprint.FlowVersion ?? string.Empty,
            BuildCallerHash(input),
            displayedState ?? string.Empty,
            displayedStatus ?? string.Empty,
            fingerprint.CorrelationCount.ToString(),
            fingerprint.CompletedCorrelationCount.ToString(),
            FormatTimestamp(fingerprint.LastCorrelationCompletedAt),
            FormatTimestamp(fingerprint.LastSubFlowStateChangedAt),
            // The body carries an incident block; the flag can flip without a state/status change.
            fingerprint.HasActiveIncident.ToString(),
            // The interaction block is present exactly while an ack token is armed. A resume clears
            // the token in a later commit than its status flip, so status alone cannot cover it.
            fingerprint.IsAwaitingLongPollAck.ToString(),
            // The body carries the head row's entityEtag: a data-only write must invalidate it (v16).
            fingerprint.DataSequence?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty
        ]);

        return Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes(material)))[..EtagLength];
    }

    /// <summary>
    /// Round-trip ("O") rendering of a fingerprint timestamp, or the empty string for null. Both
    /// fingerprint paths read their timestamps from the database, so precision and
    /// <see cref="DateTimeKind"/> match and the rendered material is stable.
    /// </summary>
    private static string FormatTimestamp(DateTime? value) =>
        value?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>
    /// The caller-scope hash of the last request seen by this (request-scoped) instance. One poll asks
    /// for it up to four times — the key, the fast-path ETag, and on a build the response ETag and
    /// the parent ETag — and the answer cannot change within a request, so it is computed once. The
    /// memo is replaced as one reference, so a concurrent reader sees either the old or the new
    /// snapshot, never a torn one.
    /// </summary>
    private CallerHashMemo? _callerHashMemo;

    private string BuildCallerHash(GetInstanceStateInput input)
    {
        var memo = _callerHashMemo;
        if (memo is not null && memo.Matches(input, currentUser))
            return memo.Hash;

        var hash = CallerScopeHash.Compute(
            currentUser, input.Role, input.Roles, input.Extensions, input.Headers, input.Version);
        _callerHashMemo = new CallerHashMemo(input, currentUser, hash);
        return hash;
    }

    /// <summary>
    /// Everything <see cref="CallerScopeHash.Compute"/> reads, captured by reference (the request's
    /// collections) or by value (strings). A reassigned member or a different caller identity is a
    /// miss; the collections are request-owned and not mutated in place after binding.
    /// </summary>
    private sealed class CallerHashMemo(GetInstanceStateInput input, ICurrentUser user, string hash)
    {
        private readonly GetInstanceStateInput _input = input;
        private readonly string? _role = input.Role;
        private readonly IReadOnlyList<string>? _roles = input.Roles;
        private readonly string[]? _extensions = input.Extensions;
        private readonly Dictionary<string, string?> _headers = input.Headers;
        private readonly string? _version = input.Version;
        private readonly string? _userId = user.Id;
        private readonly string? _actorUserName = user.ActorUserName;
        private readonly string? _userName = user.UserName;

        public string Hash { get; } = hash;

        public bool Matches(GetInstanceStateInput candidate, ICurrentUser user) =>
            ReferenceEquals(_input, candidate)
            && string.Equals(_role, candidate.Role, StringComparison.Ordinal)
            && ReferenceEquals(_roles, candidate.Roles)
            && ReferenceEquals(_extensions, candidate.Extensions)
            && ReferenceEquals(_headers, candidate.Headers)
            && string.Equals(_version, candidate.Version, StringComparison.Ordinal)
            && string.Equals(_userId, user.Id, StringComparison.Ordinal)
            && string.Equals(_actorUserName, user.ActorUserName, StringComparison.Ordinal)
            && string.Equals(_userName, user.UserName, StringComparison.Ordinal);
    }

    /// <inheritdoc />
    public async Task<StateFunctionCacheEntry?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        using var activity = CacheActivityHelper.StartActivity(
            CacheActivityHelper.OperationGet, key, ComponentType);

        try
        {
            var entry = await cache.GetAsync<StateFunctionCacheEntry>(key, cancellationToken);
            CacheActivityHelper.SetCacheHit(activity, entry is not null);
            return entry;
        }
        catch (Exception ex)
        {
            CacheActivityHelper.SetError(activity, ex);
            logger.StateFunctionCacheError(ex, CacheActivityHelper.OperationGet, key);
            return null;
        }
    }

    /// <inheritdoc />
    public Task SetAsync(
        string key,
        StateFunctionCacheEntry entry,
        CancellationToken cancellationToken = default) =>
        SetAsync(key, entry, TimeSpan.FromSeconds(options.Value.TtlSeconds), cancellationToken);

    /// <inheritdoc />
    public async Task SetAsync(
        string key,
        StateFunctionCacheEntry entry,
        TimeSpan ttl,
        CancellationToken cancellationToken = default)
    {
        using var activity = CacheActivityHelper.StartActivity(
            CacheActivityHelper.OperationSet, key, ComponentType);

        try
        {
            await cache.SetAsync(
                key,
                entry,
                new DistributedCacheEntryOptions
                {
                    AbsoluteExpiration = DateTimeOffset.UtcNow.Add(ttl)
                },
                cancellationToken);
        }
        catch (Exception ex)
        {
            CacheActivityHelper.SetError(activity, ex);
            logger.StateFunctionCacheError(ex, CacheActivityHelper.OperationSet, key);
        }
    }
}
