using System.Text.Json.Serialization;

namespace BBT.Workflow.Definitions.Git;

/// <summary>
/// One accepted push to a domain's definition repository: the commit it moved <c>main</c> to, the git
/// objects it brought, and the component versions the domain holds after it. Stored as one data row of
/// the <c>$git-history</c> instance; the row is both the git history entry and the revision manifest.
/// </summary>
public sealed class GitPushRecord
{
    /// <summary>1-based revision of the domain; the baseline is revision 1.</summary>
    public int Revision { get; set; }

    /// <summary>The commit <c>refs/heads/main</c> points to after this push (40 hex characters).</summary>
    public string Commit { get; set; } = string.Empty;

    /// <summary>The commit <c>main</c> pointed to before; null for the baseline.</summary>
    public string? Parent { get; set; }

    /// <summary><c>baseline</c> (generated from the loaded components) or <c>push</c>.</summary>
    public string Kind { get; set; } = GitPushKinds.Push;

    /// <summary>Author of the tip commit, as git recorded it (<c>Name &lt;email&gt;</c>).</summary>
    public string Author { get; set; } = string.Empty;

    /// <summary>Subject line of the tip commit.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>When the runtime accepted the push (UTC).</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// The git objects this push added, as a self-contained pack (base64). Every host rebuilds its local
    /// repository from these, in revision order.
    /// </summary>
    public string Pack { get; set; } = string.Empty;

    /// <summary>Every component of the domain at this revision, changed or not.</summary>
    public List<GitRevisionComponent> Components { get; set; } = [];
}

/// <summary>Values of <see cref="GitPushRecord.Kind"/>.</summary>
public static class GitPushKinds
{
    /// <summary>The first revision, generated from the components already loaded.</summary>
    public const string Baseline = "baseline";

    /// <summary>A revision created by a client push.</summary>
    public const string Push = "push";
}

/// <summary>
/// A component as a revision sees it: the version that revision holds, and what this push did to it.
/// </summary>
public sealed class GitRevisionComponent
{
    /// <summary>Component type token (<c>workflow</c>, <c>task</c>, ...).</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>The <c>sys-*</c> flow of the component.</summary>
    public string Flow { get; set; } = string.Empty;

    /// <summary>Component key.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>The exact version published for this component at this revision.</summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>SHA-256 of the published body in canonical form; equal hashes mean nothing to publish.</summary>
    public string Hash { get; set; } = string.Empty;

    /// <summary>Path of the component file in the repository.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Whether this push published a new version of the component.</summary>
    public bool Changed { get; set; }

    /// <summary><c>none</c>, <c>patch</c>, <c>minor</c>, <c>major</c> or <c>new</c>.</summary>
    public string Level { get; set; } = "none";

    /// <summary>Short description of what changed in the body; empty when unchanged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Reasons { get; set; }

    /// <summary>The commit that last changed the component's file.</summary>
    public string FileCommit { get; set; } = string.Empty;
}

/// <summary>
/// A component as it is loaded in the runtime: header fields and the body of one published version.
/// </summary>
/// <param name="Flow">The <c>sys-*</c> flow.</param>
/// <param name="Key">Component key.</param>
/// <param name="Version">The exact published version this body belongs to.</param>
/// <param name="FlowVersion">Version of the <c>sys-*</c> flow the component was published under.</param>
/// <param name="Tags">Tags of the component.</param>
/// <param name="AttributesJson">The stored body.</param>
/// <param name="Versions">Every published version of the component.</param>
public sealed record LoadedComponent(
    string Flow,
    string Key,
    string Version,
    string FlowVersion,
    IReadOnlyList<string> Tags,
    string AttributesJson,
    IReadOnlyList<string> Versions);
