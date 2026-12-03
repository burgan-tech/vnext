using System.Security.Cryptography;
using System.Text;
using BBT.Aether.DistributedCache;
using BBT.Aether.Users;
using BBT.Workflow.Authorization;
using BBT.Workflow.Caching;
using BBT.Workflow.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BBT.Workflow.Instances.Caching;

/// <summary>
/// Distributed-cache implementation of <see cref="IDataFunctionCache"/> backed by
/// <see cref="IDistributedCacheService"/>. Entry TTL is resolved per workflow by the caller
/// (flow definition's <c>functionCache.ttlSeconds</c>, falling back to
/// <see cref="InstanceFunctionCacheOptions.DefaultTtlSeconds"/>); data freshness within the
/// TTL is guaranteed by the fingerprint-ETag validation, not by this store.
/// All cache failures degrade to a miss — a broken cache must never fail a data request.
/// </summary>
public sealed class DataFunctionCache(
    IDistributedCacheService cache,
    ICurrentUser currentUser,
    IOptions<InstanceFunctionCacheOptions> options,
    ILogger<DataFunctionCache> logger,
    IOptions<SchemaMaskingOptions>? maskingOptions = null,
    IOptions<SchemaEncryptionOptions>? encryptionOptions = null) : IDataFunctionCache
{
    private const string ComponentType = "data-fn";

    /// <summary>
    /// Cache generation, not a response-shape version: bump it whenever a change alters what a cached
    /// body means for a given caller hash. <c>v1</c> retired entries written before caller roles became
    /// provider-resolved; <c>v2</c> retires entries written before <c>x-masking</c>.
    /// <para>
    /// The generation is in the KEY and in the ETAG material. A prefix alone would only empty the body
    /// cache: the fingerprint fast path answers 304 before any cache read, so a client holding a
    /// pre-masking ETag would keep its unmasked body. Everything else that changes what a body means
    /// without a data write is part of the generation for the same reason: the <c>x-masking</c> switch. (<c>x-encryption</c>
    /// has no read-path switch left: <c>hash</c> is applied on write, and rows carrying <c>encrypt</c> tokens are never cached.)
    /// </para>
    /// </summary>
    /// <remarks>
    /// <c>v3</c>: <c>x-encryption.type: "encrypt"</c>. Bodies cached before it served every <c>persisted</c>/<c>transport</c>
    /// field in clear; under <c>encrypt</c> a non-exempt caller must get the token instead.
    /// <c>v4</c>: <c>x-roles</c> / <c>x-masking</c> inside array <c>items</c> (vnext#1261). Bodies cached before it served
    /// every element's guarded field in clear.
    /// </remarks>
    private const string GenerationBase = "v4";

    private string Generation
    {
        get
        {
            var generation = GenerationBase;
            if (maskingOptions?.Value.Enabled == false)
                generation += "-nomask";

            return generation;
        }
    }

    private string KeyPrefix => $"data-fn:{Generation}:";

    /// <summary>
    /// Length of the fingerprint ETag (hex chars of the SHA-256 digest — 128 bits).
    /// </summary>
    private const int EtagLength = 32;

    /// <inheritdoc />
    public bool Enabled => options.Value.Enabled;

    /// <inheritdoc />
    public int ResolveTtlSeconds(Definitions.FunctionCacheDefinition? functionCache) =>
        functionCache?.TtlSeconds is > 0 ? functionCache.TtlSeconds.Value : options.Value.DefaultTtlSeconds;

    /// <inheritdoc />
    public string BuildKey(GetInstanceDataInput input) =>
        $"{KeyPrefix}{input.Domain}:{input.Workflow}:{input.Instance}:{BuildCallerHash(input)}";

    /// <inheritdoc />
    public string ComputeEtag(GetInstanceDataInput input, InstanceDataFingerprint fingerprint)
    {
        var material = string.Join('|',
            Generation,
            fingerprint.Id,
            fingerprint.DataSequence?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            fingerprint.EffectiveState ?? string.Empty,
            fingerprint.FlowVersion ?? string.Empty,
            BuildCallerHash(input));

        return Hash(material);
    }

    /// <inheritdoc />
    public string ComputeDataEtag(GetInstanceDataInput input, InstanceDataFingerprint fingerprint)
    {
        // Same material MINUS the effective state: an entry holds the field-filtered data payload
        // only, and a state change does not alter it. See IDataFunctionCache for why the cache
        // identity and the representation ETag are deliberately different hashes.
        var material = string.Join('|',
            Generation,
            fingerprint.Id,
            fingerprint.DataSequence?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            fingerprint.FlowVersion ?? string.Empty,
            BuildCallerHash(input));

        return Hash(material);
    }

    /// <summary>
    /// Shape of the instance GET ETag material; bump it when the material's terms change.
    /// </summary>
    private const string InstanceEtagShape = "inst-v1";

    /// <inheritdoc />
    public string ComputeInstanceEtag(GetInstanceInput input, IReadOnlyList<string>? roles, InstanceGetFingerprint fingerprint)
    {
        // The unit separator keeps free-text terms (stage, tags, actors) from shifting into one another.
        var material = string.Join('\u001f',
            InstanceEtagShape,
            Generation,
            input.Domain,
            input.Workflow,
            fingerprint.Id,
            fingerprint.Key ?? string.Empty,
            fingerprint.Flow,
            fingerprint.FlowVersion,
            string.Join('\u001e', fingerprint.Tags),
            fingerprint.CurrentState ?? string.Empty,
            fingerprint.EffectiveState ?? string.Empty,
            fingerprint.Status.Code,
            fingerprint.EffectiveStatus.Code,
            fingerprint.Type.Code,
            Number(fingerprint.EffectiveStateType),
            Number(fingerprint.EffectiveStateSubType),
            Number(fingerprint.CurrentStateType),
            Number(fingerprint.CurrentStateSubType),
            fingerprint.Stage ?? string.Empty,
            Ticks(fingerprint.CompletedAt),
            fingerprint.Duration?.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            Ticks(fingerprint.CreatedAt),
            Ticks(fingerprint.ModifiedAt),
            fingerprint.CreatedBy ?? string.Empty,
            fingerprint.CreatedByBehalfOf ?? string.Empty,
            fingerprint.ModifiedBy ?? string.Empty,
            fingerprint.ModifiedByBehalfOf ?? string.Empty,
            fingerprint.HasActiveIncident ? "1" : "0",
            fingerprint.DataSequence?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty,
            CallerScopeHash.Compute(currentUser, role: null, roles, input.Extensions, input.Headers, version: null));

        return Hash(material);

        static string Number<T>(T? value) where T : struct, Enum =>
            value is { } v ? Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture).ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty;

        static string Ticks(DateTime? value) =>
            value?.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static string Hash(string material) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(material)))[..EtagLength];

    // EffectiveState joins the material because enrichment is a function of the instance as the
    // runtime owns it, not of the data rows alone: an extension reading context.Instance (the
    // ScriptContext hands it the current state precisely so scripts can make context-aware
    // decisions) changes its answer the moment the state moves. A transition that writes no data
    // otherwise left this ETag identical, and the 304 served the previous state's enrichment —
    // observed as a client replaying the previous state's nextTransition and being rejected.
    // The schema function's ETag already carries EffectiveState for the same reason; the data
    // function's omission was the asymmetry. Extension output that varies on anything BEYOND data
    // and state (wall clock, an external call) is still not tracked — that staleness stays
    // accepted by design, and such a caller omits If-None-Match.
    //
    // Extensions are deliberately EXCLUDED from the caller scope: requests differing only in the
    // requested extension list share one key/ETag — the body cache serves extensionless
    // requests, extension-carrying requests are always rebuilt fresh.
    private string BuildCallerHash(GetInstanceDataInput input) =>
        CallerScopeHash.Compute(currentUser, role: null, input.Roles, extensions: null, input.Headers, input.Version);

    /// <inheritdoc />
    public async Task<DataFunctionCacheEntry?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        using var activity = CacheActivityHelper.StartActivity(
            CacheActivityHelper.OperationGet, key, ComponentType);

        try
        {
            var entry = await cache.GetAsync<DataFunctionCacheEntry>(key, cancellationToken);
            CacheActivityHelper.SetCacheHit(activity, entry is not null);
            return entry;
        }
        catch (Exception ex)
        {
            CacheActivityHelper.SetError(activity, ex);
            logger.DataFunctionCacheError(ex, CacheActivityHelper.OperationGet, key);
            return null;
        }
    }

    /// <inheritdoc />
    public async Task SetAsync(string key, DataFunctionCacheEntry entry, int ttlSeconds, CancellationToken cancellationToken = default)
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
                    AbsoluteExpiration = DateTimeOffset.UtcNow.AddSeconds(ttlSeconds)
                },
                cancellationToken);
        }
        catch (Exception ex)
        {
            CacheActivityHelper.SetError(activity, ex);
            logger.DataFunctionCacheError(ex, CacheActivityHelper.OperationSet, key);
        }
    }
}
