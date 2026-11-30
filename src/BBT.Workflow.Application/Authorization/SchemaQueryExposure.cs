using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.Schemas;

namespace BBT.Workflow.Authorization;

/// <summary>
/// Which <c>x-roles</c> / <c>x-masking</c> paths a caller may name in a LIST QUERY (filter, sort, groupBy, aggregation).
/// A query spans many instances, so a path is queryable only when the caller can read its value on EVERY instance,
/// decided without one (council 2026-11-30-query-leak-protected-fields).
/// <para>
/// Only grants made of static leaves can be decided without an instance: a static role name, or <c>$Everyone</c>. On
/// such a set <see cref="TransitionAuthorizationManager.EvaluateRolesStatic(IReadOnlyCollection{string}, IReadOnlyCollection{RoleGrant}, bool)"/>
/// gives the same answer the per-instance evaluator gives. A predefined leaf (<c>$InstanceStarter</c>, <c>$PreviousUser</c>,
/// …) or a dynamic one (<c>$user.</c>, <c>$userBehalfOf.</c>, <c>$role.$.context…</c>) evaluates as No there — so a
/// <c>deny $PreviousUser</c> would never fire and a <c>$role.</c> leaf would be compared as a literal. Such a grant
/// therefore never opens a path for a query.
/// </para>
/// </summary>
internal static class SchemaQueryExposure
{
    /// <summary>
    /// The paths of <paramref name="roleGrants"/> and <paramref name="maskRules"/> that a caller holding
    /// <paramref name="callerRoles"/> may not query; every path when the roles could not be resolved (<c>null</c>).
    /// </summary>
    /// <param name="roleGrants">The schema's <c>x-roles</c> grants per path.</param>
    /// <param name="maskRules">The <c>x-masking</c> rules in force (<c>SchemaMasking:Enabled</c> already applied); encryption
    /// rules are ignored here (encrypt is refused by its own rule, hash is what every caller reads).</param>
    /// <param name="callerRoles">The caller's resolved roles; <c>null</c> when resolution failed.</param>
    public static IReadOnlySet<string> Unqueryable(
        IReadOnlyDictionary<string, IReadOnlyList<RoleGrant>> roleGrants,
        IReadOnlyDictionary<string, FieldMaskRule> maskRules,
        IReadOnlyCollection<string>? callerRoles)
    {
        var refused = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, grants) in roleGrants)
        {
            if (callerRoles is null || !CanRead(grants, callerRoles))
                refused.Add(path);
        }

        foreach (var (path, rule) in maskRules)
        {
            if (!rule.IsEncryption && (callerRoles is null || !IsExempt(rule.ExemptRoles, callerRoles)))
                refused.Add(path);
        }

        return refused;
    }

    /// <summary>
    /// An <c>x-roles</c> path is readable on every instance when every grant is static and the caller satisfies the set.
    /// </summary>
    internal static bool CanRead(IReadOnlyList<RoleGrant> grants, IReadOnlyCollection<string> callerRoles)
    {
        foreach (var grant in grants)
        {
            if (!IsStatic(grant))
                return false;
        }

        return TransitionAuthorizationManager.EvaluateRolesStatic(callerRoles, grants);
    }

    /// <summary>
    /// A caller is exempt from a mask on every instance when a static allow grant of the (allow-only) exemption list matches.
    /// Dropping a non-static allow grant can only narrow an allow-only list; an empty list exempts nobody.
    /// </summary>
    internal static bool IsExempt(IReadOnlyList<RoleGrant> exemptRoles, IReadOnlyCollection<string> callerRoles)
    {
        var staticAllows = new List<RoleGrant>(exemptRoles.Count);
        foreach (var grant in exemptRoles)
        {
            if (grant.IsAllow && IsStatic(grant))
                staticAllows.Add(grant);
        }

        return staticAllows.Count > 0 && TransitionAuthorizationManager.EvaluateRolesStatic(callerRoles, staticAllows);
    }

    /// <summary>A grant whose every leaf is a static role name or <c>$Everyone</c>.</summary>
    internal static bool IsStatic(RoleGrant grant)
    {
        var any = false;
        foreach (var leaf in grant.LeafRoles)
        {
            any = true;
            if (!IsStaticLeaf(leaf))
                return false;
        }

        return any;
    }

    /// <summary>
    /// <c>$Everyone</c>, or a non-blank role name that is no <c>$</c>-qualified form at all. Every other <c>$</c> leaf —
    /// predefined, dynamic, or a malformed or padded spelling of either — depends on the instance or is compared
    /// differently without one, so it is not static.
    /// </summary>
    internal static bool IsStaticLeaf(string? leaf) =>
        PredefinedInstanceRoles.IsEveryone(leaf) ||
        (!string.IsNullOrWhiteSpace(leaf) && !leaf.TrimStart().StartsWith('$'));
}
