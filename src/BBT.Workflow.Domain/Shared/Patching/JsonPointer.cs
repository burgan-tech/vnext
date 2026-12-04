using System.Text;

namespace BBT.Workflow.Shared.Patching;

/// <summary>
/// An RFC 6901 JSON Pointer such as <c>/documents/0/name</c>: a <c>/</c> before every segment, <c>~1</c> for a <c>/</c>
/// and <c>~0</c> for a <c>~</c> inside a segment. <c>""</c> is the whole document.
/// </summary>
public sealed class JsonPointer
{
    private JsonPointer(string text, IReadOnlyList<string> segments)
    {
        Text = text;
        Segments = segments;
    }

    /// <summary>The pointer as written, escapes kept; what error bodies show.</summary>
    public string Text { get; }

    /// <summary>The segments, unescaped (<c>~1</c> to <c>/</c> first, then <c>~0</c> to <c>~</c>, as RFC 6901 §4 orders it).</summary>
    public IReadOnlyList<string> Segments { get; }

    /// <summary>True for <c>""</c>, the whole document.</summary>
    public bool IsRoot => Segments.Count == 0;

    /// <summary>
    /// Reads <paramref name="text"/> as a JSON Pointer within <paramref name="limits"/>. Returns the pointer, or the code
    /// that refused it (<see cref="JsonPatchErrorCode.InvalidPointer"/>, <see cref="JsonPatchErrorCode.PointerTooLong"/>,
    /// <see cref="JsonPatchErrorCode.PointerTooDeep"/>).
    /// </summary>
    public static (JsonPointer? Pointer, JsonPatchErrorCode? Error) Parse(string text, JsonPatchLimits limits)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(limits);

        if (Encoding.UTF8.GetByteCount(text) > limits.MaxPointerBytes)
            return (null, JsonPatchErrorCode.PointerTooLong);
        if (text.Length == 0)
            return (new JsonPointer(text, []), null);
        if (text[0] != '/')
            return (null, JsonPatchErrorCode.InvalidPointer);

        var raw = text[1..].Split('/');
        if (raw.Length > limits.MaxPointerSegments)
            return (null, JsonPatchErrorCode.PointerTooDeep);

        var segments = new string[raw.Length];
        for (var i = 0; i < raw.Length; i++)
        {
            if (Unescape(raw[i]) is not { } segment)
                return (null, JsonPatchErrorCode.InvalidPointer);
            segments[i] = segment;
        }

        return (new JsonPointer(text, segments), null);
    }

    /// <summary>
    /// The position a segment names in an array: <c>0</c>, or a digit 1–9 followed by digits (RFC 6901 §4 — no leading
    /// zeros, no sign). False for anything else, <c>-</c> included.
    /// </summary>
    internal static bool TryGetArrayIndex(string segment, out int index)
    {
        index = 0;
        if (segment.Length == 0 || (segment.Length > 1 && segment[0] == '0'))
            return false;

        foreach (var c in segment)
        {
            if (c is < '0' or > '9')
                return false;
            var next = index * 10L + (c - '0');
            if (next > int.MaxValue)
                return false;
            index = (int)next;
        }

        return true;
    }

    private static string? Unescape(string segment)
    {
        if (!segment.Contains('~'))
            return segment;

        var builder = new StringBuilder(segment.Length);
        for (var i = 0; i < segment.Length; i++)
        {
            if (segment[i] != '~')
            {
                builder.Append(segment[i]);
                continue;
            }

            if (i + 1 >= segment.Length)
                return null;

            // Decoding one escape at a time is the same as RFC 6901's "~1 first, then ~0": "~01" stays "~1".
            switch (segment[++i])
            {
                case '0':
                    builder.Append('~');
                    break;
                case '1':
                    builder.Append('/');
                    break;
                default:
                    return null;
            }
        }

        return builder.ToString();
    }
}
