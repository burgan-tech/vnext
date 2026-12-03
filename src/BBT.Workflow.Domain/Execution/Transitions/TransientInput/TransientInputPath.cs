namespace BBT.Workflow.Execution;

/// <summary>
/// The path grammar of a transition's <c>transientInput</c> declaration (vnext#1237): a dot-separated path of object member
/// names into the request attributes, e.g. <c>password</c> or <c>card.cvv</c>. Arrays, wildcards and empty segments are
/// not part of the grammar — a declared field is one string at one place.
/// </summary>
public static class TransientInputPath
{
    /// <summary>The segment separator.</summary>
    public const char Separator = '.';

    private static readonly char[] Forbidden = ['[', ']', '*'];

    /// <summary>
    /// Splits <paramref name="path"/> into its member names. Returns false with a reason when the path is empty, has an
    /// empty segment, a segment with surrounding whitespace, or an array/wildcard character.
    /// </summary>
    /// <param name="path">The declared path.</param>
    /// <param name="segments">The member names, root first; empty when the path is invalid.</param>
    /// <param name="error">Why the path is invalid; null when it is valid.</param>
    public static bool TryParse(string? path, out string[] segments, out string? error)
    {
        segments = [];
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "a path must not be empty";
            return false;
        }

        if (path.IndexOfAny(Forbidden) >= 0)
        {
            error = $"'{path}' contains an array or wildcard segment; only object member paths are supported";
            return false;
        }

        var parts = path.Split(Separator);
        foreach (var part in parts)
        {
            if (part.Length == 0)
            {
                error = $"'{path}' has an empty segment";
                return false;
            }

            if (part.Trim().Length != part.Length)
            {
                error = $"'{path}' has a segment with leading or trailing whitespace";
                return false;
            }
        }

        segments = parts;
        error = null;
        return true;
    }

    /// <summary>True when <paramref name="ancestor"/> is a strict path prefix of <paramref name="path"/> (<c>card</c> of <c>card.cvv</c>).</summary>
    public static bool IsAncestorOf(string ancestor, string path)
        => path.Length > ancestor.Length
           && path.StartsWith(ancestor, StringComparison.Ordinal)
           && path[ancestor.Length] == Separator;
}
