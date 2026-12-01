namespace BBT.Workflow.Git;

/// <summary>Settings of the git host (section <c>Git</c>).</summary>
public sealed class GitHostOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Git";

    /// <summary>
    /// Directory of the local bare repositories. A cache only: every repository is rebuilt from the
    /// domain's push history. Empty means a folder under the system temp directory.
    /// </summary>
    public string CacheRoot { get; set; } = string.Empty;

    /// <summary>The git executable to run.</summary>
    public string GitExecutable { get; set; } = "git";

    /// <summary>Largest accepted push request body, in bytes.</summary>
    public long MaxPushBytes { get; set; } = 50 * 1024 * 1024;

    /// <summary>Timeout of one git command, in seconds.</summary>
    public int CommandTimeoutSeconds { get; set; } = 120;

    /// <summary>Base URL written into manifests; empty means the URL of the request.</summary>
    public string PublicBaseUrl { get; set; } = string.Empty;

    /// <summary>The cache root in effect.</summary>
    public string ResolveCacheRoot() =>
        string.IsNullOrWhiteSpace(CacheRoot) ? Path.Combine(Path.GetTempPath(), "vnext-git") : CacheRoot;
}
