using System.Text.Json;

namespace BBT.Workflow.Instances;

/// <summary>
/// The stored forms written by <c>x-encryption</c>:
/// <list type="bullet">
/// <item><c>encrypt</c> → <c>ENCRYPTED:AES256:&lt;keyVersion&gt;:&lt;base64url(version ‖ nonce ‖ ciphertext ‖ tag)&gt;</c>
/// (opened on load for the engine);</item>
/// <item><c>hash</c> → <c>HASHED:SHA256:&lt;hex&gt;</c> / <c>HASHED:SHA512:&lt;hex&gt;</c> (irreversible, the engine sees it too).</item>
/// </list>
/// Both prefixes are reserved: a request may not introduce a string carrying one of them, except by sending back a value
/// already stored under the same rule key (a client that read the form and posts it back), at most as often as it is stored.
/// </summary>
public static class EncryptedValueFormat
{
    /// <summary>Reserved prefix of every stored <c>encrypt</c> token.</summary>
    public const string Prefix = "ENCRYPTED:AES256:";

    /// <summary>Reserved prefix of every stored <c>hash</c> digest.</summary>
    public const string HashPrefix = "HASHED:";

    /// <summary>Digest prefix for SHA-256.</summary>
    public const string Sha256HashPrefix = HashPrefix + "SHA256:";

    /// <summary>Digest prefix for SHA-512.</summary>
    public const string Sha512HashPrefix = HashPrefix + "SHA512:";

    // As they appear inside serialized JSON: a string value that starts with the prefix.
    private const string QuotedPrefix = "\"" + Prefix;
    private const string QuotedHashPrefix = "\"" + HashPrefix;

    /// <summary>True when <paramref name="value"/> is shaped like a stored <c>encrypt</c> token.</summary>
    public static bool IsToken(string? value) =>
        value is not null && value.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>True when <paramref name="value"/> is shaped like a stored <c>hash</c> digest.</summary>
    public static bool IsHashed(string? value) =>
        value is not null && value.StartsWith(HashPrefix, StringComparison.Ordinal);

    /// <summary>True when <paramref name="value"/> carries one of the reserved prefixes.</summary>
    public static bool IsReserved(string? value) => IsToken(value) || IsHashed(value);

    /// <summary>
    /// Cheap pre-check over a serialized document: false means it certainly holds no token, so the caller
    /// can skip parsing it. True only means it might.
    /// </summary>
    public static bool MayContainToken(string? json) =>
        json is not null && json.Contains(QuotedPrefix, StringComparison.Ordinal);

    /// <summary>Cheap pre-check for either reserved prefix.</summary>
    public static bool MayContainReserved(string? json) =>
        json is not null && (json.Contains(QuotedPrefix, StringComparison.Ordinal) ||
                             json.Contains(QuotedHashPrefix, StringComparison.Ordinal));

    /// <summary>
    /// First concrete path of <paramref name="payload"/> (a request body) holding a string with a reserved prefix that is
    /// not an echo of the stored row <paramref name="storedRoot"/>, or null.
    /// <para>
    /// An echo is a value stored under the same rule key — the path without array positions (vnext#1261) — and the body may
    /// carry it at most as many times as the row stores it there. For a path without arrays that is exactly "the value
    /// stored at that path". Inside an array the position may differ: a merge replaces an array whole, so a client that
    /// deletes, inserts or reorders elements sends the others' tokens and digests back at new positions. The cap keeps a
    /// client from multiplying a protected value it cannot read across elements.
    /// </para>
    /// </summary>
    public static string? FindIntroducedToken(JsonElement payload, JsonElement? storedRoot)
    {
        var stored = storedRoot is { } root ? CountReserved(root) : new Dictionary<(string, string), int>(0);
        var sent = new Dictionary<(string, string), int>();
        return Walk(payload, string.Empty, string.Empty);

        string? Walk(JsonElement node, string path, string ruleKey)
        {
            switch (node.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in node.EnumerateObject())
                    {
                        if (Walk(property.Value, InstanceDataPath.Property(path, property.Name),
                                InstanceDataPath.Property(ruleKey, property.Name)) is { } hit)
                            return hit;
                    }
                    return null;

                case JsonValueKind.Array:
                    var index = 0;
                    foreach (var item in node.EnumerateArray())
                    {
                        if (Walk(item, InstanceDataPath.Element(path, index++), ruleKey) is { } hit)
                            return hit;
                    }
                    return null;

                case JsonValueKind.String when IsReserved(node.GetString()):
                    var key = (ruleKey, node.GetString()!);
                    sent[key] = sent.GetValueOrDefault(key) + 1;
                    return sent[key] <= stored.GetValueOrDefault(key) ? null : path;

                default:
                    return null;
            }
        }
    }

    /// <summary>
    /// How many times each reserved value is stored under each rule key of <paramref name="stored"/> (a stored row) — the
    /// echoes a body or a mapping may send back. Skips the walk when the serialized row holds no reserved prefix.
    /// </summary>
    public static Dictionary<(string RuleKey, string Value), int> CountReserved(JsonData stored) =>
        MayContainReserved(stored.Json) ? CountReserved(stored.JsonElement) : new Dictionary<(string, string), int>(0);

    /// <summary>
    /// <see cref="CountReserved(JsonData)"/> over a parsed row, walked without a pre-check (the request side calls it only
    /// for a body that already carries a reserved prefix, so the row nearly always holds one too).
    /// </summary>
    public static Dictionary<(string RuleKey, string Value), int> CountReserved(JsonElement root)
    {
        var counts = new Dictionary<(string, string), int>();
        Count(root, string.Empty);
        return counts;

        void Count(JsonElement node, string ruleKey)
        {
            switch (node.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in node.EnumerateObject())
                        Count(property.Value, InstanceDataPath.Property(ruleKey, property.Name));
                    break;
                case JsonValueKind.Array:
                    foreach (var item in node.EnumerateArray())
                        Count(item, ruleKey);
                    break;
                case JsonValueKind.String when IsReserved(node.GetString()):
                    var key = (ruleKey, node.GetString()!);
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                    break;
                default:
                    // Any other value is no reserved value.
                    break;
            }
        }
    }

    /// <summary>
    /// String value at a concrete path of <paramref name="root"/> (<see cref="InstanceDataPath"/>: dot-joined properties,
    /// <c>[index]</c> for an array element), or null.
    /// </summary>
    public static string? StringAt(JsonElement root, string path)
        => InstanceDataPath.TryResolve(root, path, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
