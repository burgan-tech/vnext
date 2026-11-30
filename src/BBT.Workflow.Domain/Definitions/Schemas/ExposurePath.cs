namespace BBT.Workflow.Definitions.Schemas;

/// <summary>
/// The rule-key form of a data path (vnext#1261). Exposure rules (<see cref="SchemaExposureMetadata"/>) are keyed
/// without array positions — an element's property sits under the array's own path — so a path that addresses an
/// element names the same rule: <c>documents.0.ssn</c> (a dot path Postgres <c>#&gt;&gt;</c> indexes into the array
/// with) and <c>documents[0].ssn</c> both read as <c>documents.ssn</c>.
/// </summary>
public static class ExposurePath
{
    /// <summary>
    /// Drops every all-digit dot segment and every <c>[…]</c> indexer. A property whose name is all digits is dropped
    /// too, so callers check the path as given AND in this form (<see cref="Forms"/>): a refusal can only widen.
    /// </summary>
    /// <param name="path">A dot-separated data path.</param>
    /// <returns>The rule key; the input itself when it holds no position.</returns>
    public static string ToRuleKey(string path)
    {
        if (string.IsNullOrEmpty(path) || !MayHoldPosition(path))
            return path;

        var kept = new List<string>();
        foreach (var segment in path.Split('.'))
        {
            var bracket = segment.IndexOf('[');
            var name = bracket < 0 ? segment : segment[..bracket];
            if (name.Length > 0 && !IsAllDigits(name))
                kept.Add(name);
        }

        return string.Join('.', kept);
    }

    /// <summary>The path as given and, when it differs, its rule key.</summary>
    /// <param name="path">A dot-separated data path.</param>
    public static IEnumerable<string> Forms(string path)
    {
        yield return path;
        var key = ToRuleKey(path);
        if (!string.Equals(key, path, StringComparison.Ordinal))
            yield return key;
    }

    /// <summary>True when <paramref name="field"/> equals <paramref name="rulePath"/>, sits under it, or is an ancestor of it.</summary>
    /// <param name="field">A data path in rule-key form.</param>
    /// <param name="rulePath">A rule key.</param>
    public static bool IsRelated(string field, string rulePath)
        => field.Equals(rulePath, StringComparison.Ordinal) ||
           field.StartsWith(rulePath + ".", StringComparison.Ordinal) ||
           rulePath.StartsWith(field + ".", StringComparison.Ordinal);

    private static bool MayHoldPosition(string path)
    {
        if (path.Contains('['))
            return true;

        foreach (var segment in path.Split('.'))
        {
            if (IsAllDigits(segment))
                return true;
        }

        return false;
    }

    private static bool IsAllDigits(string segment)
    {
        if (segment.Length == 0)
            return false;

        foreach (var c in segment)
        {
            if (c is < '0' or > '9')
                return false;
        }

        return true;
    }
}
