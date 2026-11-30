using System.Collections.Frozen;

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

    /// <summary>True when <paramref name="fieldPath"/> is an encrypted path or an ancestor of one.</summary>
    public bool IsEncryptedOrAncestor(string fieldPath)
    {
        if (EncryptedPaths.Count == 0 || string.IsNullOrEmpty(fieldPath))
            return false;
        if (EncryptedPaths.Contains(fieldPath))
            return true;

        var prefix = fieldPath + ".";
        foreach (var path in EncryptedPaths)
        {
            if (path.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary>
    /// The <c>x-roles</c> and <c>x-masking</c> paths the CALLER of this query may not read on every instance — decided by
    /// the Application layer (<c>IInstanceDataReadService.ResolveUnqueryablePathsAsync</c>), one set per list request. A
    /// filter, sort, group key or aggregate whose path is one of them, sits under one, or is an ancestor of one (whose
    /// value or JSON text carries the child's) is refused whatever <see cref="EnforceFiltering"/> says: group keys and
    /// aggregates come back unfiltered, and a filter or sort is an oracle on the raw value. A strict ancestor still
    /// answers <c>isnull</c>, since the parent's presence is served anyway.
    /// </summary>
    public IReadOnlySet<string> QueryRefusedPaths { get; init; } = FrozenSet<string>.Empty;

    /// <summary>
    /// True when <paramref name="fieldPath"/> equals a <see cref="QueryRefusedPaths"/> path, sits under one, or is an
    /// ancestor of one. An empty path (the whole document) is an ancestor of every path.
    /// </summary>
    public bool IsQueryRefused(string fieldPath) => IsAtOrUnderQueryRefused(fieldPath) || IsAncestorOfQueryRefused(fieldPath);

    private bool IsAtOrUnderQueryRefused(string fieldPath)
    {
        if (QueryRefusedPaths.Count == 0 || string.IsNullOrEmpty(fieldPath))
            return false;

        foreach (var path in QueryRefusedPaths)
        {
            if (IsAtOrUnder(fieldPath, path))
                return true;
        }

        return false;
    }

    private bool IsAncestorOfQueryRefused(string fieldPath)
    {
        if (QueryRefusedPaths.Count == 0)
            return false;
        if (string.IsNullOrEmpty(fieldPath))
            return true;

        foreach (var path in QueryRefusedPaths)
        {
            if (path.Length > fieldPath.Length && IsAtOrUnder(path, fieldPath))
                return true;
        }

        return false;
    }

    /// <summary><paramref name="path"/> equals <paramref name="root"/> or sits under it (no allocation).</summary>
    private static bool IsAtOrUnder(string path, string root) =>
        path.StartsWith(root, StringComparison.Ordinal) && (path.Length == root.Length || path[root.Length] == '.');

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
        // An ancestor of a refused path passes here: IsOperatorAllowed admits isnull on it and refuses every other operator.
        if (IsEncryptedOrAncestor(fieldPath) || IsAtOrUnderQueryRefused(fieldPath)) return false;
        var metadata = GetFieldMetadata(fieldPath);
        return !EnforceFiltering || (metadata is not null && metadata.IsFilterable);
    }

    /// <summary>
    /// Checks whether the given internal operator (e.g. "ge") is allowed for the field.
    /// Maps the internal operator name to the schema operator name (e.g. "gte") before checking.
    /// </summary>
    public bool IsOperatorAllowed(string fieldPath, string internalOperator)
    {
        if (IsEncryptedOrAncestor(fieldPath) || IsAtOrUnderQueryRefused(fieldPath)) return false;
        if (IsAncestorOfQueryRefused(fieldPath) && !string.Equals(internalOperator, "isnull", StringComparison.OrdinalIgnoreCase))
            return false;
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
        if (IsEncryptedOrAncestor(fieldPath) || IsQueryRefused(fieldPath)) return false;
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
