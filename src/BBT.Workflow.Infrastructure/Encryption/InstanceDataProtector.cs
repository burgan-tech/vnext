using System.Text.Encodings.Web;
using System.Text.Json;
using BBT.Workflow.ExceptionHandling;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BBT.Workflow.Encryption;

/// <summary>
/// Opens and seals the <c>x-encryption</c> values of instance data (singleton), with the instance's own secrets.
/// <list type="bullet">
/// <item><see cref="UnprotectAsync"/> — on demand: decrypts every <c>encrypt</c> token, inside arrays too.
/// Driven by the token prefix, never by the current schema. The secret comes from the in-process cache (a preload at the
/// entry point normally put it there) or, failing that, one EF query on a context of its own; without a secret the tokens
/// stay closed.</item>
/// <item><see cref="SanitizeDelta"/> — write path, before the merge: a delta may only send back a value the head stores
/// under the same rule key (an echoed token becomes the head's plaintext, an echoed digest stays); any other value carrying
/// a reserved prefix is rejected, so nobody can plant a token or a digest or replay one from another field.</item>
/// <item><see cref="ApplyHashes"/> — write path, after the merge and before dedup: <c>hash</c> paths are replaced by their
/// digest. Irreversible; a value that already is a digest is kept.</item>
/// <item><see cref="Protect"/> — write path, after validation: encrypts the <c>encrypt</c> paths. An unchanged value keeps
/// the head's token; a value whose head token cannot be opened is refused rather than written back as if it were
/// plaintext.</item>
/// </list>
/// Every walker descends objects and arrays and carries two paths (vnext#1261): the concrete path
/// (<see cref="InstanceDataPath"/>, <c>documents[0].ssn</c>) keys the token maps, the carry-forward and the echo of a
/// value; the rule key (<c>documents.ssn</c>, no positions) matches the schema's <c>hash</c> / <c>encrypt</c> paths. The
/// cipher authenticates the binding path (<c>documents[].ssn</c>) below an array and the concrete path itself outside every
/// array, so a token sealed before arrays were walked opens byte for byte.
/// </summary>
public sealed class InstanceDataProtector(
    InstanceSecretStore secrets,
    ILogger<InstanceDataProtector>? logger = null) : IInstanceDataProtector
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false,
    };

    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

    /// <summary>The secret store.</summary>
    public InstanceSecretStore Secrets => secrets;

    /// <inheritdoc />
    public async Task<InstanceDataView> UnprotectAsync(
        string? schema, Guid instanceId, JsonData stored, CancellationToken cancellationToken = default)
    {
        if (!EncryptedValueFormat.MayContainToken(stored.Json))
            return InstanceDataView.Of(stored);

        var cached = secrets.TryGetCached(schema, instanceId);
        var view = Open(instanceId, stored, cached ?? await secrets.TryLoadAsync(schema, instanceId, cancellationToken));

        // A cached secret that fails to authenticate a token can only be one left behind by a first write whose
        // transaction rolled back: drop it and read the row that actually committed.
        if (cached is not null && view.Undecryptable.Count > 0)
        {
            secrets.Evict(schema, instanceId);
            view = Open(instanceId, stored, await secrets.TryLoadAsync(schema, instanceId, cancellationToken));
        }

        return view;
    }

    private InstanceDataView Open(Guid instanceId, JsonData stored, InstanceSecretMaterial? secret)
    {
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
        var undecryptable = new HashSet<string>(StringComparer.Ordinal);

        var buffer = new System.Buffers.ArrayBufferWriter<byte>(stored.Json.Length);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            WriteUnprotected(stored.JsonElement, string.Empty, inArray: false, writer, new OpenWalk(instanceId, secret, tokens, undecryptable));
        }

        if (tokens.Count == 0 && undecryptable.Count == 0)
            return InstanceDataView.Of(stored);

        var plain = new JsonData(System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan));
        return new InstanceDataView(plain, tokens, undecryptable);
    }

    /// <summary>
    /// Replaces an echoed token with the head's plaintext, keeps an echoed digest, and rejects every other reserved-prefix
    /// value in <paramref name="delta"/>. Returns <paramref name="delta"/> itself when it holds no reserved prefix.
    /// <para>
    /// <c>ENCRYPTED:</c> is reserved everywhere (decryption is prefix-driven, so a planted token anywhere would be opened).
    /// <c>HASHED:</c> is reserved only on the schema's hash paths (<paramref name="hashPaths"/>): elsewhere it is an
    /// ordinary string — and a legitimate one, since the engine sees digests and a mapping may copy one.
    /// </para>
    /// </summary>
    /// <exception cref="EncryptedValueReservedException">A value carries a reserved prefix and is not the stored one.</exception>
    public JsonData SanitizeDelta(
        Guid instanceId, JsonData delta, JsonData? headStored, InstanceDataView? head,
        IReadOnlyDictionary<string, string>? hashPaths = null)
    {
        if (!EncryptedValueFormat.MayContainReserved(delta.Json))
            return delta;

        var echo = new EchoSource(
            headStored is { } stored ? EncryptedValueFormat.CountReserved(stored) : NoStoredValues,
            head is null ? NoTokens : head.Tokens.GroupBy(t => t.Value, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Key, StringComparer.Ordinal),
            head,
            hashPaths);

        var buffer = new System.Buffers.ArrayBufferWriter<byte>(delta.Json.Length);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            WriteSanitized(delta.JsonElement, string.Empty, string.Empty, writer, instanceId, echo);
        }

        return new JsonData(System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    private static readonly Dictionary<(string RuleKey, string Value), int> NoStoredValues = new(0);
    private static readonly Dictionary<string, string> NoTokens = new(0);

    /// <summary>
    /// What a delta may send back: the reserved values the head stores per rule key, and for each of the head's tokens the
    /// concrete path whose plaintext the echo stands for.
    /// </summary>
    private sealed record EchoSource(
        Dictionary<(string RuleKey, string Value), int> Stored,
        Dictionary<string, string> TokenPaths,
        InstanceDataView? Head,
        IReadOnlyDictionary<string, string>? HashPaths);

    /// <summary>
    /// Replaces every string at a <paramref name="hashPaths"/> path by its digest under the instance salt. A value that
    /// already is a digest (carried unchanged from the head) is kept. Returns <paramref name="content"/> itself when
    /// nothing changed.
    /// </summary>
    public JsonData ApplyHashes(JsonData content, IReadOnlyDictionary<string, string> hashPaths, InstanceSecretMaterial secret)
    {
        if (hashPaths.Count == 0)
            return content;

        var walk = new HashWalk(hashPaths, secret);
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(content.Json.Length * 2);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            WriteHashed(content.JsonElement, string.Empty, writer, walk);
        }

        return walk.Changed ? new JsonData(System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan)) : content;
    }

    /// <summary>
    /// Encrypts the <paramref name="encryptPaths"/> of <paramref name="plain"/> (a merged, hashed, validated document).
    /// Returns the stored form and the view the engine keeps. When there is nothing to encrypt the stored form is
    /// <paramref name="plain"/> itself.
    /// </summary>
    /// <exception cref="EncryptionKeyUnavailableException">
    /// An unchanged value whose head token cannot be opened (writing it back would store the token string as the value).
    /// </exception>
    public (JsonData Stored, InstanceDataView View) Protect(
        Guid instanceId, JsonData plain, IReadOnlySet<string> encryptPaths, InstanceDataView? head, InstanceSecretMaterial secret)
    {
        if (encryptPaths.Count == 0)
            return (plain, InstanceDataView.Of(plain));

        var walk = new ProtectWalk(instanceId, encryptPaths, head, secret, new Dictionary<string, string>(StringComparer.Ordinal));
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(plain.Json.Length * 2);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            WriteProtected(plain.JsonElement, string.Empty, string.Empty, inArray: false, writer, walk);
        }

        if (walk.Tokens.Count == 0)
            return (plain, InstanceDataView.Of(plain));

        var stored = new JsonData(System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan));
        return (stored, new InstanceDataView(plain, walk.Tokens));
    }

    /// <summary><c>DataHash</c> for a row that carries tokens: a keyed digest under the instance key.</summary>
    public static string KeyedDataHash(JsonData plain, InstanceSecretMaterial secret) =>
        AesGcmFieldCipher.KeyedHash(secret.EncryptionKey, plain.NormalizedJson);

    // ── walkers ──────────────────────────────────────────────────────────────

    /// <summary>The cipher's binding of a value: its concrete path outside every array, the position-free form below one.</summary>
    private static string BindingOf(string path, bool inArray) => inArray ? InstanceDataPath.Binding(path) : path;

    /// <summary>What one <see cref="ApplyHashes"/> pass reads, and whether it replaced a value.</summary>
    private sealed record HashWalk(IReadOnlyDictionary<string, string> HashPaths, InstanceSecretMaterial Secret)
    {
        public bool Changed { get; set; }
    }

    /// <summary>What one <see cref="Protect"/> pass reads, and the tokens it wrote, by concrete path.</summary>
    private sealed record ProtectWalk(
        Guid InstanceId, IReadOnlySet<string> EncryptPaths, InstanceDataView? Head, InstanceSecretMaterial Secret,
        Dictionary<string, string> Tokens);

    // ruleKey: the hash paths carry no array positions, so an element is looked up under its array's path.
    private static void WriteHashed(JsonElement node, string ruleKey, Utf8JsonWriter writer, HashWalk walk)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in node.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    WriteHashed(property.Value, InstanceDataPath.Property(ruleKey, property.Name), writer, walk);
                }
                writer.WriteEndObject();
                return;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in node.EnumerateArray())
                    WriteHashed(item, ruleKey, writer, walk);
                writer.WriteEndArray();
                return;

            case JsonValueKind.String when walk.HashPaths.TryGetValue(ruleKey, out var algorithm) &&
                                           !EncryptedValueFormat.IsHashed(node.GetString()):
                writer.WriteStringValue(AesGcmFieldCipher.Hash(walk.Secret.HashSalt, node.GetString()!, algorithm));
                walk.Changed = true;
                return;

            default:
                node.WriteTo(writer);
                return;
        }
    }

    private static void WriteProtected(
        JsonElement node, string path, string ruleKey, bool inArray, Utf8JsonWriter writer, ProtectWalk walk)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in node.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    WriteProtected(property.Value, InstanceDataPath.Property(path, property.Name),
                        InstanceDataPath.Property(ruleKey, property.Name), inArray, writer, walk);
                }
                writer.WriteEndObject();
                return;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                var index = 0;
                foreach (var item in node.EnumerateArray())
                    WriteProtected(item, InstanceDataPath.Element(path, index++), ruleKey, inArray: true, writer, walk);
                writer.WriteEndArray();
                return;

            case JsonValueKind.String when walk.EncryptPaths.Contains(ruleKey):
                var token = TokenFor(walk, path, inArray, node.GetString()!);
                walk.Tokens[path] = token;
                writer.WriteStringValue(token);
                return;

            default:
                node.WriteTo(writer);
                return;
        }
    }

    private static string TokenFor(ProtectWalk walk, string path, bool inArray, string value)
    {
        if (walk.Head is { } head)
        {
            var headValue = EncryptedValueFormat.StringAt(head.Plain.JsonElement, path);
            if (headValue is not null && string.Equals(headValue, value, StringComparison.Ordinal))
            {
                if (head.Tokens.TryGetValue(path, out var carried))
                    return carried;

                // The head holds this very string as an unopenable token: it is not a value.
                if (head.Undecryptable.Contains(path))
                    throw new EncryptionKeyUnavailableException(walk.InstanceId, path);
            }
        }

        // Never seal a token. A token string here is one the head could not open, echoed at another position of its
        // array (the sanitizer keeps an unopenable echo as it is): its key is the missing piece, as above. Sealing it
        // would store the token string as the value.
        if (EncryptedValueFormat.IsToken(value))
            throw new EncryptionKeyUnavailableException(walk.InstanceId, path);

        return AesGcmFieldCipher.Encrypt(walk.Secret.EncryptionKey, walk.InstanceId, BindingOf(path, inArray), value);
    }

    /// <summary>What one <see cref="Open"/> pass collects.</summary>
    private sealed record OpenWalk(
        Guid InstanceId, InstanceSecretMaterial? Secret, Dictionary<string, string> Tokens, HashSet<string> Undecryptable);

    private void WriteUnprotected(JsonElement node, string path, bool inArray, Utf8JsonWriter writer, OpenWalk walk)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in node.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    WriteUnprotected(property.Value, InstanceDataPath.Property(path, property.Name), inArray, writer, walk);
                }
                writer.WriteEndObject();
                return;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                var index = 0;
                foreach (var item in node.EnumerateArray())
                    WriteUnprotected(item, InstanceDataPath.Element(path, index++), inArray: true, writer, walk);
                writer.WriteEndArray();
                return;

            case JsonValueKind.String when path.Length > 0 && EncryptedValueFormat.IsToken(node.GetString()):
                var value = node.GetString()!;
                var plaintext = string.Empty;
                var failure = walk.Secret is null
                    ? TokenFailure.UnknownKey
                    : AesGcmFieldCipher.TryDecrypt(value, walk.Secret.EncryptionKey, walk.InstanceId, BindingOf(path, inArray), out plaintext);

                if (failure == TokenFailure.None)
                {
                    walk.Tokens[path] = value;
                    writer.WriteStringValue(plaintext);
                }
                else
                {
                    walk.Undecryptable.Add(path);
                    _logger.EncryptedValueUndecryptable(walk.InstanceId, path, AesGcmFieldCipher.KeyVersion, failure.ToString());
                    writer.WriteStringValue(value);
                }
                return;

            default:
                node.WriteTo(writer);
                return;
        }
    }

    /// <summary>
    /// <paramref name="path"/> is the delta's concrete path, <paramref name="ruleKey"/> the same without array positions.
    /// <c>ENCRYPTED:</c> is reserved everywhere, <c>HASHED:</c> only on a hash rule key (inside arrays too, so no digest can
    /// be planted); elsewhere a digest is an ordinary value, e.g. a mapping copying a hashed field.
    /// </summary>
    private void WriteSanitized(
        JsonElement node,
        string path,
        string ruleKey,
        Utf8JsonWriter writer,
        Guid instanceId,
        EchoSource echo)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in node.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    WriteSanitized(property.Value, InstanceDataPath.Property(path, property.Name),
                        InstanceDataPath.Property(ruleKey, property.Name), writer, instanceId, echo);
                }
                writer.WriteEndObject();
                return;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                var index = 0;
                foreach (var item in node.EnumerateArray())
                    WriteSanitized(item, InstanceDataPath.Element(path, index++), ruleKey, writer, instanceId, echo);
                writer.WriteEndArray();
                return;

            case JsonValueKind.String when node.GetString() is { } value && IsReservedAt(value, ruleKey, echo):
                WriteEcho(value, path, ruleKey, writer, instanceId, echo);
                return;

            default:
                node.WriteTo(writer);
                return;
        }
    }

    private static bool IsReservedAt(string value, string ruleKey, EchoSource echo) =>
        EncryptedValueFormat.IsToken(value) ||
        (EncryptedValueFormat.IsHashed(value) && echo.HashPaths is not null && echo.HashPaths.ContainsKey(ruleKey));

    /// <summary>
    /// A reserved <paramref name="value"/> is an echo when the head stores it under the same rule key — at the same
    /// position or, inside an array, at another one (a merge replaces an array whole, so a mapping that edits one element
    /// sends the others back, possibly shifted). Unlike a request body (<see cref="EncryptedValueFormat.FindIntroducedToken"/>)
    /// a delta has no per-value cap: it comes from flow code, which reads the plaintext anyway, and a copied echo is sealed
    /// again with a token of its own.
    /// </summary>
    private void WriteEcho(string value, string path, string ruleKey, Utf8JsonWriter writer, Guid instanceId, EchoSource echo)
    {
        if (!echo.Stored.ContainsKey((ruleKey, value)))
        {
            _logger.EncryptedValueRejectedOnWrite(instanceId, path);
            throw new EncryptedValueReservedException(path);
        }

        // An echoed digest is the stored value itself.
        if (EncryptedValueFormat.IsHashed(value))
        {
            writer.WriteStringValue(value);
            return;
        }

        // An echoed token is a no-op: put the plaintext back so the merge sees "unchanged" and the funnel carries the
        // token forward. An unopenable one is kept (the funnel refuses to write it).
        var plain = echo.Head is not null && echo.TokenPaths.TryGetValue(value, out var storedAt)
            ? EncryptedValueFormat.StringAt(echo.Head.Plain.JsonElement, storedAt)
            : null;
        writer.WriteStringValue(plain ?? value);
    }

    /// <summary>String value at a concrete path of <paramref name="root"/>, or null.</summary>
    internal static string? TryGetString(JsonElement root, string path) => EncryptedValueFormat.StringAt(root, path);
}
