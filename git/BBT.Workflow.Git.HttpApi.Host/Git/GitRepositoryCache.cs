using System.Collections.Concurrent;
using System.Text;
using BBT.Workflow.Definitions.Git;
using BBT.Workflow.Logging;
using Microsoft.Extensions.Options;

namespace BBT.Workflow.Git;

/// <summary>
/// Keeps a local bare repository per domain in step with the domain's push history.
/// </summary>
/// <remarks>
/// The repository on disk is a cache, never the store: it is built by replaying the packs of the
/// <see cref="GitPushRecord"/>s in revision order, so any host (and a host that lost its disk) arrives at
/// the same commits. A domain that has no history yet gets its first revision here: a root commit
/// generated from the components already loaded.
/// </remarks>
public sealed class GitRepositoryCache(
    GitCli git,
    IGitHistoryStore history,
    IOptions<GitHostOptions> options,
    TimeProvider timeProvider,
    ILogger<GitRepositoryCache> logger)
{
    /// <summary>The only branch a repository has.</summary>
    public const string MainRef = "refs/heads/main";

    private const string RevisionFile = "vnext-revision";
    private static readonly IReadOnlyDictionary<string, string> SystemIdentity = new Dictionary<string, string>
    {
        ["GIT_AUTHOR_NAME"] = "vnext-runtime", ["GIT_AUTHOR_EMAIL"] = "runtime@vnext.local",
        ["GIT_COMMITTER_NAME"] = "vnext-runtime", ["GIT_COMMITTER_EMAIL"] = "runtime@vnext.local"
    };

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    /// <summary>The tag a revision is advertised under.</summary>
    public static string TagOf(int revision) => $"release/rev-{revision}";

    /// <summary>Path of the domain's local repository (it may not exist yet).</summary>
    public string PathOf(string domain) => Path.Combine(options.Value.ResolveCacheRoot(), $"{domain}.git");

    /// <summary>
    /// Serializes work on one domain's repository in this process. Hold it across a push: the head read
    /// at the start must still be the head when the push is recorded.
    /// </summary>
    public async Task<IDisposable> LockAsync(string domain, CancellationToken cancellationToken)
    {
        var gate = _gates.GetOrAdd(domain, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new Releaser(gate);
    }

    /// <summary>
    /// Brings the local repository of <paramref name="domain"/> to the head of its history, creating the
    /// baseline revision first when the domain has none. The caller holds <see cref="LockAsync"/> and has
    /// entered the domain scope.
    /// </summary>
    /// <returns>The repository path and the head record.</returns>
    public async Task<(string Repository, GitPushRecord Head)> EnsureAsync(
        string domain, IServiceProvider services, CancellationToken cancellationToken)
    {
        var repository = PathOf(domain);
        if (!Directory.Exists(Path.Combine(repository, "objects")))
        {
            Directory.CreateDirectory(repository);
            await git.RunAsync(null, ["init", "--quiet", "--bare", "--initial-branch=main", repository],
                cancellationToken: cancellationToken);
        }

        var revisions = await history.ListRevisionsAsync(services, cancellationToken);
        if (revisions.Count == 0)
        {
            var baseline = await CreateBaselineAsync(domain, repository, services, cancellationToken);
            await history.AppendAsync(services, baseline, cancellationToken);
            await InstallAsync(repository, baseline, cancellationToken);
            return (repository, baseline);
        }

        var local = ReadLocalRevision(repository);
        GitPushRecord? head = null;
        foreach (var revision in revisions.Where(r => r > local))
        {
            head = await history.GetAsync(services, revision, cancellationToken)
                   ?? throw new InvalidOperationException($"Git revision {revision} of domain {domain} is missing.");
            await InstallAsync(repository, head, cancellationToken);
        }

        head ??= await history.GetAsync(services, revisions[^1], cancellationToken)
                 ?? throw new InvalidOperationException($"Git revision {revisions[^1]} of domain {domain} is missing.");
        return (repository, head);
    }

    /// <summary>
    /// Adds the objects of <paramref name="record"/> to the local repository and moves <c>main</c> and the
    /// revision tag to its commit.
    /// </summary>
    public async Task InstallAsync(string repository, GitPushRecord record, CancellationToken cancellationToken)
    {
        if (record.Pack.Length > 0)
        {
            using var pack = new MemoryStream(Convert.FromBase64String(record.Pack));
            await git.RunAsync(repository, ["unpack-objects", "-q"], pack, cancellationToken: cancellationToken);
        }

        await git.RunAsync(repository, ["update-ref", MainRef, record.Commit], cancellationToken: cancellationToken);
        await git.RunAsync(repository, ["update-ref", $"refs/tags/{TagOf(record.Revision)}", record.Commit],
            cancellationToken: cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(repository, RevisionFile), record.Revision.ToString(), cancellationToken);
    }

    /// <summary>
    /// Packs every object reachable from <paramref name="commit"/> but not from <paramref name="parent"/>
    /// into a self-contained pack.
    /// </summary>
    /// <param name="repository">The repository to read from.</param>
    /// <param name="commit">The new tip.</param>
    /// <param name="parent">The previous tip, or null to pack the whole history.</param>
    /// <param name="environment">Environment that makes quarantined objects visible, or null.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<byte[]> PackAsync(
        string repository, string commit, string? parent,
        IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken)
    {
        var revisions = parent is null ? $"{commit}\n" : $"{commit}\n^{parent}\n";
        using var input = new MemoryStream(Encoding.ASCII.GetBytes(revisions));
        var result = await git.RunAsync(repository, ["pack-objects", "--revs", "--stdout", "-q"], input, environment,
            cancellationToken: cancellationToken);
        return result.Output;
    }

    private async Task<GitPushRecord> CreateBaselineAsync(
        string domain, string repository, IServiceProvider services, CancellationToken cancellationToken)
    {
        var components = await history.ReadLoadedComponentsAsync(services, cancellationToken);
        var files = RepositoryLayout.BuildFiles(domain, components);

        var work = Path.Combine(Path.GetTempPath(), $"vnext-git-baseline-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        try
        {
            // Write the files once, hash them in one git call, then build the tree from a throwaway index.
            var paths = files.Keys.ToList();
            var onDisk = new List<string>(paths.Count);
            for (var i = 0; i < paths.Count; i++)
            {
                var file = Path.Combine(work, $"{i}.blob");
                await File.WriteAllBytesAsync(file, files[paths[i]], cancellationToken);
                onDisk.Add(file);
            }

            var index = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = Path.Combine(work, "index") };
            if (paths.Count > 0)
            {
                using var names = new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', onDisk) + "\n"));
                var hashed = await git.RunAsync(repository, ["hash-object", "-w", "--stdin-paths"], names,
                    cancellationToken: cancellationToken);
                var blobs = hashed.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

                var entries = new StringBuilder();
                for (var i = 0; i < paths.Count; i++)
                    entries.Append("100644 ").Append(blobs[i]).Append('\t').Append(paths[i]).Append('\n');
                using var info = new MemoryStream(Encoding.UTF8.GetBytes(entries.ToString()));
                await git.RunAsync(repository, ["update-index", "--add", "--index-info"], info, index,
                    cancellationToken: cancellationToken);
            }

            var tree = (await git.RunAsync(repository, ["write-tree"], environment: index,
                cancellationToken: cancellationToken)).Text;
            var message = $"Baseline of domain {domain}: {components.Count} component(s) loaded in the runtime";
            var commit = (await git.RunAsync(repository, ["commit-tree", tree, "-m", message],
                environment: SystemIdentity, cancellationToken: cancellationToken)).Text;

            logger.GitBaselineCreated(domain, commit, components.Count);

            var byPath = RepositoryLayout.PlaceFiles(components);
            return new GitPushRecord
            {
                Revision = 1,
                Commit = commit,
                Parent = null,
                Kind = GitPushKinds.Baseline,
                Author = "vnext-runtime <runtime@vnext.local>",
                Message = message,
                CreatedAt = timeProvider.GetUtcNow().UtcDateTime,
                Pack = Convert.ToBase64String(await PackAsync(repository, commit, null, null, cancellationToken)),
                Components = byPath.Select(placed =>
                {
                    var (path, component) = (placed.Key, placed.Value);
                    // Hash what a push will read back from these very files (scripts embedded again),
                    // so an untouched component compares equal on the first push.
                    var parsed = RepositoryLayout.ParseFile(path, files[path], files.GetValueOrDefault).Component
                                 ?? throw new InvalidOperationException($"The generated file {path} does not read back as a component.");
                    return new GitRevisionComponent
                    {
                        Type = RepositoryLayout.TypeOf(component.Flow),
                        Flow = component.Flow,
                        Key = component.Key,
                        Version = component.Version,
                        Hash = RepositoryLayout.HashOf(parsed.Attributes, parsed.Tags),
                        Path = path,
                        Changed = false,
                        Level = "none",
                        FileCommit = commit
                    };
                }).ToList()
            };
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static int ReadLocalRevision(string repository)
    {
        var file = Path.Combine(repository, RevisionFile);
        return File.Exists(file) && int.TryParse(File.ReadAllText(file), out var revision) ? revision : 0;
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
}
