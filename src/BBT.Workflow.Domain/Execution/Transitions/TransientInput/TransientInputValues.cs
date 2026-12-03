using System.Text.Json;
using System.Text.Json.Serialization;

namespace BBT.Workflow.Execution;

/// <summary>
/// The values a transition declared as <c>transientInput</c> (vnext#1237), taken out of the request at intake. This is the
/// only place they exist for the rest of the request: the request body, the hop's data, the raw body, the transition
/// record, instance data, job and event payloads never hold them.
/// <para>
/// Readable through <c>context.TransientInput</c> in the transition's own data mapping and in the input mappings of its
/// onExecute tasks, for that hop only. Elsewhere scripts see <see cref="Empty"/>.
/// </para>
/// <para>
/// It cannot be serialized: <see cref="System.Text.Json"/> throws, its public members carry no value, and
/// <see cref="ToString"/> prints only the number of fields — never a value or its length.
/// </para>
/// </summary>
[JsonConverter(typeof(TransientInputValuesJsonConverter))]
public sealed class TransientInputValues
{
    /// <summary>No transient input: what a script sees outside the declaring transition's own mapping and onExecute inputs.</summary>
    public static readonly TransientInputValues Empty = new(new Dictionary<string, string>(StringComparer.Ordinal), frozen: true);

    private readonly Dictionary<string, string> _values;
    private readonly bool _frozen;

    /// <summary>Creates the holder over the extracted values, keyed by declared path.</summary>
    /// <param name="values">Declared path → value.</param>
    public TransientInputValues(IReadOnlyDictionary<string, string> values)
        : this(new Dictionary<string, string>(values, StringComparer.Ordinal), frozen: false)
    {
    }

    private TransientInputValues(Dictionary<string, string> values, bool frozen)
    {
        _values = values;
        _frozen = frozen;
    }

    /// <summary>How many declared fields the request carried.</summary>
    public int Count => _values.Count;

    /// <summary>The declared paths the request carried a value for (names, never values).</summary>
    public IReadOnlyCollection<string> Paths => _values.Keys;

    /// <summary>True when the request carried a value at <paramref name="path"/> (a declared path, e.g. <c>card.cvv</c>).</summary>
    public bool Has(string path) => _values.ContainsKey(path);

    /// <summary>The value at <paramref name="path"/>, or null when the request did not carry one.</summary>
    public string? GetString(string path) => _values.GetValueOrDefault(path);

    /// <summary>Reads the value at <paramref name="path"/>.</summary>
    public bool TryGetString(string path, out string? value)
    {
        var found = _values.TryGetValue(path, out var stored);
        value = stored;
        return found;
    }

    /// <summary>
    /// Drops every value. Called when the declaring hop ends, so a reference kept by mistake (a captured context, a
    /// closure) holds nothing afterwards.
    /// </summary>
    public void Clear()
    {
        if (!_frozen)
            _values.Clear();
    }

    /// <summary>The number of fields only — never a value or a length.</summary>
    public override string ToString() => $"[transient input: {_values.Count} field(s)]";
}

/// <summary>
/// Refuses to serialize or deserialize <see cref="TransientInputValues"/>: a payload, event or record that tried to carry
/// the holder fails loudly instead of storing the values.
/// </summary>
public sealed class TransientInputValuesJsonConverter : JsonConverter<TransientInputValues>
{
    /// <inheritdoc />
    public override TransientInputValues Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => throw new NotSupportedException("Transient input is never deserialized.");

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, TransientInputValues value, JsonSerializerOptions options)
        => throw new NotSupportedException("Transient input is never serialized (vnext#1237).");
}
