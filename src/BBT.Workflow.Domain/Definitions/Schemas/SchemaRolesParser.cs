using System.Collections.Generic;
using System.Text.Json;
using BBT.Workflow.Definitions;

namespace BBT.Workflow.Definitions.Schemas;

/// <summary>
/// Parses the field-exposure vocabulary of a JSON Schema (master schema): <c>x-roles</c> (who may see a
/// property), <c>x-masking</c> (how a visible property is masked on the way out) and <c>x-encryption</c> of
/// type <c>hash</c> (a salted one-way digest on the way out) or <c>encrypt</c> (AES-256-GCM at rest).
/// <para>
/// Both keywords are read in ONE walk over the same paths, so the hide and mask decisions can never
/// disagree about which property a path names. Parsing is lenient: shape errors are rejected at publish
/// time by <see cref="FieldMaskingDefinition"/>; here an unrecognizable <c>x-masking</c> still yields a
/// rule that masks, so a malformed declaration never turns into a clear value.
/// </para>
/// </summary>
public static class SchemaRolesParser
{
    private const string PropertiesKey = "properties";
    private const string ItemsKey = "items";
    internal const string RolesKey = "x-roles";
    internal const string MaskingKey = "x-masking";
    internal const string EncryptionKey = "x-encryption";

    /// <summary>
    /// What an item-level <c>x-roles</c> becomes when it cannot be read as a whole: hidden from every caller. Item
    /// grants were never validated at publish before vnext#1261, so a malformed one may already be stored; dropping
    /// the entry that does not parse would turn an allow-list into a blacklist (a lone deny) and widen access.
    /// </summary>
    private static readonly IReadOnlyList<RoleGrant> DenyEveryone =
        [new RoleGrant(PredefinedInstanceRoles.Everyone, GrantKind.Deny)];

    /// <summary>
    /// Parses the schema and returns a map of property path to role grants.
    /// Path format: dot-separated (e.g. "amount", "internalNotes", "nested.field").
    /// Properties without "x-roles" are not included (treated as visible to all).
    /// </summary>
    /// <param name="schemaRoot">The root JsonElement of the schema (object with optional "properties").</param>
    /// <returns>Map of property path to list of role grants; empty if schema has no roles.</returns>
    public static IReadOnlyDictionary<string, IReadOnlyList<RoleGrant>> ParsePropertyRoles(JsonElement schemaRoot)
        => ParseExposure(schemaRoot).PathRoleGrants;

    /// <summary>
    /// Parses <c>x-roles</c>, <c>x-masking</c> and <c>x-encryption</c> in one walk over the properties reachable
    /// through nested <c>properties</c> and object-form <c>items</c>, at any depth (vnext#1261). An array adds no
    /// segment: a property of an element is keyed under the array's own path (<c>documents.addedBy</c>), and a rule on
    /// a scalar <c>items</c> schema under the array's path (<c>phones</c>) — the path the read filter gives every
    /// element. <c>$defs</c>/<c>$ref</c>, combinators, conditionals, <c>prefixItems</c>, tuple <c>items</c> and
    /// <c>additionalProperties</c> are not walked; the publish-time validator rejects a keyword there.
    /// </summary>
    public static SchemaExposureMetadata ParseExposure(JsonElement schemaRoot)
    {
        if (schemaRoot.ValueKind != JsonValueKind.Object)
            return SchemaExposureMetadata.Empty;

        var walk = new ExposureWalk(
            new Dictionary<string, IReadOnlyList<RoleGrant>>(StringComparer.Ordinal),
            new Dictionary<string, FieldMaskRule>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal));
        ParseRecursive(schemaRoot, string.Empty, insideArray: false, walk);

        return walk.Roles.Count == 0 && walk.Masks.Count == 0
            ? SchemaExposureMetadata.Empty
            : new SchemaExposureMetadata(walk.Roles, walk.Masks, walk.ItemPaths);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SchemaDefinition, SchemaExposureMetadata>
        ExposureMemo = new();

    /// <summary>
    /// <see cref="ParseExposure(JsonElement)"/> of a resolved schema component, parsed once per schema object (the
    /// component cache hands out the same object), so the write guard and the read plan of one request walk it once.
    /// Sound because a <see cref="SchemaDefinition"/> is immutable once built (<c>Schema</c> has no public setter) and a
    /// published version is never changed in place — a republish yields a new object, hence a new parse. A lost race
    /// only parses twice.
    /// </summary>
    public static SchemaExposureMetadata ExposureOf(SchemaDefinition schema)
        => ExposureMemo.GetValue(schema, static s => ParseExposure(s.Schema));

    private sealed record ExposureWalk(
        Dictionary<string, IReadOnlyList<RoleGrant>> Roles,
        Dictionary<string, FieldMaskRule> Masks,
        HashSet<string> ItemPaths);

    private static void ParseRecursive(JsonElement node, string pathPrefix, bool insideArray, ExposureWalk walk)
    {
        if (node.ValueKind != JsonValueKind.Object)
            return;

        if (!node.TryGetProperty(PropertiesKey, out var properties) || properties.ValueKind != JsonValueKind.Object)
            return;

        foreach (var property in properties.EnumerateObject())
        {
            var path = string.IsNullOrEmpty(pathPrefix) ? property.Name : $"{pathPrefix}.{property.Name}";
            var propValue = property.Value;
            if (propValue.ValueKind != JsonValueKind.Object)
                continue;

            if (propValue.TryGetProperty(RolesKey, out var rolesElement))
            {
                var grants = insideArray ? ParseItemRoleGrants(rolesElement) : ParsePropertyRoleGrants(rolesElement);
                if (grants.Count > 0)
                    AddRule(walk.Roles, path, grants, insideArray, walk);
            }

            ParseTransforms(propValue, path, insideArray, walk);

            if (propValue.TryGetProperty(PropertiesKey, out _))
                ParseRecursive(propValue, path, insideArray, walk);

            if (propValue.TryGetProperty(ItemsKey, out var items))
                ParseItems(items, path, walk);
        }
    }

    /// <summary>
    /// The schema of an array's elements, at <paramref name="arrayPath"/>. Object elements continue through their
    /// <c>properties</c>; an element that is itself an array continues through its own <c>items</c>; a scalar element
    /// can carry a transform keyed under the array's path. A tuple (<c>items</c> as an array) is not walked.
    /// </summary>
    private static void ParseItems(JsonElement items, string arrayPath, ExposureWalk walk)
    {
        if (items.ValueKind != JsonValueKind.Object)
            return;

        // x-roles on the items schema itself is refused at publish ("declare it on the array property"); one stored
        // before that guards the array when the array property itself declares none — the only path it can name.
        if (!walk.Roles.ContainsKey(arrayPath) && items.TryGetProperty(RolesKey, out var itemRoles))
        {
            var grants = ParseItemRoleGrants(itemRoles);
            if (grants.Count > 0)
                AddRule(walk.Roles, arrayPath, grants, insideArray: true, walk);
        }

        ParseTransforms(items, arrayPath, insideArray: true, walk);
        ParseRecursive(items, arrayPath, insideArray: true, walk);

        if (items.TryGetProperty(ItemsKey, out var nested))
            ParseItems(nested, arrayPath, walk);
    }

    private static void ParseTransforms(JsonElement node, string path, bool insideArray, ExposureWalk walk)
    {
        if (node.TryGetProperty(MaskingKey, out var maskingElement))
            AddRule(walk.Masks, path, ParseMaskRule(maskingElement), insideArray, walk);

        // x-encryption is the later stage, so on a property that carries both (a shape the publish
        // validator rejects) the encryption rule replaces the mask — either way the caller never sees
        // the value in clear unless exempt.
        if (node.TryGetProperty(EncryptionKey, out var encryptionElement) &&
            TryParseEncryptionRule(encryptionElement, out var encryptionRule))
            AddRule(walk.Masks, path, encryptionRule, insideArray, walk);
    }

    private static void AddRule<T>(Dictionary<string, T> rules, string path, T rule, bool insideArray, ExposureWalk walk)
    {
        rules[path] = rule;
        if (insideArray)
            walk.ItemPaths.Add(path);
    }

    /// <summary>The lenient read of a property's <c>x-roles</c>: a non-array is ignored, an entry that does not parse is skipped.</summary>
    private static IReadOnlyList<RoleGrant> ParsePropertyRoleGrants(JsonElement rolesElement)
        => rolesElement.ValueKind == JsonValueKind.Array ? ParseRoleGrants(rolesElement) : [];

    /// <summary>
    /// The fail-closed read of an item-level <c>x-roles</c>: a non-array, or any entry that does not parse, hides the
    /// field from everyone (<see cref="DenyEveryone"/>). An empty array guards nothing, as on a property.
    /// </summary>
    private static IReadOnlyList<RoleGrant> ParseItemRoleGrants(JsonElement rolesElement)
    {
        if (rolesElement.ValueKind != JsonValueKind.Array)
            return DenyEveryone;

        var grants = ParseRoleGrants(rolesElement);
        return grants.Count == rolesElement.GetArrayLength() ? grants : DenyEveryone;
    }

    /// <summary>
    /// Lenient <c>x-masking</c> read. Anything that is not a recognizable <c>replace</c> becomes a full
    /// <c>mask</c>: a declaration the publish validator would have rejected must still fail closed if it
    /// ever reaches the runtime (a schema published by an older runtime, a bypassed validator).
    /// </summary>
    internal static FieldMaskRule ParseMaskRule(JsonElement masking)
    {
        if (masking.ValueKind != JsonValueKind.Object)
            return new FieldMaskRule(FieldMaskRule.MaskOperator, FieldMaskRule.DefaultMaskingChar, 0, 0, null, []);

        var op = ReadString(masking, "operator")?.Trim().ToLowerInvariant();
        masking.TryGetProperty("params", out var parameters);
        var exempt = masking.TryGetProperty("roles", out var rolesElement) && rolesElement.ValueKind == JsonValueKind.Array
            ? ParseExemptGrants(rolesElement)
            : [];

        if (op == FieldMaskRule.ReplaceOperator)
        {
            var value = parameters.ValueKind == JsonValueKind.Object ? ReadString(parameters, "value") : null;
            return new FieldMaskRule(FieldMaskRule.ReplaceOperator, FieldMaskRule.DefaultMaskingChar, 0, 0, value ?? string.Empty, exempt);
        }

        var maskingChar = FieldMaskRule.DefaultMaskingChar;
        int keepFirst = 0, keepLast = 0;
        if (parameters.ValueKind == JsonValueKind.Object)
        {
            var ch = ReadString(parameters, "maskingChar");
            if (!string.IsNullOrEmpty(ch) && ch.Length == 1)
                maskingChar = ch;
            keepFirst = ReadNonNegativeInt(parameters, "keepFirst");
            keepLast = ReadNonNegativeInt(parameters, "keepLast");
        }

        return new FieldMaskRule(FieldMaskRule.MaskOperator, maskingChar, keepFirst, keepLast, null, exempt);
    }

    /// <summary>
    /// Reads an <c>x-encryption</c> declaration of <c>type: "hash"</c> or <c>"encrypt"</c>. Any other type (or shape)
    /// yields no rule, and so does a <c>source: "client"</c> declaration (in transit, applied by the client). Case is tolerated here and rejected at publish (<see cref="FieldMaskingDefinition"/>): a
    /// declaration that slipped past the validator must still fail closed rather than serve the value in clear.
    /// </summary>
    internal static bool TryParseEncryptionRule(JsonElement encryption, out FieldMaskRule rule)
    {
        rule = null!;
        if (encryption.ValueKind != JsonValueKind.Object)
            return false;

        // source 'client' is sealed by the client before the request leaves; nothing for the runtime to apply.
        if (FieldMaskingDefinition.IsClientSourced(encryption))
            return false;

        var type = ReadString(encryption, "type")?.Trim();
        var exemptGrants = encryption.TryGetProperty("roles", out var exemptElement) && exemptElement.ValueKind == JsonValueKind.Array
            ? ParseExemptGrants(exemptElement)
            : [];

        if (string.Equals(type, FieldMaskRule.EncryptOperator, StringComparison.OrdinalIgnoreCase))
        {
            rule = new FieldMaskRule(FieldMaskRule.EncryptOperator, FieldMaskRule.DefaultMaskingChar, 0, 0, null, exemptGrants);
            return true;
        }

        if (!string.Equals(type, FieldMaskRule.HashOperator, StringComparison.OrdinalIgnoreCase))
            return false;

        var algorithm = FieldMaskRule.Sha256;
        if (encryption.TryGetProperty("params", out var parameters) && parameters.ValueKind == JsonValueKind.Object &&
            string.Equals(ReadString(parameters, "algorithm")?.Trim(), FieldMaskRule.Sha512, StringComparison.OrdinalIgnoreCase))
            algorithm = FieldMaskRule.Sha512;

        // Hashing is applied on write and is irreversible: there is no raw value to show anyone, so a hash rule
        // carries no exemption list whatever the declaration says (the publish validator rejects roles on it).
        rule = new FieldMaskRule(FieldMaskRule.HashOperator, FieldMaskRule.DefaultMaskingChar, 0, 0, null, [], algorithm);
        return true;
    }

    /// <summary>
    /// Exemption grants are allow-only: a caller matching one sees the raw value, everyone else the transformed one.
    /// A <c>deny</c> entry is dropped rather than honoured (the publish validator rejects it), so a stray deny can never
    /// widen what anyone sees. A combinator is dropped too (the validator rejects it): no exemption means
    /// the value stays masked — fail closed. So is a <c>$Everyone</c> grant (the validator rejects it): it would
    /// exempt every caller and reveal the value to all.
    /// </summary>
    private static IReadOnlyList<RoleGrant> ParseExemptGrants(JsonElement rolesArray)
    {
        var all = ParseRoleGrants(rolesArray);
        if (all.Count == 0)
            return all;

        var allow = new List<RoleGrant>(all.Count);
        foreach (var grant in all)
        {
            if (!grant.IsDeny && !grant.IsCombinator && !PredefinedInstanceRoles.IsEveryone(grant.Role))
                allow.Add(grant);
        }

        return allow;
    }

    /// <summary>
    /// Reads every entry as a <see cref="RoleGrant"/> (a plain role, or an <c>allOf</c> / <c>anyOf</c> combinator).
    /// Lenient at runtime: an entry that does not parse is skipped, never thrown on — the publish-time validator
    /// (<c>SchemaComponentValidator</c>) is the gate that rejects it with the reason.
    /// </summary>
    private static IReadOnlyList<RoleGrant> ParseRoleGrants(JsonElement rolesArray)
    {
        var list = new List<RoleGrant>();
        foreach (var item in rolesArray.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            try
            {
                var grant = item.Deserialize<RoleGrant>(JsonSerializerConstants.JsonOptions);
                if (grant is not null)
                    list.Add(TrimRoles(grant));
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                // Skip an unparseable grant (unknown grant type, bad shape, extra child member).
            }
        }
        return list;
    }

    /// <summary>
    /// x-roles role names have always been trimmed (the pre-combinator parser did <c>role.Trim()</c>); the grant types
    /// keep what they are given, so the trim happens here. Without it a padded deny would stop matching its role.
    /// </summary>
    private static RoleGrant TrimRoles(RoleGrant grant)
    {
        static bool Padded(string role) => role.Length != role.Trim().Length;

        if (grant.Role is not null)
            return Padded(grant.Role) ? new RoleGrant(grant.Role.Trim(), grant.Grant) : grant;

        static IReadOnlyList<RoleGrantCondition>? TrimChildren(IReadOnlyList<RoleGrantCondition>? children)
            => children?.Any(c => Padded(c.Role)) == true
                ? children.Select(c => new RoleGrantCondition(c.Role.Trim())).ToList()
                : children;

        var allOf = TrimChildren(grant.AllOf);
        var anyOf = TrimChildren(grant.AnyOf);
        return ReferenceEquals(allOf, grant.AllOf) && ReferenceEquals(anyOf, grant.AnyOf)
            ? grant
            : new RoleGrant(null, grant.Grant, allOf, anyOf);
    }

    /// <summary>
    /// Every role array a schema declares, with the path of its property: <c>x-roles</c> (a full grant list) and the
    /// <c>roles</c> of <c>x-masking</c> / <c>x-encryption</c> (exemption lists, which take no combinators). Same walk
    /// as the parser — through object-form <c>items</c> too — so the publish-time validator and the runtime see the
    /// same arrays. The path is for messages: an array level shows as <c>[]</c> (<c>documents[].addedBy</c>).
    /// </summary>
    public static IEnumerable<(string Path, string Member, JsonElement Array, bool Exemption)> EnumerateRoleArrays(
        JsonElement schemaRoot)
    {
        var found = new List<(string, string, JsonElement, bool)>();
        CollectRoleArrays(schemaRoot, string.Empty, found);
        return found;
    }

    private static void CollectRoleArrays(
        JsonElement node, string pathPrefix, List<(string, string, JsonElement, bool)> found)
    {
        if (node.ValueKind != JsonValueKind.Object ||
            !node.TryGetProperty(PropertiesKey, out var properties) || properties.ValueKind != JsonValueKind.Object)
            return;

        foreach (var property in properties.EnumerateObject())
        {
            var path = string.IsNullOrEmpty(pathPrefix) ? property.Name : $"{pathPrefix}.{property.Name}";
            if (property.Value.ValueKind != JsonValueKind.Object)
                continue;

            CollectDeclaredRoleArrays(property.Value, path, found);
            CollectRoleArrays(property.Value, path, found);

            if (property.Value.TryGetProperty(ItemsKey, out var items))
                CollectItemRoleArrays(items, path + "[]", found);
        }
    }

    private static void CollectItemRoleArrays(
        JsonElement items, string arrayPath, List<(string, string, JsonElement, bool)> found)
    {
        if (items.ValueKind != JsonValueKind.Object)
            return;

        CollectDeclaredRoleArrays(items, arrayPath, found);
        CollectRoleArrays(items, arrayPath, found);

        if (items.TryGetProperty(ItemsKey, out var nested))
            CollectItemRoleArrays(nested, arrayPath + "[]", found);
    }

    private static void CollectDeclaredRoleArrays(
        JsonElement node, string path, List<(string, string, JsonElement, bool)> found)
    {
        if (node.TryGetProperty(RolesKey, out var xRoles) && xRoles.ValueKind == JsonValueKind.Array)
            found.Add((path, $"schema.{RolesKey}", xRoles, false));

        foreach (var keyword in new[] { MaskingKey, EncryptionKey })
        {
            if (node.TryGetProperty(keyword, out var declaration) && declaration.ValueKind == JsonValueKind.Object &&
                declaration.TryGetProperty("roles", out var exempt) && exempt.ValueKind == JsonValueKind.Array)
                found.Add((path, $"schema.{keyword}.roles", exempt, true));
        }
    }

    private static string? ReadString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int ReadNonNegativeInt(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
           value.TryGetInt32(out var number) && number > 0
            ? number
            : 0;
}
