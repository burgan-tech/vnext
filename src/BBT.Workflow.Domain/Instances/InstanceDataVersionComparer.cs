using System.Text.RegularExpressions;

namespace BBT.Workflow.Instances;

/// <summary>
/// Compares InstanceData first by semantic version, then by history sequence for entries with the same version.
/// </summary>
/// <remarks>
/// Version format: <c>MAJOR.MINOR.PATCH[-PRERELEASE]</c>. There is no package suffix and no build
/// metadata: a stored version names exactly one row line, and a request either names it exactly or floats.
///
/// Version Resolution (FindBestMatch):
/// <list type="bullet">
///     <item><description>"latest" or null/empty → the highest available version</description></item>
///     <item><description>"1.0.2" or "1.0.2-alpha.1" (exact version) → that version only</description></item>
///     <item><description>"1.0" (partial version) → the highest version of that MAJOR.MINOR line</description></item>
///     <item><description>"1" (major-only version) → the highest version of that major</description></item>
/// </list>
/// </remarks>
public partial class InstanceDataVersionComparer : IComparer<InstanceData>
{
    /// <summary>
    /// The reserved version keyword that resolves to the highest available version.
    /// </summary>
    public const string LatestKeyword = "latest";

    /// <summary>
    /// Singleton instance of the comparer.
    /// </summary>
    public static InstanceDataVersionComparer Instance { get; } = new();

    /// <inheritdoc />
    public int Compare(InstanceData? x, InstanceData? y)
    {
        if (x == null && y == null) return 0;
        if (x == null) return -1;
        if (y == null) return 1;

        // First compare by version
        var versionComparison = CompareVersionStrings(x.Version, y.Version);

        // If versions are equal, compare by VersionNo — the line-scoped ordinal the write
        // service assigns under the row lock (1-based within one Version string). Every
        // persisted row carries one; rows without an identity no longer exist.
        if (versionComparison == 0)
        {
            return x.VersionNo.CompareTo(y.VersionNo);
        }

        return versionComparison;
    }

    /// <summary>
    /// Compares two version strings (<c>MAJOR.MINOR.PATCH[-PRERELEASE]</c>; shorter forms are padded).
    /// </summary>
    /// <param name="v1">First version string</param>
    /// <param name="v2">Second version string</param>
    /// <returns>Negative if v1 &lt; v2, zero if equal, positive if v1 &gt; v2</returns>
    internal static int CompareVersionStrings(string? v1, string? v2) => CompareSemanticVersion(v1, v2);

    /// <summary>
    /// Compares two semantic version strings with proper pre-release support.
    /// </summary>
    /// <remarks>
    /// Follows SemVer spec: pre-release versions have lower precedence than normal versions.
    /// For example: 1.0.0-alpha &lt; 1.0.0-beta &lt; 1.0.0
    /// </remarks>
    private static int CompareSemanticVersion(string? v1, string? v2)
    {
        if (string.IsNullOrWhiteSpace(v1) && string.IsNullOrWhiteSpace(v2)) return 0;
        if (string.IsNullOrWhiteSpace(v1)) return -1;
        if (string.IsNullOrWhiteSpace(v2)) return 1;

        // Parse into core version and pre-release parts
        var (core1, preRelease1) = ParseSemVerParts(v1);
        var (core2, preRelease2) = ParseSemVerParts(v2);

        // Compare core versions first
        var coreComparison = CompareCoreVersion(core1, core2);
        if (coreComparison != 0)
            return coreComparison;

        // Core versions are equal, compare pre-release parts
        // Per SemVer: no pre-release > has pre-release (stable is higher)
        var hasPreRelease1 = !string.IsNullOrEmpty(preRelease1);
        var hasPreRelease2 = !string.IsNullOrEmpty(preRelease2);

        if (!hasPreRelease1 && !hasPreRelease2) return 0;
        if (!hasPreRelease1) return 1;  // v1 is stable, v2 has pre-release → v1 > v2
        if (!hasPreRelease2) return -1; // v2 is stable, v1 has pre-release → v1 < v2

        // Both have pre-release, compare lexicographically
        return string.Compare(preRelease1, preRelease2, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parses a version string into core version and pre-release parts.
    /// Only treats the dash as pre-release separator if what follows starts with a letter.
    /// This allows versions like "1.0.0" or "1" to be parsed correctly without treating them as pre-release.
    /// </summary>
    private static (string Core, string? PreRelease) ParseSemVerParts(string version)
    {
        var dashIndex = version.IndexOf('-');
        if (dashIndex < 0)
            return (version, null);

        // Only a dash followed by a letter starts a pre-release identifier.
        var afterDash = version[(dashIndex + 1)..];
        if (afterDash.Length > 0 && char.IsLetter(afterDash[0]))
        {
            return (version[..dashIndex], afterDash);
        }

        // Treat as core version without pre-release
        return (version, null);
    }

    /// <summary>
    /// Compares two core version strings (MAJOR.MINOR.PATCH format).
    /// Normalizes incomplete versions (e.g., "1" → "1.0.0", "1.2" → "1.2.0").
    /// Invalid versions are treated as "0.0.0" (lower than any valid version).
    /// </summary>
    private static int CompareCoreVersion(string core1, string core2)
    {
        // Normalize and parse versions
        var normalized1 = NormalizeVersion(core1);
        var normalized2 = NormalizeVersion(core2);

        // Try standard Version parsing
        var parsed1 = Version.TryParse(normalized1, out var version1);
        var parsed2 = Version.TryParse(normalized2, out var version2);

        if (parsed1 && parsed2)
        {
            return version1!.CompareTo(version2);
        }

        // If one is valid and the other is not, invalid is treated as 0.0.0
        if (parsed1 && !parsed2) return 1;  // v1 is valid, v2 is invalid → v1 > v2
        if (!parsed1 && parsed2) return -1; // v1 is invalid, v2 is valid → v1 < v2

        // Both invalid, fall back to string comparison
        return string.Compare(core1, core2, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Normalizes a version string to have at least major.minor.patch format.
    /// </summary>
    private static string NormalizeVersion(string version)
    {
        var parts = version.Split('.');
        return parts.Length switch
        {
            1 => $"{parts[0]}.0.0",
            2 => $"{parts[0]}.{parts[1]}.0",
            _ => version
        };
    }

    /// <summary>
    /// Checks if the version is an exact version: <c>MAJOR.MINOR.PATCH</c> or
    /// <c>MAJOR.MINOR.PATCH-PRERELEASE</c>. An exact version names one stored version and never floats.
    /// </summary>
    /// <param name="version">Version string to check</param>
    /// <returns>True for "1.0.0", "1.0.0-alpha.1"; false for "1.0", "1", "latest" or any other spelling</returns>
    public static bool IsExactVersion(string? version) =>
        !string.IsNullOrWhiteSpace(version) && ExactVersionRegex().IsMatch(version);

    /// <summary>
    /// Checks if the version is a partial version format (MAJOR.MINOR).
    /// </summary>
    /// <param name="version">Version string to check</param>
    /// <returns>True if the version matches partial version format (e.g., "1.0")</returns>
    public static bool IsPartialVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return false;

        return PartialVersionRegex().IsMatch(version);
    }

    /// <summary>
    /// Checks if the version is a major-only version format (single number).
    /// </summary>
    /// <param name="version">Version string to check</param>
    /// <returns>True if the version matches major-only format (e.g., "1", "2", "10")</returns>
    public static bool IsMajorOnlyVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return false;

        return MajorOnlyVersionRegex().IsMatch(version);
    }

    /// <summary>
    /// Checks if the version string represents the "latest" keyword.
    /// </summary>
    /// <param name="version">Version string to check</param>
    /// <returns>True if the version is "latest" (case-insensitive)</returns>
    public static bool IsLatestKeyword(string? version)
    {
        return string.Equals(version, LatestKeyword, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Checks if the version request should resolve to the latest available version.
    /// This is true when the version is null, empty, whitespace, or the "latest" keyword.
    /// </summary>
    /// <param name="version">Version string to check</param>
    /// <returns>True if the request should resolve to the latest version</returns>
    /// <remarks>
    /// Use this method to centralize the "latest" resolution logic across the codebase.
    /// </remarks>
    public static bool IsRequestingLatest(string? version)
    {
        return string.IsNullOrWhiteSpace(version) || IsLatestKeyword(version);
    }

    /// <summary>
    /// Checks if a version matches the given partial version (MAJOR.MINOR format).
    /// Uses explicit MAJOR.MINOR extraction to avoid false positives with multi-digit versions.
    /// </summary>
    /// <param name="version">Version string (e.g., "1.0.5")</param>
    /// <param name="partialVersion">Partial version in MAJOR.MINOR format (e.g., "1.0")</param>
    /// <returns>True if the version's MAJOR.MINOR matches the given partial version</returns>
    /// <remarks>
    /// For major-only version matching (e.g., "1"), use <see cref="MatchesMajor"/> instead.
    /// </remarks>
    /// <example>
    /// MatchesPartial("1.0.5", "1.0") → true
    /// MatchesPartial("1.20.0", "1.2") → false (not a false positive)
    /// MatchesPartial("1.2.3", "1.2") → true
    /// </example>
    public static bool MatchesPartial(string? version, string? partialVersion)
    {
        if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(partialVersion))
            return false;

        var artifactMajorMinor = GetMajorMinor(version);
        return artifactMajorMinor is not null &&
               string.Equals(artifactMajorMinor, partialVersion, StringComparison.Ordinal);
    }

    /// <summary>
    /// Checks if a version matches the given major version.
    /// Uses explicit major version extraction to avoid false positives with multi-digit versions.
    /// </summary>
    /// <param name="version">Version string (e.g., "1.0.5")</param>
    /// <param name="majorVersion">Major version to match (e.g., "1")</param>
    /// <returns>True if the version's major component equals the given major version</returns>
    /// <example>
    /// MatchesMajor("1.2.3", "1") → true
    /// MatchesMajor("12.0.0", "1") → false (not a false positive)
    /// MatchesMajor("12.0.0", "12") → true
    /// </example>
    public static bool MatchesMajor(string? version, string? majorVersion)
    {
        if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(majorVersion))
            return false;

        var artifactMajor = GetMajor(version);
        return artifactMajor is not null &&
               string.Equals(artifactMajor, majorVersion, StringComparison.Ordinal);
    }

    /// <summary>
    /// Finds the best matching version from a list of versions based on the requested version.
    /// </summary>
    /// <param name="versions">Collection of available versions</param>
    /// <param name="requestedVersion">The version requested by the user</param>
    /// <returns>The best matching version, or null if no match found</returns>
    /// <remarks>
    /// Matching logic:
    /// <list type="number">
    ///     <item><description>null/empty or "latest" → the highest version</description></item>
    ///     <item><description>An exact version (MAJOR.MINOR.PATCH[-PRERELEASE]) → that version only (case-insensitive), never a neighbour</description></item>
    ///     <item><description>Otherwise an exact (case-insensitive) spelling match wins first, then:</description></item>
    ///     <item><description>A partial version (MAJOR.MINOR) → the highest version of that line</description></item>
    ///     <item><description>A major-only version (e.g., "1") → the highest version of that major</description></item>
    /// </list>
    /// </remarks>
    public static string? FindBestMatch(IEnumerable<string> versions, string? requestedVersion)
    {
        var versionList = versions?.ToList() ?? [];
        if (versionList.Count == 0)
            return null;

        // 1. null/empty or "latest" → the highest version
        if (IsRequestingLatest(requestedVersion))
        {
            return versionList
                .OrderByDescending(v => v, StringVersionComparer.Instance)
                .FirstOrDefault();
        }

        // 2. Any spelling that exists verbatim wins. For an exact version this is the only rule:
        //    "1.0.1" names the stored "1.0.1" and nothing else.
        var exactMatch = FindExactMatch(versionList, requestedVersion);
        if (exactMatch != null || IsExactVersion(requestedVersion))
            return exactMatch;

        // 3. Partial version (MAJOR.MINOR) → the highest version of that line
        if (IsPartialVersion(requestedVersion))
        {
            return versionList
                .Where(v => MatchesPartial(v, requestedVersion))
                .OrderByDescending(v => v, StringVersionComparer.Instance)
                .FirstOrDefault();
        }

        // 4. Major-only version (e.g., "1") → the highest version of that major
        if (IsMajorOnlyVersion(requestedVersion))
        {
            return versionList
                .Where(v => MatchesMajor(v, requestedVersion))
                .OrderByDescending(v => v, StringVersionComparer.Instance)
                .FirstOrDefault();
        }

        return null;
    }

    /// <summary>
    /// The next free patch of a <c>MAJOR.MINOR</c> line: <c>MAJOR.MINOR.0</c> when the line holds no
    /// version yet, otherwise one above its highest patch. Pre-release rows count with their core
    /// version, so the result never collides with one (<c>1.0.3-rc.1</c> stored → <c>1.0.4</c>).
    /// </summary>
    /// <param name="versions">The stored versions of one component.</param>
    /// <param name="line">
    /// The line the caller authored: <c>MAJOR.MINOR</c>, or an exact version whose patch is ignored.
    /// </param>
    /// <returns>The exact version to store, or null when <paramref name="line"/> names no line.</returns>
    public static string? NextPatch(IEnumerable<string>? versions, string? line)
    {
        var majorMinor = IsPartialVersion(line) ? line : IsExactVersion(line) ? GetMajorMinor(line) : null;
        if (majorMinor is null)
            return null;

        var highest = -1L;
        foreach (var version in versions ?? [])
        {
            if (!MatchesPartial(version, majorMinor))
                continue;

            var core = ParseSemVerParts(version).Core.Split('.');
            if (core.Length == 3 && long.TryParse(core[2], out var patch) && patch > highest)
                highest = patch;
        }

        return $"{majorMinor}.{highest + 1}";
    }

    /// <summary>
    /// Returns the first version whose spelling equals <paramref name="requestedVersion"/>
    /// (case-insensitive), or null.
    /// </summary>
    private static string? FindExactMatch(List<string> versions, string? requestedVersion) =>
        versions.FirstOrDefault(v => string.Equals(v, requestedVersion, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Normalizes a requested version into the canonical spelling used to identify a resolution.
    /// </summary>
    /// <param name="version">The version as requested by the caller (may be null, empty or "latest")</param>
    /// <returns><see cref="LatestKeyword"/> for latest-requests, otherwise the trimmed, lowercased request</returns>
    /// <remarks>
    /// Two requests that resolve to the same entity must normalize to the same spelling, otherwise a
    /// cache keyed on the request would hold duplicate — and independently staleable — entries.
    /// Lowercasing is safe because every spelling comparison in <see cref="FindBestMatch"/> that can
    /// see letters (the exact match) is case-insensitive; the numeric forms
    /// have no case to lose.
    /// </remarks>
    public static string NormalizeRequest(string? version)
    {
        return IsRequestingLatest(version)
            ? LatestKeyword
            : version!.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// Extracts the major component of a version.
    /// </summary>
    /// <param name="version">Version string (e.g., "1.2.3")</param>
    /// <returns>The major component (e.g., "1"), or null when the version has no major.minor separator</returns>
    public static string? GetMajor(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return null;

        // The first segment before '.'
        var dotIndex = version.IndexOf('.');
        return dotIndex < 0 ? null : version[..dotIndex];
    }

    /// <summary>
    /// Extracts the MAJOR.MINOR components of a version.
    /// </summary>
    /// <param name="version">Version string (e.g., "1.2.3")</param>
    /// <returns>The MAJOR.MINOR components (e.g., "1.2"), or null when the version has fewer than two segments</returns>
    public static string? GetMajorMinor(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return null;

        var parts = ParseSemVerParts(version).Core.Split('.');
        return parts.Length < 2 ? null : $"{parts[0]}.{parts[1]}";
    }

    /// <summary>
    /// Regex pattern for an exact version: MAJOR.MINOR.PATCH[-PRERELEASE]
    /// </summary>
    [GeneratedRegex(@"^(\d+\.\d+\.\d+(?:-[a-zA-Z0-9]+(?:\.[a-zA-Z0-9]+)*)?)$", RegexOptions.Compiled)]
    private static partial Regex ExactVersionRegex();

    /// <summary>
    /// Regex pattern for partial version format: MAJOR.MINOR
    /// </summary>
    [GeneratedRegex(@"^(\d+)\.(\d+)$", RegexOptions.Compiled)]
    private static partial Regex PartialVersionRegex();

    /// <summary>
    /// Regex pattern for major-only version format: MAJOR (single number)
    /// </summary>
    [GeneratedRegex(@"^(\d+)$", RegexOptions.Compiled)]
    private static partial Regex MajorOnlyVersionRegex();

    /// <summary>
    /// String-based version comparer that uses CompareVersionStrings for ordering.
    /// </summary>
    public sealed class StringVersionComparer : IComparer<string>
    {
        /// <summary>
        /// Singleton instance of the string version comparer.
        /// </summary>
        public static StringVersionComparer Instance { get; } = new();

        /// <inheritdoc />
        public int Compare(string? x, string? y) => CompareVersionStrings(x, y);
    }
}