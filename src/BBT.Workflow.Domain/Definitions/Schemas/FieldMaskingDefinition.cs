using System.Text.Json;

namespace BBT.Workflow.Definitions.Schemas;

/// <summary>A publish-time finding, tagged with the keyword it belongs to (<c>x-roles</c>, <c>x-masking</c> or <c>x-encryption</c>).</summary>
/// <param name="Keyword">The vocabulary keyword the finding is reported under.</param>
/// <param name="Message">Human-readable message naming the property path.</param>
/// <param name="IsWarning">
/// True for a finding that does not fail the publish: an <c>x-roles</c> placed where the runtime never reads it. Such a
/// declaration was always accepted and silently ignored; it is reported, not refused, so no schema that published before
/// stops publishing (vnext#1261).
/// </param>
public sealed record FieldExposureError(string Keyword, string Message, bool IsWarning = false);

/// <summary>
/// Publish-time rules for the field-exposure transforms — <c>x-masking</c> and <c>x-encryption</c> — and for where
/// <c>x-roles</c> may be declared. Everything the runtime relies on when it transforms or hides a value is enforced
/// here, once, so the read path can stay lenient (see <see cref="SchemaRolesParser"/>).
/// <para><b>Placement, all three keywords</b> (vnext#1261): a property reachable through nested <c>properties</c> and
/// object-form <c>items</c>, at any depth — an array adds no segment, so an element's property is the array's path plus
/// its name. Under <c>$defs</c>/<c>$ref</c>, combinators, conditionals, <c>additionalProperties</c>,
/// <c>patternProperties</c>, <c>prefixItems</c> or a tuple <c>items</c> a keyword would be silently ignored, so it is
/// rejected — for <c>x-roles</c> as a warning, since it always published. <c>x-roles</c> on an <c>items</c> schema itself
/// and two declarations that land on one runtime path are reported too, and a transform inside items may not sit below an ancestor
/// that declares a filter keyword (a containment filter matches element fields).</para>
/// <para><b>Shared by <c>x-masking</c> and <c>x-encryption</c> of type <c>hash</c> / <c>encrypt</c></b>:</para>
/// <list type="bullet">
/// <item>Any schema component type. The transforms take effect only where the schema is a workflow's data
/// (master) schema — the one <c>workflow.schema</c> references — because that is the schema the read path
/// resolves; elsewhere (a transition input schema) the declaration is inert. The component's
/// <c>attributes.type</c> is deliberately NOT checked: domains publish their data schemas as <c>workflow</c>,
/// <c>schema</c> or <c>master</c>, and gating on one spelling (as <c>x-indexed</c> does) would reject them.</item>
/// <item>Only on a reachable property (see Placement above), never the root.</item>
/// <item>Only on <c>type: "string"</c> (optionally with <c>"null"</c>): the output is a string.</item>
/// <item>Not together with <c>x-filterOperators</c>, <c>x-sortable</c> or <c>x-indexed</c> — list filters,
/// sorting and attribute indexes run on the stored value in SQL, so the field would stay probeable through
/// them (and an encrypted field holds ciphertext there).</item>
/// <item><c>roles</c> is an allow-only exemption list: a matching caller sees the raw value, everyone else — a typo,
/// a role added later in the identity provider, no roles at all — sees it transformed (fail closed). A <c>deny</c>
/// entry is rejected. <c>hash</c> takes no <c>roles</c>: it is applied on write and cannot be undone.</item>
/// </list>
/// <para><c>x-masking</c> additionally: <c>operator</c> is <c>mask</c> or <c>replace</c> with that operator's
/// parameters only, and it may not sit next to an active <c>x-encryption</c> (type other than <c>none</c>).</para>
/// <para><c>x-encryption</c>: an object whose <c>type</c> is exactly <c>none</c>, <c>hash</c> or <c>encrypt</c>
/// (lower case — the read path tolerates case, publish does not). <c>persisted</c> and <c>transport</c> were
/// never enforced and are removed in favour of <c>encrypt</c> (see vnext-meta <c>deprecations.json</c>).
/// <c>hash</c> takes <c>params.algorithm</c> only; <c>encrypt</c> takes no params (algorithm fixed, key from host
/// configuration). Salts and keys are never schema content. Whether the host can actually encrypt (an active
/// key) is checked by the application-layer validator.</para>
/// <para><c>x-encryption.source</c> says WHO encrypts: <c>runtime</c> (the default when absent) is the at-rest rule
/// above; <c>client</c> is an in-transit declaration the client honours — it seals the value to the recipient's public
/// key before the request leaves. The runtime does nothing with a <c>client</c> rule (no write-time encryption, no read
/// transform, no filter refusal) on any schema, the master included; here it only checks the members (<c>key</c> and
/// <c>algorithm</c> required, the at-rest members refused).</para>
/// </summary>
public static class FieldMaskingDefinition
{
    private const string Masking = SchemaRolesParser.MaskingKey;
    private const string Encryption = SchemaRolesParser.EncryptionKey;
    private const string RolesKey = SchemaRolesParser.RolesKey;
    private const string ItemsKey = "items";
    private static readonly HashSet<string> MaskParams = new(StringComparer.Ordinal) { "maskingChar", "keepFirst", "keepLast" };
    private static readonly HashSet<string> ReplaceParams = new(StringComparer.Ordinal) { "value" };
    private static readonly HashSet<string> MaskingKeys = new(StringComparer.Ordinal) { "operator", "params", "roles" };
    private static readonly HashSet<string> EncryptionKeys = new(StringComparer.Ordinal)
        { SourceKey, "type", "params", "roles", "purpose", "redactInLogs", "retentionDays" };
    private static readonly HashSet<string> ClientEncryptionKeys = new(StringComparer.Ordinal)
        { SourceKey, "key", "algorithm", "into", "encoding", "nonce", "envelope", "purpose" };
    private static readonly HashSet<string> ClientAlgorithms = new(StringComparer.Ordinal)
        { "HPKE-P256-SHA256-AES128GCM", "RSA-OAEP-256" };
    private static readonly HashSet<string> ClientEncodings = new(StringComparer.Ordinal) { "base64", "base64url" };
    private const string SourceKey = "source";

    /// <summary><c>x-encryption.source</c> of the at-rest rule the runtime applies (the default when absent).</summary>
    public const string RuntimeSource = "runtime";

    /// <summary><c>x-encryption.source</c> of an in-transit rule the client applies; the runtime ignores it.</summary>
    public const string ClientSource = "client";
    private const string NoneType = "none";
    private static readonly string[] HashIncompatibleKeywords =
        ["pattern", "format", "minLength", "maxLength", "enum", "const"];

    /// <summary>Validates every <c>x-masking</c> and <c>x-encryption</c> declaration in <paramref name="root"/>.</summary>
    /// <param name="root">The schema document (<c>attributes.schema</c>).</param>
    /// <param name="schemaType">The component's <c>attributes.type</c>. Not used for gating (see the type summary); kept so callers do not change.</param>
    /// <returns>One error per violation, each naming the property path; empty when valid.</returns>
    public static IReadOnlyList<FieldExposureError> Validate(JsonElement root, string? schemaType)
    {
        var errors = new List<FieldExposureError>();
        if (root.ValueKind != JsonValueKind.Object)
            return errors;

        Visit(root, Placement.Root, new ValidationWalk(
            errors, new Dictionary<string, string>(StringComparer.Ordinal), new Dictionary<string, string>(StringComparer.Ordinal)));
        return errors;
    }

    /// <summary>
    /// True when the <c>x-encryption</c> declaration is a client-sourced (in-transit) rule. Exact, case-sensitive match:
    /// any other spelling stays a runtime rule, so a misspelled source fails closed into the at-rest path.
    /// </summary>
    public static bool IsClientSourced(JsonElement encryption)
        => encryption.ValueKind == JsonValueKind.Object &&
           encryption.TryGetProperty(SourceKey, out var source) &&
           source.ValueKind == JsonValueKind.String &&
           source.GetString() == ClientSource;

    /// <summary>
    /// Where a schema node sits. <paramref name="Display"/> names it in messages, an array level as <c>[]</c>
    /// (<c>documents[].ssn</c>); the rule key the runtime uses (<see cref="SchemaRolesParser"/>) is the same path without
    /// the markers. <paramref name="FilteredAncestor"/> is the nearest ancestor that declares a filter keyword.
    /// </summary>
    private sealed record Placement(
        string Path,
        string Display,
        bool Reachable,
        bool InArray,
        bool IsItemsSchema,
        string? FilteredAncestor)
    {
        public static readonly Placement Root = new(string.Empty, string.Empty, true, false, false, null);

        public Placement Unreachable() => this with { Reachable = false, IsItemsSchema = false };
    }

    /// <summary>Errors plus the rule keys already declared, so two declarations on one key are caught.</summary>
    private sealed record ValidationWalk(
        List<FieldExposureError> Errors,
        Dictionary<string, string> RoleKeys,
        Dictionary<string, string> TransformKeys);

    private static void Visit(JsonElement node, Placement at, ValidationWalk walk)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in node.EnumerateArray())
                Visit(child, at.Unreachable(), walk);
            return;
        }

        if (node.ValueKind != JsonValueKind.Object)
            return;

        ValidateNodeKeywords(node, at, walk);
        VisitChildren(node, at, walk);
    }

    /// <summary>The three keywords this node itself declares, and the rule key its transform claims.</summary>
    private static void ValidateNodeKeywords(JsonElement node, Placement at, ValidationWalk walk)
    {
        var errors = walk.Errors;
        if (node.TryGetProperty(RolesKey, out var roles))
            ValidateRolesPlacement(roles, at, walk);

        var hasTransform = false;
        if (node.TryGetProperty(Masking, out var masking))
        {
            ValidateMasking(node, masking, at, errors);
            hasTransform = true;
        }

        if (node.TryGetProperty(Encryption, out var encryption))
        {
            if (IsClientSourced(encryption))
                ValidateClientEncryption(encryption, at.Display, errors);
            else
                ValidateEncryption(node, encryption, at, errors);

            hasTransform |= IsActiveEncryption(encryption);
        }

        if (hasTransform && at.Reachable && at.Path.Length > 0)
            ClaimKey(walk.TransformKeys, at, Masking + " / " + Encryption, walk);
    }

    private static void VisitChildren(JsonElement node, Placement at, ValidationWalk walk)
    {
        var filteredAncestor = at.FilteredAncestor ?? (DeclaresFilterKeyword(node) ? at.Display : null);
        foreach (var property in node.EnumerateObject())
        {
            if (property.Name == "properties" && property.Value.ValueKind == JsonValueKind.Object)
                VisitProperties(property.Value, at, filteredAncestor, walk);
            else if (property.Name == ItemsKey && property.Value.ValueKind == JsonValueKind.Object && at.Path.Length > 0)
                // An array's elements, at the array's own path (vnext#1261): reachable whenever the array is.
                Visit(property.Value, at with
                {
                    Display = at.Display + "[]", InArray = true, IsItemsSchema = true, FilteredAncestor = filteredAncestor
                }, walk);
            else if (IsSubschema(property))
                VisitUnreachable(property, at, walk);
        }
    }

    private static void VisitProperties(JsonElement properties, Placement at, string? filteredAncestor, ValidationWalk walk)
    {
        foreach (var child in properties.EnumerateObject())
        {
            var childPath = at.Path.Length == 0 ? child.Name : $"{at.Path}.{child.Name}";
            var childDisplay = at.Display.Length == 0 ? child.Name : $"{at.Display}.{child.Name}";
            Visit(child.Value, at with
            {
                Path = childPath, Display = childDisplay, IsItemsSchema = false, FilteredAncestor = filteredAncestor
            }, walk);
        }
    }

    private static bool IsSubschema(JsonProperty property)
        => property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array &&
           !property.Name.StartsWith("x-", StringComparison.Ordinal) &&
           property.Name is not ("default" or "examples" or "enum" or "const");

    /// <summary>
    /// prefixItems, a tuple items, $defs, definitions, combinators, conditionals, additionalProperties,
    /// patternProperties, …: the read path never resolves a path through them, so a keyword there is rejected.
    /// </summary>
    private static void VisitUnreachable(JsonProperty property, Placement at, ValidationWalk walk)
    {
        if (property.Name is "$defs" or "definitions" or "patternProperties" or "dependentSchemas" &&
            property.Value.ValueKind == JsonValueKind.Object)
        {
            foreach (var child in property.Value.EnumerateObject())
                Visit(child.Value, at.Unreachable(), walk);
        }
        else
        {
            Visit(property.Value, at.Unreachable(), walk);
        }
    }

    // ── x-roles placement ────────────────────────────────────────────────────

    /// <summary>
    /// <c>x-roles</c> takes effect only where the runtime resolves a path. Anywhere else it would be published and
    /// silently ignored — the field served to every caller (vnext#1261) — so it is rejected instead. Its grants are
    /// checked by the application-layer validator (<see cref="SchemaRolesParser.EnumerateRoleArrays"/>).
    /// </summary>
    private static void ValidateRolesPlacement(JsonElement roles, Placement at, ValidationWalk walk)
    {
        if (at.Path.Length == 0)
            return;

        // Warnings, not errors: every placement below published (and was ignored) before vnext#1261.
        void Error(string message) =>
            walk.Errors.Add(new FieldExposureError(RolesKey, $"Field '{Where(at.Display)}': {message}", IsWarning: true));

        if (!at.Reachable)
        {
            Error("x-roles is only applied on properties reachable through nested 'properties' and object 'items'; " +
                  "under $defs/$ref, combinators, conditional schemas, additionalProperties, patternProperties, " +
                  "prefixItems or a tuple 'items' it would be ignored and the field served to every caller.");
            return;
        }

        if (at.IsItemsSchema)
        {
            Error($"x-roles cannot be declared on an array's 'items' schema. Declare it on the array property " +
                  $"('{at.Display[..^2]}') to hide the array, or on an item property to hide that field in every element.");
            return;
        }

        if (roles.ValueKind != JsonValueKind.Array)
        {
            Error("x-roles must be an array of grants.");
            return;
        }

        ClaimKey(walk.RoleKeys, at, RolesKey, walk);
    }

    /// <summary>
    /// A rule key names one property. An array adds no segment, so a node that declares both <c>properties</c> and
    /// <c>items</c> (<c>type: ["object", "array"]</c>) can map two declarations onto one key; the runtime would keep
    /// only one of them.
    /// </summary>
    private static void ClaimKey(Dictionary<string, string> keys, Placement at, string keyword, ValidationWalk walk)
    {
        if (keys.TryGetValue(at.Path, out var first))
        {
            // Only a node that is both an object and an array can land two declarations on one key. For x-roles that shape
            // published before vnext#1261 (the items side was ignored), so it is a warning; a transform there is new.
            var isRoles = keyword.StartsWith(RolesKey, StringComparison.Ordinal);
            if (!string.Equals(first, at.Display, StringComparison.Ordinal))
                walk.Errors.Add(new FieldExposureError(isRoles ? RolesKey : Masking,
                    $"Field '{Where(at.Display)}': {keyword} is also declared at '{first}', which is the same path at runtime " +
                    "(an array level adds no segment); declare it once.", IsWarning: isRoles));
            return;
        }

        keys[at.Path] = at.Display;
    }

    private static bool DeclaresFilterKeyword(JsonElement node)
        => (node.TryGetProperty("x-filterOperators", out var ops) && ops.ValueKind == JsonValueKind.Array && ops.GetArrayLength() > 0) ||
           (node.TryGetProperty("x-sortable", out var sortable) && sortable.ValueKind == JsonValueKind.True) ||
           (node.TryGetProperty("x-indexed", out var indexed) && indexed.ValueKind == JsonValueKind.True);

    // ── x-masking ────────────────────────────────────────────────────────────

    private static void ValidateMasking(
        JsonElement property, JsonElement masking, Placement at, List<FieldExposureError> errors)
    {
        var where = Where(at.Display);
        void Error(string message) => errors.Add(new FieldExposureError(Masking, $"Field '{where}': {message}"));

        if (!ValidatePlacement(property, at, Masking, Error))
            return;

        if (property.TryGetProperty(Encryption, out var encryption) && IsActiveEncryption(encryption))
            Error("x-masking cannot be combined with an active x-encryption (type other than 'none'); declare one transform per field.");

        if (masking.ValueKind != JsonValueKind.Object)
        {
            Error("x-masking must be an object.");
            return;
        }

        foreach (var key in masking.EnumerateObject())
        {
            if (!MaskingKeys.Contains(key.Name))
                Error($"x-masking does not support '{key.Name}'. Allowed: operator, params, roles.");
        }

        var op = masking.TryGetProperty("operator", out var opElement) && opElement.ValueKind == JsonValueKind.String
            ? opElement.GetString()
            : null;

        switch (op)
        {
            case FieldMaskRule.MaskOperator:
                ValidateMaskingParams(masking, MaskParams, Error, requireValue: false);
                break;
            case FieldMaskRule.ReplaceOperator:
                ValidateMaskingParams(masking, ReplaceParams, Error, requireValue: true);
                break;
            default:
                Error("x-masking.operator must be 'mask' or 'replace'.");
                break;
        }

        ValidateExemptRoles(masking, Masking, Error);
    }

    private static void ValidateMaskingParams(
        JsonElement masking, HashSet<string> allowed, Action<string> error, bool requireValue)
    {
        if (!masking.TryGetProperty("params", out var parameters))
        {
            if (requireValue)
                error("x-masking operator 'replace' requires params.value.");
            return;
        }

        if (parameters.ValueKind != JsonValueKind.Object)
        {
            error("x-masking.params must be an object.");
            return;
        }

        foreach (var param in parameters.EnumerateObject())
        {
            if (!allowed.Contains(param.Name))
            {
                error($"x-masking.params.{param.Name} is not a parameter of this operator.");
                continue;
            }

            switch (param.Name)
            {
                case "maskingChar":
                    if (param.Value.ValueKind != JsonValueKind.String || param.Value.GetString()!.Length != 1)
                        error("x-masking.params.maskingChar must be a single character.");
                    break;
                case "keepFirst" or "keepLast":
                    if (param.Value.ValueKind != JsonValueKind.Number || !param.Value.TryGetInt32(out var n) || n < 0)
                        error($"x-masking.params.{param.Name} must be a non-negative integer.");
                    break;
                case "value":
                    if (param.Value.ValueKind != JsonValueKind.String)
                        error("x-masking.params.value must be a string.");
                    break;
            }
        }

        if (requireValue && !parameters.TryGetProperty("value", out _))
            error("x-masking operator 'replace' requires params.value.");
    }

    // ── x-encryption ─────────────────────────────────────────────────────────

    private static void ValidateEncryption(
        JsonElement property, JsonElement encryption, Placement at, List<FieldExposureError> errors)
    {
        var where = Where(at.Display);
        void Error(string message) => errors.Add(new FieldExposureError(Encryption, $"Field '{where}': {message}"));

        if (encryption.ValueKind != JsonValueKind.Object)
        {
            Error("x-encryption must be an object with a 'type'.");
            return;
        }

        foreach (var key in encryption.EnumerateObject())
        {
            if (!EncryptionKeys.Contains(key.Name))
                Error(ClientEncryptionKeys.Contains(key.Name)
                    ? $"x-encryption.{key.Name} belongs to source 'client'; a runtime (at-rest) rule does not accept it."
                    : $"x-encryption does not support '{key.Name}'. Allowed: source, type, params, roles, purpose, redactInLogs, retentionDays.");
        }

        if (encryption.TryGetProperty(SourceKey, out var source) &&
            (source.ValueKind != JsonValueKind.String || source.GetString() != RuntimeSource))
            Error($"x-encryption.source must be '{RuntimeSource}' or '{ClientSource}'.");

        var type = encryption.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
            ? typeElement.GetString()
            : null;

        switch (type)
        {
            case NoneType:
                if (encryption.TryGetProperty("params", out _))
                    Error("x-encryption.params is not supported for type 'none'.");
                break;

            case FieldMaskRule.HashOperator:
                if (ValidatePlacement(property, at, Encryption, Error))
                {
                    ValidateHashParams(encryption, Error);

                    // Hashing happens on write and cannot be undone: nobody can be shown the raw value.
                    if (encryption.TryGetProperty("roles", out _))
                        Error("x-encryption.roles is not supported for type 'hash'; the value is hashed when it is written and the raw value no longer exists.");

                    // Every later write re-validates the merged document, which then holds the digest — a
                    // constraint written for the raw value would reject it and the instance could no longer be written.
                    foreach (var keyword in HashIncompatibleKeywords)
                    {
                        if (property.TryGetProperty(keyword, out _))
                            Error($"x-encryption type 'hash' cannot be combined with '{keyword}'; the stored value is the digest, which the constraint would reject on the next write.");
                    }
                }
                break;

            case FieldMaskRule.EncryptOperator:
                if (ValidatePlacement(property, at, Encryption, Error) &&
                    encryption.TryGetProperty("params", out _))
                    Error("x-encryption.params is not supported for type 'encrypt'; the algorithm is fixed (AES-256-GCM) and the key is generated per instance by the runtime, never taken from a schema.");
                break;

            case "persisted" or "transport":
                Error($"x-encryption.type '{type}' has been removed; use 'encrypt' (AES-256-GCM at rest, decrypted on read for the exempt roles).");
                break;

            case null:
                Error("x-encryption.type is required: 'none', 'hash' or 'encrypt'.");
                break;

            default:
                Error(string.Equals(type, FieldMaskRule.HashOperator, StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(type, FieldMaskRule.EncryptOperator, StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(type, NoneType, StringComparison.OrdinalIgnoreCase)
                    ? $"x-encryption.type must be written in lower case ('{type!.ToLowerInvariant()}')."
                    : $"x-encryption.type '{type}' is not supported. Allowed: none, hash, encrypt.");
                break;
        }

        // Fields added with this release: validated on every type, because no existing schema can carry them
        // (hash rejects roles outright above).
        if (type != FieldMaskRule.HashOperator)
            ValidateExemptRoles(encryption, Encryption, Error);

        if (encryption.TryGetProperty("purpose", out var purpose) &&
            (purpose.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(purpose.GetString())))
            Error("x-encryption.purpose must be a non-empty string.");

        if (encryption.TryGetProperty("redactInLogs", out var redact) &&
            redact.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            Error("x-encryption.redactInLogs must be a boolean.");

        if (encryption.TryGetProperty("retentionDays", out var retention) &&
            (retention.ValueKind != JsonValueKind.Number || !retention.TryGetInt32(out var days) || days < 1))
            Error("x-encryption.retentionDays must be a positive integer.");
    }

    /// <summary>
    /// A client-sourced rule, on any schema: the client seals the value, the runtime never touches it. Only the members are checked —
    /// the suite and key address are the client's contract (the vocabulary describes them).
    /// </summary>
    private static void ValidateClientEncryption(
        JsonElement encryption, string path, List<FieldExposureError> errors)
    {
        var where = Where(path);
        void Error(string message) => errors.Add(new FieldExposureError(Encryption, $"Field '{where}': {message}"));

        foreach (var key in encryption.EnumerateObject())
        {
            if (!ClientEncryptionKeys.Contains(key.Name))
                Error(EncryptionKeys.Contains(key.Name)
                    ? $"x-encryption.{key.Name} belongs to source 'runtime' (at rest); a client rule does not accept it."
                    : $"x-encryption does not support '{key.Name}'. Allowed for source 'client': key, algorithm, into, encoding, nonce, envelope, purpose.");
        }

        if (!encryption.TryGetProperty("key", out var keyElement) ||
            keyElement.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(keyElement.GetString()))
            Error("x-encryption.key is required for source 'client': the address of the recipient's public key.");

        if (!encryption.TryGetProperty("algorithm", out var algorithm) ||
            algorithm.ValueKind != JsonValueKind.String || !ClientAlgorithms.Contains(algorithm.GetString()!))
            Error("x-encryption.algorithm is required for source 'client': 'HPKE-P256-SHA256-AES128GCM' or 'RSA-OAEP-256'.");

        foreach (var name in new[] { "into", "nonce" })
        {
            if (encryption.TryGetProperty(name, out var value) &&
                (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString())))
                Error($"x-encryption.{name} must be a non-empty string.");
        }

        if (encryption.TryGetProperty("encoding", out var encoding) &&
            (encoding.ValueKind != JsonValueKind.String || !ClientEncodings.Contains(encoding.GetString()!)))
            Error("x-encryption.encoding must be 'base64' or 'base64url'.");

        if (encryption.TryGetProperty("envelope", out var envelope) &&
            (envelope.ValueKind != JsonValueKind.String || envelope.GetString() != "publicKey"))
            Error("x-encryption.envelope must be 'publicKey'.");

        if (encryption.TryGetProperty("purpose", out var purpose) &&
            (purpose.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(purpose.GetString())))
            Error("x-encryption.purpose must be a non-empty string.");
    }

    private static void ValidateHashParams(JsonElement encryption, Action<string> error)
    {
        if (!encryption.TryGetProperty("params", out var parameters))
            return;

        if (parameters.ValueKind != JsonValueKind.Object)
        {
            error("x-encryption.params must be an object.");
            return;
        }

        foreach (var param in parameters.EnumerateObject())
        {
            if (param.Name != "algorithm")
            {
                // A salt or key in a schema would be served verbatim by the master function.
                error($"x-encryption.params.{param.Name} is not supported; the hash salt is generated per instance by the runtime, never taken from a schema.");
                continue;
            }

            if (param.Value.ValueKind != JsonValueKind.String ||
                param.Value.GetString() is not (FieldMaskRule.Sha256 or FieldMaskRule.Sha512))
                error("x-encryption.params.algorithm must be 'sha256' or 'sha512'.");
        }
    }

    // ── shared ───────────────────────────────────────────────────────────────

    private static bool ValidatePlacement(JsonElement property, Placement at, string keyword, Action<string> error)
    {
        if (!at.Reachable || at.Path.Length == 0)
        {
            error($"{keyword} is only supported on properties reachable through nested 'properties' and object 'items'; " +
                  "it is not applied under $defs/$ref, combinators, conditional schemas, additionalProperties, " +
                  "patternProperties, prefixItems or a tuple 'items'.");
            return false;
        }

        // A containment filter on the array, or on anything above it, matches part of an element: `includes` with a
        // guessed value would confirm the value this rule hides.
        if (at.InArray && at.FilteredAncestor is not null)
            error($"{keyword} inside array items cannot sit below '{at.FilteredAncestor}', which declares " +
                  "x-filterOperators, x-sortable or x-indexed: a filter on it matches element fields and would expose the value.");

        if (!IsStringType(property))
            error($"{keyword} requires the property to declare type \"string\" (optionally with \"null\").");

        if (property.TryGetProperty("x-filterOperators", out var ops) &&
            ops.ValueKind == JsonValueKind.Array && ops.GetArrayLength() > 0)
            error($"{keyword} cannot be combined with x-filterOperators; list filters run on the raw value and would expose it.");

        if (property.TryGetProperty("x-sortable", out var sortable) && sortable.ValueKind == JsonValueKind.True)
            error($"{keyword} cannot be combined with x-sortable; sorting runs on the raw value and would expose its order.");

        if (property.TryGetProperty("x-indexed", out var indexed) && indexed.ValueKind == JsonValueKind.True)
            error($"{keyword} cannot be combined with x-indexed; the attribute index is computed from the stored value in the database.");

        return true;
    }

    private static void ValidateExemptRoles(JsonElement declaration, string keyword, Action<string> error)
    {
        if (!declaration.TryGetProperty("roles", out var roles))
            return;

        if (roles.ValueKind != JsonValueKind.Array || roles.GetArrayLength() == 0)
        {
            error($"{keyword}.roles must be a non-empty array of grants.");
            return;
        }

        foreach (var item in roles.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("role", out var role) || role.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(role.GetString()) ||
                !item.TryGetProperty("grant", out var grant) || grant.ValueKind != JsonValueKind.String)
            {
                error($"every {keyword}.roles entry needs a non-empty 'role' and a 'grant'.");
                continue;
            }

            var roleName = role.GetString()!.Trim();
            if (!string.Equals(grant.GetString()?.Trim(), GrantKind.Allow, StringComparison.OrdinalIgnoreCase))
            {
                error($"{keyword}.roles is an exemption list; only grant 'allow' is accepted (role '{roleName}'). " +
                      "A matching caller sees the raw value, everyone else sees it transformed.");
                continue;
            }

            var message = DynamicRoleGrant.Classify(roleName) switch
            {
                DynamicRoleFormat.MissingContextPrefix =>
                    $"dynamic role '{roleName}' in {keyword}.roles must start with '$.context.' (case-sensitive).",
                DynamicRoleFormat.EmptyNavigationPath =>
                    $"dynamic role '{roleName}' in {keyword}.roles has an empty navigation path.",
                _ => null
            };
            if (message != null)
                error(message);
        }
    }

    private static string Where(string path) => path.Length == 0 ? "(root)" : path;

    private static bool IsStringType(JsonElement property)
    {
        if (!property.TryGetProperty("type", out var type))
            return false;

        if (type.ValueKind == JsonValueKind.String)
            return type.GetString() == "string";

        if (type.ValueKind != JsonValueKind.Array)
            return false;

        var hasString = false;
        foreach (var t in type.EnumerateArray())
        {
            var name = t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (name == "string")
                hasString = true;
            else if (name != "null")
                return false;
        }

        return hasString;
    }

    /// <summary>An at-rest rule other than <c>none</c>. A client-sourced rule is never active: the runtime does not apply it.</summary>
    internal static bool IsActiveEncryption(JsonElement encryption)
        => !IsClientSourced(encryption) && (encryption.ValueKind != JsonValueKind.Object ||
           !encryption.TryGetProperty("type", out var type) ||
           type.ValueKind != JsonValueKind.String ||
           !string.Equals(type.GetString(), NoneType, StringComparison.OrdinalIgnoreCase));
}
