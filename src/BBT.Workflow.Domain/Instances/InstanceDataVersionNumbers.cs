using System.Text.RegularExpressions;

namespace BBT.Workflow.Instances;

/// <summary>
/// The numeric <c>MAJOR.MINOR.PATCH</c> of an instance-data version string, stored beside the string on
/// <c>InstancesData</c> (<c>Major</c>/<c>Minor</c>/<c>Patch</c>) and on <c>Instances</c> for the head
/// (<c>DataMajor</c>/<c>DataMinor</c>/<c>DataPatch</c>). The string stays the identity for everything the numbers
/// cannot express (pre-release, <c>-pkg.</c>, <c>+metadata</c>).
/// </summary>
/// <remarks>
/// The rule is the migration backfill's, character for character
/// (<c>20261203162539_InstanceDataSequenceAndHeadVersion</c>): a version that does not start with three dot-separated
/// numbers of at most nine digits each, followed by the end, a <c>-</c> or a <c>+</c>, has no numbers (all three null).
/// Nine digits always fit an <see cref="int"/>.
/// </remarks>
public static partial class InstanceDataVersionNumbers
{
    private const string Pattern = @"^([0-9]{1,9})\.([0-9]{1,9})\.([0-9]{1,9})($|[-+])";

    /// <summary>Parses the numeric triple of <paramref name="version"/>; all null when it has none.</summary>
    public static (int? Major, int? Minor, int? Patch) Parse(string? version)
    {
        if (string.IsNullOrEmpty(version))
            return (null, null, null);

        var match = NumbersRegex().Match(version);
        if (!match.Success)
            return (null, null, null);

        return (int.Parse(match.Groups[1].ValueSpan), int.Parse(match.Groups[2].ValueSpan), int.Parse(match.Groups[3].ValueSpan));
    }

    /// <summary>
    /// The stored rows that can take part in resolving <paramref name="requestedVersion"/> with
    /// <see cref="InstanceDataVersionComparer.FindBestMatch"/>, by their numbers. Resolving over the candidates gives the
    /// same answer as resolving over every stored version: each rule of <c>FindBestMatch</c> only ever selects a version
    /// whose numbers equal the request's (or a version without numbers, which is always a candidate). The exception is
    /// the artifact form's package fallback (<c>"00.01.417"</c> names a package version, whatever the artifact): its
    /// candidates are named by <see cref="InstanceDataVersionCandidates.PackagePattern"/> instead.
    /// </summary>
    /// <remarks>
    /// A full or artifact request, or any other request that has numbers, matches only spellings that start with the
    /// same <c>MAJOR.MINOR.PATCH</c> (exact, build-metadata-free or artifact equality); a partial <c>M.m</c> or a
    /// major-only <c>M</c> request matches by the same leading segments; a request without numbers matches only by exact
    /// spelling, so only rows without numbers. A segment that does not fit the backfill rule (more than nine digits, a
    /// non-ASCII digit) gives no filter at all.
    /// </remarks>
    public static InstanceDataVersionCandidates CandidatesFor(string? requestedVersion)
    {
        if (InstanceDataVersionComparer.IsRequestingLatest(requestedVersion))
            return InstanceDataVersionCandidates.All;

        var (major, minor, patch) = Parse(requestedVersion);

        if (InstanceDataVersionComparer.IsFullVersion(requestedVersion))
            return major is null ? InstanceDataVersionCandidates.All : new(major, minor, patch);

        if (InstanceDataVersionComparer.IsArtifactVersion(requestedVersion))
        {
            // The package fallback compares "-pkg.X.Y.Z" segment by segment as integers (leading zeros ignored), so a
            // stored segment matches when it is any run of zeros followed by the request's number. Unanchored on
            // purpose: a wider candidate set is harmless, FindBestMatch still decides.
            return major is null
                ? InstanceDataVersionCandidates.All
                : new(major, minor, patch, $@"-pkg\.0*{major}\.0*{minor}\.0*{patch}");
        }

        if (major is not null)
            return new(major, minor, patch);

        if (InstanceDataVersionComparer.IsPartialVersion(requestedVersion)
            || InstanceDataVersionComparer.IsMajorOnlyVersion(requestedVersion))
        {
            var match = LeadingSegmentsRegex().Match(requestedVersion!);
            if (!match.Success)
                return InstanceDataVersionCandidates.All;

            int? leadingMinor = match.Groups[2].Success ? int.Parse(match.Groups[2].ValueSpan) : null;
            return new(int.Parse(match.Groups[1].ValueSpan), leadingMinor, null);
        }

        return InstanceDataVersionCandidates.UnnumberedOnly;
    }

    [GeneratedRegex(Pattern, RegexOptions.CultureInvariant)]
    private static partial Regex NumbersRegex();

    [GeneratedRegex(@"^([0-9]{1,9})(?:\.([0-9]{1,9}))?$", RegexOptions.CultureInvariant)]
    private static partial Regex LeadingSegmentsRegex();
}

/// <summary>
/// Which stored data rows can resolve a requested version (<see cref="InstanceDataVersionNumbers.CandidatesFor"/>):
/// rows without numbers always; numbered rows when <see cref="Major"/> is set and every set segment equals theirs; and
/// any row whose version matches <see cref="PackagePattern"/>.
/// </summary>
/// <param name="Major">Required major; null with <see cref="IsAll"/> false means numbered rows are not candidates.</param>
/// <param name="Minor">Required minor, when set.</param>
/// <param name="Patch">Required patch, when set.</param>
/// <param name="PackagePattern">
/// A regular expression (the same in .NET and PostgreSQL) over the version string that admits every version whose
/// package part can equal the request; set for the artifact form only.
/// </param>
/// <param name="IsAll">Every row is a candidate (no filter).</param>
public sealed record InstanceDataVersionCandidates(
    int? Major, int? Minor, int? Patch, string? PackagePattern = null, bool IsAll = false)
{
    /// <summary>No filter.</summary>
    public static InstanceDataVersionCandidates All { get; } = new(null, null, null, IsAll: true);

    /// <summary>Only rows without numbers.</summary>
    public static InstanceDataVersionCandidates UnnumberedOnly { get; } = new(null, null, null);
}
