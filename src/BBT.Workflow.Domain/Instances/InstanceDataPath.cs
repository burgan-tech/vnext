using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BBT.Workflow.Instances;

/// <summary>
/// The concrete path of one value of instance data, the form the <c>x-encryption</c> walkers key their maps with
/// (vnext#1261): properties are dot-joined and an array element is its array's path plus <c>[index]</c> —
/// <c>documents[0].ssn</c>, <c>grid[1][0].cell</c>, <c>phones[2]</c>. A path without arrays is the dot path it always was.
/// <para>
/// Two other forms come from it: the schema's rule key drops the positions (<c>documents.ssn</c>, see
/// <c>ExposurePath</c>), and the binding path the cipher authenticates keeps an empty marker (<c>documents[].ssn</c>,
/// <see cref="Binding"/>), so a token survives a reorder, insert or delete within its array and still cannot be moved to
/// another field. The walkers bind a value outside every array by its concrete path as it is — whatever its property
/// names hold, brackets included — so tokens sealed before stay valid byte for byte.
/// </para>
/// </summary>
public static class InstanceDataPath
{
    /// <summary>The path of property <paramref name="name"/> under <paramref name="path"/>.</summary>
    public static string Property(string path, string name) => path.Length == 0 ? name : $"{path}.{name}";

    /// <summary>The path of element <paramref name="index"/> of the array at <paramref name="path"/>.</summary>
    public static string Element(string path, int index) => $"{path}[{index}]";

    /// <summary>
    /// The binding path the cipher authenticates for a value below an array: every <c>[digits]</c> position of
    /// <paramref name="concretePath"/> as <c>[]</c>. Any other bracket text (a property named <c>a[b]</c>) is kept.
    /// Returns the input itself when it holds no bracket.
    /// </summary>
    public static string Binding(string concretePath)
    {
        if (concretePath.IndexOf('[') < 0)
            return concretePath;

        var builder = new StringBuilder(concretePath.Length);
        var span = concretePath.AsSpan();
        while (span.Length > 0)
        {
            var open = span.IndexOf('[');
            if (open < 0)
            {
                builder.Append(span);
                break;
            }

            builder.Append(span[..open]);
            span = span[open..];
            var close = span.IndexOf(']');
            if (close > 1 && IsDigits(span[1..close]))
            {
                builder.Append("[]");
                span = span[(close + 1)..];
            }
            else
            {
                builder.Append('[');
                span = span[1..];
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// The value at a concrete <paramref name="path"/> of <paramref name="root"/>. Each dot segment is a property name,
    /// optionally followed by <c>[index]</c> parts; a property whose name is the whole segment (<c>a[b]</c>, <c>x[0]</c>)
    /// wins over an index. A position written any other way (<c>documents.0.ssn</c>, <c>documents[].ssn</c>) or out of
    /// range resolves to nothing.
    /// </summary>
    public static bool TryResolve(JsonElement root, string path, out JsonElement value)
    {
        value = default;
        if (string.IsNullOrEmpty(path))
            return false;

        var current = root;
        foreach (var segment in path.Split('.'))
        {
            if (current.ValueKind != JsonValueKind.Object)
                return false;

            if (current.TryGetProperty(segment, out var literal))
            {
                current = literal;
                continue;
            }

            var start = IndexersStart(segment);
            if (start == 0 || start == segment.Length || !current.TryGetProperty(segment.AsSpan(0, start), out current) ||
                !TryIndex(segment.AsSpan(start), ref current))
                return false;
        }

        value = current;
        return true;
    }

    /// <summary>Where the trailing run of well-formed <c>[digits]</c> parts of <paramref name="segment"/> starts.</summary>
    private static int IndexersStart(string segment)
    {
        var start = segment.Length;
        while (start > 0 && segment[start - 1] == ']')
        {
            var open = segment.LastIndexOf('[', start - 1);
            if (open < 0 || !IsDigits(segment.AsSpan(open + 1, start - open - 2)))
                break;
            start = open;
        }

        return start;
    }

    private static bool TryIndex(ReadOnlySpan<char> indexers, ref JsonElement current)
    {
        while (indexers.Length > 0)
        {
            var close = indexers.IndexOf(']');
            if (!int.TryParse(indexers[1..close], NumberStyles.None, CultureInfo.InvariantCulture, out var index) ||
                current.ValueKind != JsonValueKind.Array || index >= current.GetArrayLength())
                return false;

            current = current[index];
            indexers = indexers[(close + 1)..];
        }

        return true;
    }

    private static bool IsDigits(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
            return false;

        foreach (var c in text)
        {
            if (c is < '0' or > '9')
                return false;
        }

        return true;
    }
}
