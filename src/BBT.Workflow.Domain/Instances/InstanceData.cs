using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BBT.Aether;
using BBT.Aether.Domain.Entities;
using BBT.Workflow.Definitions;

namespace BBT.Workflow.Instances;

/// <summary>
/// Instance Data
/// </summary>
public sealed class InstanceData : Entity<Guid>, IHasVersion, IHasEtag
{
    private InstanceData()
    {
    }

    internal InstanceData(
        Guid id,
        Guid instanceId,
        string version,
        JsonData data, bool isLatest)
        : this(id, instanceId, version, data, ComputeDataHash(data), isLatest)
    {
    }

    /// <summary>
    /// A row with a caller-supplied <paramref name="dataHash"/>: the write funnel keys it for rows carrying
    /// <c>x-encryption</c> values (an unkeyed digest of the plaintext would sit next to the ciphertext as an
    /// offline guessing oracle). <paramref name="data"/> is the stored form, tokens included.
    /// </summary>
    internal InstanceData(
        Guid id,
        Guid instanceId,
        string version,
        JsonData data,
        string dataHash,
        bool isLatest) : base(id)
    {
        InstanceId = instanceId;
        SetVersion(version);
        Data = data;
        DataHash = dataHash;
        EnteredAt = DateTime.UtcNow;
        ETag = Ulid.NewUlid().ToString();
        IsLatest = isLatest;
    }

    /// <summary>
    /// Instance ID
    /// </summary>
    public Guid InstanceId { get; private set; }

    /// <summary>
    /// Semantic version number. There may be more than one version on the runtime.
    /// </summary>
    public string Version { get; private set; }

    /// <summary>
    /// The row's place in the instance's write order: 1, 2, 3 … across every version of the instance, assigned by
    /// the InstanceData write service under the per-instance <c>FOR UPDATE</c> row lock (the next value is the
    /// instance's current maximum plus one, read inside the insert). Unique per instance
    /// (<c>UX_InstancesData_Instance_Sequence</c>), so (<see cref="InstanceId"/>, <see cref="Sequence"/>) names one
    /// row. A version's identity is (<see cref="Major"/>, <see cref="Minor"/>, <see cref="Patch"/>, <see cref="Sequence"/>);
    /// <see cref="Version"/> keeps the full spelling (pre-release, <c>-pkg.</c>, <c>+metadata</c>).
    /// </summary>
    public long Sequence { get; internal set; }

    /// <summary>
    /// Numeric MAJOR of <see cref="Version"/> (<see cref="InstanceDataVersionNumbers"/>); null when the version does
    /// not start with <c>MAJOR.MINOR.PATCH</c>.
    /// </summary>
    public int? Major { get; private set; }

    /// <summary>Numeric MINOR of <see cref="Version"/>; null exactly when <see cref="Major"/> is.</summary>
    public int? Minor { get; private set; }

    /// <summary>Numeric PATCH of <see cref="Version"/>; null exactly when <see cref="Major"/> is.</summary>
    public int? Patch { get; private set; }

    /// <summary>
    /// Indicates if this is the latest data for the instance. Decided by the write service
    /// (semantic-version comparison against the head it read under the <c>FOR UPDATE</c> lock),
    /// which demotes any stale latest row under that same lock; the partial unique index
    /// <c>UX_InstancesData_Instance_IsLatest</c> enforces at most one latest per instance.
    /// </summary>
    public bool IsLatest { get; private set; }

    /// <summary>
    /// ETag
    /// </summary>
    public string ETag { get; private set; }

    /// <summary>
    /// SHA1 hash of the data payload for change detection
    /// </summary>
    public string DataHash { get; private set; }

    /// <summary>
    /// The row exactly as stored in the <c>"Data"</c> column — an <c>x-encryption.type: "encrypt"</c> field holds its
    /// token, a <c>hash</c> field its digest. Never decrypted in place: a script opens its own instance's value with
    /// <see cref="Instance.DecryptAsync"/>, the write funnel and the read guard open what they need through
    /// <see cref="IInstanceDataProtector"/>.
    /// </summary>
    public JsonData Data { get; private set; } = null!;

    /// <summary>
    /// Entered at
    /// </summary>
    public DateTime EnteredAt { get; private set; }

    private dynamic? _attributes;

    /// <summary>
    /// Row-scoped memo: this row is immutable once constructed, so its dynamic attribute tree is
    /// materialized at most once and shared across every subsequent read. Benign race: concurrent
    /// first accesses may each build a tree — content-equivalent, last write wins; a mutation made
    /// on the losing tree during that first-access window is not observed by later readers (the
    /// shared-tree mutation-visibility contract starts once the field is published).
    /// </summary>
    public dynamic? Attributes => _attributes ??= Data.JsonElement.ToDynamic();

    private void SetVersion(string version)
    {
        Version = Check.NotNullOrWhiteSpace(version, nameof(Version), WorkflowConstants.MaxVersionLength);
        (Major, Minor, Patch) = InstanceDataVersionNumbers.Parse(Version);
    }

    /// <summary>
    /// Computes SHA1 hash of the JSON data for change detection. Internal so the InstanceData
    /// write service can run the no-change dedup comparison under the database row lock with
    /// exactly the same normalization as the stored <see cref="DataHash"/>.
    /// </summary>
    /// <param name="data">The JSON data to hash</param>
    /// <returns>SHA1 hash as hex string</returns>
    internal static string ComputeDataHash(JsonData data)
    {
        using var sha1 = SHA1.Create();

        // Use normalized JSON from JsonData for consistent hashing
        var jsonBytes = Encoding.UTF8.GetBytes(data.NormalizedJson);
        var hashBytes = sha1.ComputeHash(jsonBytes);
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    /// <summary>
    /// Wrapper snapshot: copies the scalar row fields (so <see cref="MarkAsNotLatest"/> on either
    /// side stays isolated — <see cref="IsLatest"/>/<see cref="Sequence"/> are mutated on the
    /// row) while SHARING the immutable <see cref="JsonData"/> by reference. The payload is the
    /// expensive part (parse/normalize memos live on it) and it never changes after construction,
    /// so per-snapshot re-parsing bought nothing.
    /// </summary>
    internal InstanceData CreateSnapshot()
    {
        var snapshot = new InstanceData
        {
            Id = Id,
            InstanceId = InstanceId,
            Version = Version,
            Sequence = Sequence,
            Major = Major,
            Minor = Minor,
            Patch = Patch,
            IsLatest = IsLatest,
            ETag = ETag,
            DataHash = DataHash,
            Data = Data,
            EnteredAt = EnteredAt
        };

        return snapshot;
    }


    /// <summary>
    /// Checks if the provided JSON data has the same content as this instance's data
    /// </summary>
    /// <param name="jsonData">The JSON data to compare</param>
    /// <returns>True if the data is the same, false otherwise</returns>
    public bool HasSameData(JsonData jsonData)
    {
        var otherHash = ComputeDataHash(jsonData);
        return DataHash.Equals(otherHash, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Marks this instance data as not the latest version
    /// </summary>
    internal void MarkAsNotLatest()
    {
        IsLatest = false;
    }

    /// <summary>
    /// Increments the version based on the version strategy.
    /// Preserves package version (-pkg.x.y.z) and build metadata (+name) if present.
    /// Pre-release identifiers (e.g., -alpha.1) are dropped when incrementing.
    /// </summary>
    /// <param name="currentVersion">Current version string (e.g., "1.0.0", "1.0.0-alpha.1", or "1.0.0-alpha.1-pkg.1.17.0+account")</param>
    /// <param name="versionStrategy">Strategy for version increment (Major, Minor, Patch)</param>
    /// <returns>Incremented version string with preserved pkg suffix and metadata, but pre-release dropped</returns>
    /// <remarks>
    /// Examples:
    /// <list type="bullet">
    ///     <item><description>1.0.0-pkg.1.17.0+account + Patch → 1.0.1-pkg.1.17.0+account</description></item>
    ///     <item><description>1.0.0-alpha.1-pkg.1.17.0+account + Patch → 1.0.1-pkg.1.17.0+account (pre-release dropped)</description></item>
    ///     <item><description>1.0.0-alpha.1 + Major → 2.0.0</description></item>
    /// </list>
    /// </remarks>
    internal static string IncrementVersion(string currentVersion, VersionStrategy versionStrategy)
    {
        // Parse extended version format: MAJOR.MINOR.PATCH[-PRERELEASE][-pkg.PKG_VERSION][+BUILD_METADATA]
        // Pre-release can be: -alpha, -alpha.1, -beta.2, -rc.1, etc. (but NOT -pkg which is reserved)
        // Using negative lookahead (?!pkg\.) to exclude -pkg from pre-release matching
        var match = Regex.Match(currentVersion,
            @"^(?<base>\d+\.\d+\.\d+)(?<prerelease>-(?!pkg\.)[a-zA-Z0-9]+(?:\.[a-zA-Z0-9]+)*)?(?<suffix>-pkg\.\d+\.\d+\.\d+)?(?<metadata>\+.+)?$");

        if (!match.Success)
            return currentVersion;

        var baseVersion = match.Groups["base"].Value;
        // Pre-release is intentionally not preserved when incrementing
        var suffix = match.Groups["suffix"].Success ? match.Groups["suffix"].Value : string.Empty;
        var metadata = match.Groups["metadata"].Success ? match.Groups["metadata"].Value : string.Empty;

        // Parse base version components (MAJOR.MINOR.PATCH)
        var baseMatch = Regex.Match(baseVersion, @"^(\d+)\.(\d+)\.(\d+)$");
        if (!baseMatch.Success)
            return currentVersion;

        int.TryParse(baseMatch.Groups[1].Value, out var major);
        int.TryParse(baseMatch.Groups[2].Value, out var minor);
        int.TryParse(baseMatch.Groups[3].Value, out var patch);

        var newBaseVersion = versionStrategy.Code switch
        {
            "Major" => $"{major + 1}.0.0",
            "Minor" => $"{major}.{minor + 1}.0",
            "Patch" => $"{major}.{minor}.{patch + 1}",
            _ => baseVersion
        };

        // Reconstruct version with preserved pkg suffix and metadata (pre-release dropped)
        return $"{newBaseVersion}{suffix}{metadata}";
    }
}
