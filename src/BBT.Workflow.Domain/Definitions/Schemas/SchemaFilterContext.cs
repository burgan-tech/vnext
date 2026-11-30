namespace BBT.Workflow.Definitions.Schemas;

/// <summary>
/// Holds the full field metadata map parsed from a workflow's JSON Schema and provides
/// validation methods for filter/sort operations.
/// </summary>
public sealed class SchemaFilterContext
{
    /// <summary>
    /// Query operator token → the name a schema declares in <c>x-filterOperators</c>. Shared with the publish-time
    /// check (<see cref="FilterOperatorDefinition"/>), which refuses a declaration spelled as a query token.
    /// </summary>
    internal static readonly Dictionary<string, string> InternalToSchemaOperatorMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["eq"] = "eq",
        ["ne"] = "neq",
        ["gt"] = "gt",
        ["ge"] = "gte",
        ["lt"] = "lt",
        ["le"] = "lte",
        ["between"] = "between",
        ["like"] = "contains",
        ["match"] = "contains",
        ["startswith"] = "startsWith",
        ["endswith"] = "endsWith",
        ["in"] = "in",
        ["nin"] = "nin",
        ["isnull"] = "isNull",
        ["includes"] = "includes",
    };

    public bool EnforceFiltering { get; init; } = true;

    /// <summary>
    /// Paths declared <c>x-encryption.type: "encrypt"</c>. The database holds ciphertext there, so a filter, sort,
    /// groupBy or aggregation on such a path — or on one of its ancestors, whose <c>@&gt;</c> containment would
    /// reach it — is refused whatever <see cref="EnforceFiltering"/> says. Refused rather than answered with zero
    /// rows: a silent empty result ("no instance for this customer yet") is how duplicates get created.
    /// </summary>
    public IReadOnlySet<string> EncryptedPaths { get; init; } = new HashSet<string>();

    /// <summary>
    /// Paths inside array <c>items</c> declared <c>x-masking</c> or <c>x-encryption</c> (<see cref="SchemaExposureMetadata.ItemTransformPaths"/>).
    /// A containment filter on the array (<c>includes</c>) or any ancestor matches a partial element, so it would
    /// confirm a guessed raw value; refused like <see cref="EncryptedPaths"/> (vnext#1261).
    /// </summary>
    public IReadOnlySet<string> ItemTransformPaths { get; init; } = new HashSet<string>();

    /// <summary>
    /// True when <paramref name="fieldPath"/> is an encrypted path, a transformed path inside array items, or an
    /// ancestor of one. An element position (<c>documents.0.ssn</c>, which Postgres <c>#&gt;&gt;</c> indexes into the
    /// array with) is checked under its rule key too (<see cref="ExposurePath"/>).
    /// </summary>
    public bool IsProtectedOrAncestor(string fieldPath)
    {
        if ((EncryptedPaths.Count == 0 && ItemTransformPaths.Count == 0) || string.IsNullOrEmpty(fieldPath))
            return false;

        foreach (var form in ExposurePath.Forms(fieldPath))
        {
            if (IsPathOrAncestorOf(form, EncryptedPaths) || IsPathOrAncestorOf(form, ItemTransformPaths))
                return true;
        }

        return false;
    }

    private static bool IsPathOrAncestorOf(string fieldPath, IReadOnlySet<string> paths)
    {
        if (paths.Count == 0)
            return false;
        if (paths.Contains(fieldPath))
            return true;

        var prefix = fieldPath + ".";
        foreach (var path in paths)
        {
            if (path.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>
    /// This context's fields as a list-query context: the filtering mode, the ready attribute indexes, and the protected
    /// paths of <paramref name="exposure"/> — encrypted paths and transformed paths inside array items — refused with
    /// their ancestors by <see cref="IsProtectedOrAncestor"/>.
    /// </summary>
    /// <param name="exposure">The master schema's exposure metadata (<see cref="SchemaRolesParser.ExposureOf"/>).</param>
    /// <param name="enforceFiltering">Whether only fields declaring <c>x-filterOperators</c> are filterable.</param>
    /// <param name="readyIndexes">Attribute indexes that are built and usable.</param>
    public SchemaFilterContext ForListQuery(
        SchemaExposureMetadata exposure, bool enforceFiltering, IReadOnlySet<string> readyIndexes) => new(_fields)
    {
        EnforceFiltering = enforceFiltering,
        ReadyIndexes = readyIndexes,
        EncryptedPaths = exposure.EncryptPaths,
        ItemTransformPaths = exposure.ItemTransformPaths
    };

    public IReadOnlyDictionary<string, SchemaFieldMetadata> Fields => _fields;
    public IReadOnlySet<string> ReadyIndexes { get; init; } = new HashSet<string>();

    private readonly IReadOnlyDictionary<string, SchemaFieldMetadata> _fields;

    public SchemaFilterContext(IReadOnlyDictionary<string, SchemaFieldMetadata> fields)
    {
        _fields = fields ?? throw new ArgumentNullException(nameof(fields));
    }

    /// <summary>
    /// Gets metadata for the given field path (dot-separated for nested fields).
    /// Returns null when the field is not declared in the schema.
    /// </summary>
    public SchemaFieldMetadata? GetFieldMetadata(string fieldPath)
    {
        return _fields.TryGetValue(fieldPath, out var metadata) ? metadata : null;
    }

    /// <summary>
    /// A field is filterable when it exists in the schema and has non-empty x-filterOperators.
    /// Fields not declared in the schema are considered non-filterable.
    /// </summary>
    public bool IsFieldFilterable(string fieldPath)
    {
        if (IsProtectedOrAncestor(fieldPath)) return false;
        var metadata = GetFieldMetadata(fieldPath);
        return !EnforceFiltering || (metadata is not null && metadata.IsFilterable);
    }

    /// <summary>
    /// Checks whether the given internal operator (e.g. "ge") is allowed for the field.
    /// Maps the internal operator name to the schema operator name (e.g. "gte") before checking.
    /// </summary>
    public bool IsOperatorAllowed(string fieldPath, string internalOperator)
    {
        if (IsProtectedOrAncestor(fieldPath)) return false;
        if (!EnforceFiltering) return true;
        var metadata = GetFieldMetadata(fieldPath);
        if (metadata is null || !metadata.IsFilterable)
            return false;

        var schemaOp = ToSchemaOperator(internalOperator);
        return metadata.FilterOperators.Contains(schemaOp, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// A field is sortable when it exists in the schema and has x-sortable: true.
    /// </summary>
    public bool IsFieldSortable(string fieldPath)
    {
        if (IsProtectedOrAncestor(fieldPath)) return false;
        var metadata = GetFieldMetadata(fieldPath);
        return !EnforceFiltering || (metadata is not null && metadata.Sortable);
    }

    /// <summary>
    /// Maps an internal filter operator name to its schema-facing equivalent.
    /// </summary>
    public static string ToSchemaOperator(string internalOperator)
    {
        return InternalToSchemaOperatorMap.TryGetValue(internalOperator, out var schemaOp)
            ? schemaOp
            : internalOperator;
    }
}
