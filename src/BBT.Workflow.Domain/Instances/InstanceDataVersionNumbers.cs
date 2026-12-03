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

    [GeneratedRegex(Pattern, RegexOptions.CultureInvariant)]
    private static partial Regex NumbersRegex();
}
