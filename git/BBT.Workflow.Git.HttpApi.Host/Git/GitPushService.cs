using System.Text;
using System.Text.Json;
using BBT.Aether.MultiSchema;
using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.Git;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;

namespace BBT.Workflow.Git;

/// <summary>What a push did.</summary>
/// <param name="Accepted">Whether <c>main</c> moved.</param>
/// <param name="Reason">Short reason shown next to the ref when it was refused.</param>
/// <param name="Messages">Lines for the client (<c>remote: ...</c>).</param>
/// <param name="Record">The revision created, when accepted.</param>
public sealed record GitPushOutcome(bool Accepted, string? Reason, IReadOnlyList<string> Messages, GitPushRecord? Record);

/// <summary>
/// Turns a push into component versions: reads the pushed commit, decides which components changed,
/// gives each the next patch of the line its file names, publishes them all or none, and records the
/// revision in the same transaction.
/// </summary>
public sealed class GitPushService(
    GitCli git,
    GitRepositoryCache cache,
    IGitHistoryStore history,
    IDefinitionAppService definitions,
    IPublishCompletedAppService publishCompleted,
    TimeProvider timeProvider,
    IServiceProvider services,
    ILogger<GitPushService> logger)
{
    private const string ZeroId = "0000000000000000000000000000000000000000";

    /// <summary>
    /// Applies one ref update. The caller holds the domain's repository lock, has entered the domain
    /// scope and has brought the local repository to <paramref name="head"/>.
    /// </summary>
    /// <param name="domain">The domain the repository belongs to.</param>
    /// <param name="repository">Path of the domain's local repository.</param>
    /// <param name="head">The current head record.</param>
    /// <param name="refName">The ref the client updates.</param>
    /// <param name="oldId">What the client believes the ref points to.</param>
    /// <param name="newId">What the client wants it to point to.</param>
    /// <param name="pack">The pack the client sent.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<GitPushOutcome> PushAsync(
        string domain, string repository, GitPushRecord head,
        string refName, string oldId, string newId, byte[] pack,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(refName, GitRepositoryCache.MainRef, StringComparison.Ordinal))
            return Refused("only refs/heads/main can be pushed", $"{refName}: this repository has a single branch, main. Branches and tags are not accepted.");
        if (newId == ZeroId)
            return Refused("main cannot be deleted");
        if (!string.Equals(oldId, head.Commit, StringComparison.Ordinal))
            return Refused("fetch first", "main moved since your last fetch. Run `git pull --rebase` and push again.");
        if (newId == head.Commit)
            return new GitPushOutcome(true, null, ["Nothing to publish: main is already at this commit."], null);

        var quarantine = Path.Combine(Path.GetTempPath(), $"vnext-git-push-{Guid.NewGuid():N}.git");
        try
        {
            // Incoming objects go to a throwaway repository that borrows the real one's objects, so a
            // refused push leaves nothing behind.
            await git.RunAsync(null, ["init", "--quiet", "--bare", quarantine], cancellationToken: cancellationToken);
            await File.WriteAllTextAsync(
                Path.Combine(quarantine, "objects", "info", "alternates"),
                Path.Combine(repository, "objects") + "\n", cancellationToken);

            if (pack.Length > 0)
            {
                using var incoming = new MemoryStream(pack);
                var indexed = await git.RunAsync(quarantine, ["index-pack", "--stdin", "--fix-thin"], incoming,
                    allowFailure: true, cancellationToken: cancellationToken);
                if (indexed.ExitCode != 0)
                    return Refused("pack could not be read", indexed.Error.Trim());
            }

            var isCommit = await git.RunAsync(quarantine, ["cat-file", "-e", $"{newId}^{{commit}}"],
                allowFailure: true, cancellationToken: cancellationToken);
            if (isCommit.ExitCode != 0)
                return Refused("not a commit");

            var fastForward = await git.RunAsync(quarantine, ["merge-base", "--is-ancestor", oldId, newId],
                allowFailure: true, cancellationToken: cancellationToken);
            if (fastForward.ExitCode != 0)
            {
                // No common ancestor at all: the client's history is not this repository's. That is what a
                // clone looks like after the domain's history was rebuilt (a restored database, a reset).
                var related = await git.RunAsync(quarantine, ["merge-base", oldId, newId],
                    allowFailure: true, cancellationToken: cancellationToken);
                return related.ExitCode != 0
                    ? Refused("unrelated history",
                        "This clone does not belong to the current repository: the domain's git history was rebuilt",
                        "(for example the database was restored). Clone again and re-apply your changes:",
                        $"  git clone <url>/{domain}.git")
                    : Refused("non-fast-forward", "History cannot be rewritten: the pushed commit must descend from the current main.");
            }

            var (files, problems, contents) = await ReadComponentsAsync(quarantine, newId, cancellationToken);
            var plan = await PlanAsync(domain, head, files, problems, contents, cancellationToken);
            if (plan.Problems.Count > 0)
            {
                var lines = new List<string> { $"Push refused: {plan.Problems.Count} problem(s). Nothing was published." };
                lines.AddRange(plan.Problems.Select(p => $"  - {p}"));
                logger.GitPushRefused(domain, "validation failed", plan.Problems.Count);
                return new GitPushOutcome(false, "validation failed", lines, null);
            }

            // Pinned references that were moved changed files: the runtime commits them on top of the
            // pushed commit, so the repository shows exactly what was published.
            var tip = plan.Rewritten.Count == 0
                ? newId
                : await CommitRewrittenAsync(quarantine, newId, plan.Rewritten, cancellationToken);

            foreach (var component in plan.Components.Where(c => c.Changed && c.FileCommit.Length == 0))
                component.FileCommit = plan.Rewritten.ContainsKey(component.Path) ? tip : newId;

            var commitInfo = (await git.RunAsync(quarantine, ["log", "-1", "--format=%an <%ae>%n%s", newId],
                cancellationToken: cancellationToken)).Text.Split('\n', 2);

            var record = new GitPushRecord
            {
                Revision = head.Revision + 1,
                Commit = tip,
                Parent = oldId,
                Kind = GitPushKinds.Push,
                Author = commitInfo[0],
                Message = commitInfo.Length > 1 ? commitInfo[1] : string.Empty,
                CreatedAt = timeProvider.GetUtcNow().UtcDateTime,
                Pack = Convert.ToBase64String(await cache.PackAsync(quarantine, tip, oldId, null, cancellationToken)),
                Components = plan.Components
            };

            var published = await definitions.PublishBatchAsync(
                domain,
                plan.Items,
                async (transaction, ct) =>
                {
                    try
                    {
                        await history.AppendAsync(transaction, record, ct);
                        return BBT.Aether.Results.Result.Ok();
                    }
                    catch (InvalidOperationException)
                    {
                        // Another host recorded this revision first; the batch rolls back with it.
                        return BBT.Aether.Results.Result.Fail(BBT.Aether.Results.Error.Conflict(
                            WorkflowErrorCodes.ConflictWorkflow,
                            "main moved while this push was being published. Fetch and push again."));
                    }
                },
                cancellationToken);

            if (!published.IsSuccess)
            {
                var lines = new List<string> { $"Push refused: {published.Error.Message} Nothing was published." };
                lines.AddRange((published.Error.ValidationErrors ?? [])
                    .Select(e => $"  - {string.Join(", ", e.MemberNames)}: {e.ErrorMessage}"));
                return new GitPushOutcome(false, "validation failed", lines, null);
            }

            await cache.InstallAsync(repository, record, cancellationToken);
            await RunPublishCompletedAsync(domain, record, cancellationToken);
            logger.GitPushAccepted(domain, record.Revision, record.Commit, plan.Items.Count);

            var messages = new List<string> { $"Revision {record.Revision} ({GitRepositoryCache.TagOf(record.Revision)})" };
            var changed = record.Components.Where(c => c.Changed).ToList();
            if (changed.Count == 0)
                messages.Add("No component changed: nothing was published.");
            foreach (var component in changed)
            {
                messages.Add($"  {component.Flow}/{component.Key} -> {component.Version} ({component.Level})");
                messages.AddRange((component.Reasons ?? []).Select(r => $"      {r}"));
            }

            if (tip != newId)
            {
                messages.Add($"Pinned references were moved to the new versions in commit {tip[..7]}, on top of yours.");
                messages.Add("Run `git pull` before your next change.");
            }

            return new GitPushOutcome(true, null, messages, record);
        }
        finally
        {
            if (Directory.Exists(quarantine))
                Directory.Delete(quarantine, recursive: true);
        }
    }

    private static GitPushOutcome Refused(string reason, params string[] messages) =>
        new(false, reason, messages, null);

    /// <summary>Reads every component file of <paramref name="commit"/>.</summary>
    private async Task<(List<RepositoryComponent> Files, List<string> Problems, Dictionary<string, byte[]> Contents)> ReadComponentsAsync(
        string repository, string commit, CancellationToken cancellationToken)
    {
        var listing = await git.RunAsync(repository, ["ls-tree", "-r", "-z", commit], cancellationToken: cancellationToken);
        var wanted = new List<(string Path, string Blob)>();
        foreach (var entry in Encoding.UTF8.GetString(listing.Output).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = entry.IndexOf('\t');
            var meta = entry[..tab].Split(' ');
            var path = entry[(tab + 1)..];
            // Component documents, and the script files they may name by location.
            if (meta[1] == "blob"
                && (RepositoryLayout.IsCandidate(path) || path.EndsWith(".csx", StringComparison.OrdinalIgnoreCase)))
            {
                wanted.Add((path, meta[2]));
            }
        }

        var files = new List<RepositoryComponent>();
        var problems = new List<string>();
        var contents = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (wanted.Count == 0)
            return (files, problems, contents);

        using var ids = new MemoryStream(Encoding.ASCII.GetBytes(string.Join('\n', wanted.Select(c => c.Blob)) + "\n"));
        var batch = (await git.RunAsync(repository, ["cat-file", "--batch"], ids, cancellationToken: cancellationToken)).Output;

        var offset = 0;
        foreach (var (path, _) in wanted)
        {
            var newline = Array.IndexOf(batch, (byte)'\n', offset);
            var size = int.Parse(Encoding.ASCII.GetString(batch, offset, newline - offset).Split(' ')[2]);
            contents[path] = batch.AsSpan(newline + 1, size).ToArray();
            offset = newline + 1 + size + 1;
        }

        foreach (var (path, content) in contents.Where(c => RepositoryLayout.IsCandidate(c.Key)))
        {
            var (component, error) = RepositoryLayout.ParseFile(path, content, contents.GetValueOrDefault);
            if (error is not null)
                problems.Add($"{path}: {error}");
            else if (component is not null)
                files.Add(component);
        }

        return (files, problems, contents);
    }

    /// <summary>
    /// Compares the pushed components with the head revision and decides what to publish.
    /// </summary>
    private async Task<(List<PublishInput> Items, List<GitRevisionComponent> Components, List<string> Problems, Dictionary<string, byte[]> Rewritten)> PlanAsync(
        string domain, GitPushRecord head, List<RepositoryComponent> files, List<string> problems,
        Dictionary<string, byte[]> contents, CancellationToken cancellationToken)
    {
        var items = new List<PublishInput>();
        var components = new List<GitRevisionComponent>();
        var previous = head.Components.ToDictionary(
            c => RepositoryLayout.IdentityOf(c.Flow, c.Key, InstanceDataVersionComparer.GetMajor(c.Version) ?? c.Version),
            StringComparer.Ordinal);

        foreach (var duplicate in files.GroupBy(f => f.Identity, StringComparer.Ordinal).Where(g => g.Count() > 1))
            problems.Add($"{duplicate.Key}: defined in more than one file ({string.Join(", ", duplicate.Select(f => f.Path))})");

        foreach (var missing in previous.Keys.Except(files.Select(f => f.Identity), StringComparer.Ordinal))
            problems.Add($"{missing}: its file was removed. A published component cannot be deleted; restore {previous[missing].Path}.");

        var assigned = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var schema = services.GetRequiredService<ICurrentSchema>();
        var repository = services.GetRequiredService<IInstanceRepository>();

        foreach (var file in files.DistinctBy(f => f.Identity).OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            if (!string.Equals(file.Domain, domain, StringComparison.Ordinal))
                problems.Add($"{file.Path}: \"domain\" is \"{file.Domain}\", this repository is \"{domain}\"");

            var hash = RepositoryLayout.HashOf(file.Attributes, file.Tags);
            previous.TryGetValue(file.Identity, out var before);
            var sameLine = before is not null
                           && InstanceDataVersionComparer.GetMajorMinor(before.Version) == file.Line;

            // A revision recorded before tags were part of the hash holds a body-only
            // hash: when the body still matches it, decide on the tags the runtime stores.
            var unchanged = before is not null && sameLine && before.Hash == hash;
            if (!unchanged && before is not null && sameLine && before.Hash == RepositoryLayout.Hash(file.Attributes))
            {
                using (schema.Change(file.Flow))
                {
                    var loaded = (await repository.FindActiveDataAsync(file.Key, before.Version, cancellationToken))?.Instance;
                    unchanged = loaded is not null
                                && RepositoryLayout.HashOf(file.Attributes, loaded.Tags) == hash;
                }
            }

            if (unchanged)
            {
                components.Add(new GitRevisionComponent
                {
                    Type = before.Type, Flow = before.Flow, Key = before.Key, Version = before.Version, Hash = hash,
                    Path = file.Path, Changed = false, Level = "none", FileCommit = before.FileCommit
                });
                continue;
            }

            List<string> stored;
            string? beforeJson = null;
            List<string>? envelope = null;
            using (schema.Change(file.Flow))
            {
                stored = await repository.GetActiveVersionsByKeyAsync(file.Key, cancellationToken);
                if (before is not null)
                {
                    var found = await repository.FindActiveDataAsync(file.Key, before.Version, cancellationToken);
                    beforeJson = found?.InstanceData?.Data.Json;
                    if (found is not null)
                        envelope = RepositoryLayout.DescribeTagChanges(found.Instance.Tags, file.Tags);
                }
            }

            var known = assigned.TryGetValue($"{file.Flow}/{file.Key}", out var taken) ? stored.Concat(taken) : stored;
            var version = InstanceDataVersionComparer.NextPatch(known, file.Line)!;
            (assigned.TryGetValue($"{file.Flow}/{file.Key}", out var list) ? list : assigned[$"{file.Flow}/{file.Key}"] = []).Add(version);

            List<string>? reasons = null;
            if (beforeJson is not null)
            {
                var beforeNode = System.Text.Json.Nodes.JsonNode.Parse(beforeJson);
                reasons = RepositoryLayout.DescribeChanges(beforeNode, file.Attributes);
            }

            if (envelope is { Count: > 0 })
                reasons = [.. envelope, .. reasons ?? []];

            var level = before is null
                ? "new"
                : InstanceDataVersionComparer.GetMajor(before.Version) != file.Major ? "major"
                : !sameLine ? "minor"
                : "patch";

            components.Add(new GitRevisionComponent
            {
                Type = RepositoryLayout.TypeOf(file.Flow), Flow = file.Flow, Key = file.Key, Version = version, Hash = hash,
                Path = file.Path, Changed = true, Level = level, Reasons = reasons, FileCommit = string.Empty
            });
            items.Add(new PublishInput
            {
                Key = file.Key, Flow = file.Flow, Domain = domain, Version = version, FlowVersion = file.FlowVersion,
                Tags = [.. file.Tags],
                Attributes = JsonSerializer.SerializeToElement(file.Attributes)
            });
        }

        var rewritten = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (items.Count > 0 && problems.Count == 0)
            await BumpPinnedReferencesAsync(domain, files, items, components, assigned, contents, rewritten, cancellationToken);

        return (items, components, problems, rewritten);
    }

    /// <summary>
    /// A reference may pin an exact version (<c>1.0.0</c>). When the component it pins gets a new patch in
    /// that line, the pin is moved to it: the referring file is rewritten and its component published again
    /// in the same batch. A republished component is itself "changed" for whoever pins IT, so this repeats
    /// until nothing moves. A reference that names a line (<c>1.0</c>) or a major is never touched.
    /// </summary>
    private async Task BumpPinnedReferencesAsync(
        string domain, List<RepositoryComponent> files, List<PublishInput> items, List<GitRevisionComponent> components,
        Dictionary<string, List<string>> assigned, Dictionary<string, byte[]> contents, Dictionary<string, byte[]> rewritten,
        CancellationToken cancellationToken)
    {
        var schema = services.GetRequiredService<ICurrentSchema>();
        var repository = services.GetRequiredService<IInstanceRepository>();
        var published = items.ToDictionary(
            i => (i.Flow, i.Key, InstanceDataVersionComparer.GetMajorMinor(i.Version)!), i => i.Version);

        bool moved;
        do
        {
            moved = false;
            foreach (var file in files.DistinctBy(f => f.Identity).OrderBy(f => f.Path, StringComparer.Ordinal))
            {
                // Rewrite the document as the repository holds it (scripts still in their own files).
                var document = System.Text.Json.Nodes.JsonNode.Parse(contents[file.Path])!;
                var bumps = RepositoryLayout.BumpPinnedReferences(document["attributes"], domain, published);
                if (bumps.Count == 0)
                    continue;

                var bytes = RepositoryLayout.Serialize(document);
                contents[file.Path] = bytes;
                rewritten[file.Path] = bytes;
                var body = RepositoryLayout.ParseFile(file.Path, bytes, contents.GetValueOrDefault).Component!.Attributes;
                var reasons = bumps.Select(b => $"pinned reference moved: {b}").ToList();

                var entry = components.First(c => c.Flow == file.Flow && c.Key == file.Key && c.Path == file.Path);
                var item = items.FirstOrDefault(i => i.Flow == file.Flow && i.Key == file.Key && i.Version == entry.Version);
                if (item is null)
                {
                    List<string> stored;
                    using (schema.Change(file.Flow))
                        stored = await repository.GetActiveVersionsByKeyAsync(file.Key, cancellationToken);

                    var name = $"{file.Flow}/{file.Key}";
                    var known = assigned.TryGetValue(name, out var taken) ? stored.Concat(taken) : stored;
                    var version = InstanceDataVersionComparer.NextPatch(known, file.Line)!;
                    (assigned.TryGetValue(name, out var list) ? list : assigned[name] = []).Add(version);

                    entry.Version = version;
                    entry.Changed = true;
                    entry.Level = "patch";
                    entry.Reasons = reasons;
                    entry.FileCommit = string.Empty;
                    item = new PublishInput
                    {
                        Key = file.Key, Flow = file.Flow, Domain = domain, Version = version,
                        FlowVersion = file.FlowVersion, Tags = [.. file.Tags]
                    };
                    items.Add(item);
                    published[(file.Flow, file.Key, file.Line)] = version;
                }
                else
                {
                    entry.Reasons = [.. entry.Reasons ?? [], .. reasons];
                }

                entry.Hash = RepositoryLayout.HashOf(body, file.Tags);
                item.Attributes = JsonSerializer.SerializeToElement(body);
                moved = true;
            }
        } while (moved);
    }

    /// <summary>
    /// Commits <paramref name="rewritten"/> files on top of <paramref name="parent"/> as the runtime.
    /// </summary>
    /// <returns>The new commit.</returns>
    private async Task<string> CommitRewrittenAsync(
        string repository, string parent, Dictionary<string, byte[]> rewritten, CancellationToken cancellationToken)
    {
        var index = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = Path.Combine(repository, "vnext-bump-index") };
        await git.RunAsync(repository, ["read-tree", parent], environment: index, cancellationToken: cancellationToken);

        foreach (var (path, content) in rewritten.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            using var input = new MemoryStream(content);
            var blob = (await git.RunAsync(repository, ["hash-object", "-w", "--stdin"], input,
                cancellationToken: cancellationToken)).Text;
            await git.RunAsync(repository, ["update-index", "--add", "--cacheinfo", $"100644,{blob},{path}"],
                environment: index, cancellationToken: cancellationToken);
        }

        var tree = (await git.RunAsync(repository, ["write-tree"], environment: index, cancellationToken: cancellationToken)).Text;
        var identity = new Dictionary<string, string>
        {
            ["GIT_AUTHOR_NAME"] = "vnext-runtime", ["GIT_AUTHOR_EMAIL"] = "runtime@vnext.local",
            ["GIT_COMMITTER_NAME"] = "vnext-runtime", ["GIT_COMMITTER_EMAIL"] = "runtime@vnext.local"
        };
        var message = $"Move pinned references to the published versions ({rewritten.Count} file(s))";
        return (await git.RunAsync(repository, ["commit-tree", tree, "-p", parent, "-m", message],
            environment: identity, cancellationToken: cancellationToken)).Text;
    }

    private async Task RunPublishCompletedAsync(string domain, GitPushRecord record, CancellationToken cancellationToken)
    {
        try
        {
            await publishCompleted.ExecuteAsync(
                new PublishCompletedInput { Domain = domain, PackageName = "git", Version = record.Revision.ToString() },
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The components are published and recorded; the hooks only refresh derived caches.
            logger.GitPublishCompletedFailed(ex, domain, record.Revision);
        }
    }
}
