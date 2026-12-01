using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BBT.Aether.MultiSchema;
using BBT.Workflow.Definitions.Git;
using BBT.Workflow.Instances;
using BBT.Workflow.Runtime;
using Microsoft.Extensions.Options;

namespace BBT.Workflow.Git;

/// <summary>
/// The HTTP surface of the git host: the smart-HTTP endpoints a git client talks to
/// (<c>/{domain}.git/...</c>) and the read-only revision package endpoints (<c>/{domain}/revisions/...</c>).
/// </summary>
public static class GitEndpoints
{
    private const string UploadPack = "git-upload-pack";
    private const string ReceivePack = "git-receive-pack";
    private const string ReceiveCapabilities = "report-status side-band-64k ofs-delta agent=vnext-git/1";

    private static readonly JsonSerializerOptions ManifestOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>Maps every endpoint of the host.</summary>
    public static WebApplication MapGitEndpoints(this WebApplication app)
    {
        app.MapGet("/{domain}.git/info/refs", InfoRefsAsync);
        app.MapPost("/{domain}.git/" + UploadPack, UploadPackAsync);
        app.MapPost("/{domain}.git/" + ReceivePack, ReceivePackAsync);

        app.MapGet("/{domain}/revisions", ListRevisionsAsync);
        app.MapGet("/{domain}/revisions/latest", (string domain, HttpContext http, CancellationToken ct) => ManifestAsync(domain, null, http, ct));
        app.MapGet("/{domain}/revisions/{revision:int}", (string domain, int revision, HttpContext http, CancellationToken ct) => ManifestAsync(domain, revision, http, ct));
        app.MapGet("/{domain}/revisions/{revision:int}/archive", (string domain, int revision, HttpContext http, CancellationToken ct) => ArchiveAsync(domain, revision, http, ct));
        app.MapGet("/{domain}/revisions/{revision:int}/files/{**path}", (string domain, int revision, string path, HttpContext http, CancellationToken ct) => FileAsync(domain, revision, path, http, ct));
        // "latest" works wherever a revision number does, so a request needs no earlier answer.
        app.MapGet("/{domain}/revisions/latest/archive", (string domain, HttpContext http, CancellationToken ct) => ArchiveAsync(domain, null, http, ct));
        app.MapGet("/{domain}/revisions/latest/files/{**path}", (string domain, string path, HttpContext http, CancellationToken ct) => FileAsync(domain, null, path, http, ct));
        return app;
    }

    // ── git smart HTTP ───────────────────────────────────────────────────────

    private static async Task InfoRefsAsync(string domain, string? service, HttpContext http, CancellationToken ct)
    {
        if (service is not (UploadPack or ReceivePack))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            await http.Response.WriteAsync("Only the smart HTTP protocol is served.", ct);
            return;
        }

        var services = http.RequestServices;
        using var scope = EnterDomain(services, domain);
        var cache = services.GetRequiredService<GitRepositoryCache>();

        string repository;
        GitPushRecord head;
        using (await cache.LockAsync(domain, ct))
            (repository, head) = await cache.EnsureAsync(domain, services, ct);

        http.Response.ContentType = $"application/x-{service}-advertisement";
        http.Response.Headers.CacheControl = "no-cache";
        await http.Response.Body.WriteAsync(PktLine.Encode($"# service={service}\n"), ct);
        await http.Response.Body.WriteAsync(PktLine.Flush, ct);

        if (service == ReceivePack)
        {
            await http.Response.Body.WriteAsync(
                PktLine.Encode($"{head.Commit} {GitRepositoryCache.MainRef}\0{ReceiveCapabilities}\n"), ct);
            await http.Response.Body.WriteAsync(PktLine.Flush, ct);
            return;
        }

        await services.GetRequiredService<GitCli>().RunAsync(
            null, ["upload-pack", "--stateless-rpc", "--advertise-refs", repository], null, http.Response.Body,
            ProtocolEnvironment(http), ct);
    }

    private static async Task UploadPackAsync(string domain, HttpContext http, CancellationToken ct)
    {
        var services = http.RequestServices;
        using var scope = EnterDomain(services, domain);
        var cache = services.GetRequiredService<GitRepositoryCache>();

        string repository;
        using (await cache.LockAsync(domain, ct))
            (repository, _) = await cache.EnsureAsync(domain, services, ct);

        http.Response.ContentType = $"application/x-{UploadPack}-result";
        http.Response.Headers.CacheControl = "no-cache";
        await using var body = RequestBody(http);
        await services.GetRequiredService<GitCli>().RunAsync(
            null, ["upload-pack", "--stateless-rpc", repository], body, http.Response.Body, ProtocolEnvironment(http), ct);
    }

    private static async Task ReceivePackAsync(string domain, HttpContext http, CancellationToken ct)
    {
        var services = http.RequestServices;
        using var scope = EnterDomain(services, domain);
        var options = services.GetRequiredService<IOptions<GitHostOptions>>().Value;

        byte[] request;
        await using (var body = RequestBody(http))
        using (var buffer = new MemoryStream())
        {
            var chunk = new byte[81920];
            int read;
            while ((read = await body.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > options.MaxPushBytes)
                {
                    http.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                    await http.Response.WriteAsync($"Push larger than {options.MaxPushBytes} bytes.", ct);
                    return;
                }

                buffer.Write(chunk, 0, read);
            }

            request = buffer.ToArray();
        }

        List<byte[]> lines;
        int consumed;
        try
        {
            (lines, consumed) = PktLine.ReadUntilFlush(request);
        }
        catch (FormatException ex)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            await http.Response.WriteAsync(ex.Message, ct);
            return;
        }

        // "<old> <new> <ref>" per line; the first line also carries "\0<capabilities>".
        var commands = new List<(string Old, string New, string Ref)>();
        var capabilities = string.Empty;
        foreach (var line in lines)
        {
            var text = Encoding.UTF8.GetString(line).TrimEnd('\n');
            var nul = text.IndexOf('\0');
            if (nul >= 0)
            {
                capabilities = text[(nul + 1)..];
                text = text[..nul];
            }

            var parts = text.Split(' ', 3);
            if (parts.Length == 3)
                commands.Add((parts[0], parts[1], parts[2]));
        }

        var results = new List<(string Ref, string? Error)>();
        var messages = new List<string>();
        if (commands.Count != 1)
        {
            results.AddRange(commands.Select(c => (c.Ref, (string?)"push exactly one ref: refs/heads/main")));
            messages.Add("This repository has a single branch. Push main only: git push origin main");
        }
        else
        {
            var command = commands[0];
            var cache = services.GetRequiredService<GitRepositoryCache>();
            using (await cache.LockAsync(domain, ct))
            {
                var (repository, head) = await cache.EnsureAsync(domain, services, ct);
                GitPushOutcome outcome;
                try
                {
                    outcome = await services.GetRequiredService<GitPushService>().PushAsync(
                        domain, repository, head, command.Ref, command.Old, command.New, request[consumed..], ct);
                }
                catch (GitCommandException ex)
                {
                    outcome = new GitPushOutcome(false, "git could not process the push", [ex.Error.Trim()], null);
                }

                results.Add((command.Ref, outcome.Accepted ? null : outcome.Reason));
                messages.AddRange(outcome.Messages);
            }
        }

        var report = new MemoryStream();
        report.Write(PktLine.Encode("unpack ok\n"));
        foreach (var (name, error) in results)
            report.Write(PktLine.Encode(error is null ? $"ok {name}\n" : $"ng {name} {error}\n"));
        report.Write(PktLine.Flush);

        http.Response.ContentType = $"application/x-{ReceivePack}-result";
        http.Response.Headers.CacheControl = "no-cache";
        if (!capabilities.Split(' ').Contains("side-band-64k"))
        {
            await http.Response.Body.WriteAsync(report.ToArray(), ct);
            return;
        }

        foreach (var message in messages.Where(m => m.Length > 0))
            await http.Response.Body.WriteAsync(PktLine.EncodeSideBand(2, Encoding.UTF8.GetBytes(message + "\n")), ct);
        await http.Response.Body.WriteAsync(PktLine.EncodeSideBand(1, report.ToArray()), ct);
        await http.Response.Body.WriteAsync(PktLine.Flush, ct);
    }

    // ── revision packages ────────────────────────────────────────────────────

    private static async Task<IResult> ListRevisionsAsync(string domain, HttpContext http, CancellationToken ct)
    {
        var services = http.RequestServices;
        using var scope = EnterDomain(services, domain);
        var history = services.GetRequiredService<IGitHistoryStore>();

        var items = new List<object>();
        foreach (var revision in (await history.ListRevisionsAsync(services, ct)).Reverse())
        {
            var record = await history.GetAsync(services, revision, ct);
            if (record is null)
                continue;

            items.Add(new
            {
                record.Revision, record.Commit, record.Kind, record.CreatedAt, record.Author, title = TitleOf(record),
                changed = record.Components.Count(c => c.Changed),
                url = $"{BaseUrl(http)}/{domain}/revisions/{record.Revision}"
            });
        }

        return Results.Json(items, ManifestOptions);
    }

    private static async Task<IResult> ManifestAsync(string domain, int? revision, HttpContext http, CancellationToken ct)
    {
        var services = http.RequestServices;
        using var scope = EnterDomain(services, domain);
        var history = services.GetRequiredService<IGitHistoryStore>();
        var record = revision is null
            ? await history.GetHeadAsync(services, ct)
            : await history.GetAsync(services, revision.Value, ct);

        return record is null
            ? Results.NotFound()
            : Results.Json(BuildManifest(domain, record, BaseUrl(http)), ManifestOptions);
    }

    private static async Task<IResult> ArchiveAsync(string domain, int? revision, HttpContext http, CancellationToken ct)
    {
        var services = http.RequestServices;
        using var scope = EnterDomain(services, domain);
        var history = services.GetRequiredService<IGitHistoryStore>();
        var record = revision is null
            ? await history.GetHeadAsync(services, ct)
            : await history.GetAsync(services, revision.Value, ct);
        if (record is null)
            return Results.NotFound();

        // The archive holds what the runtime LOADED at this revision: exact versions, bodies as stored.
        var schema = services.GetRequiredService<ICurrentSchema>();
        var repository = services.GetRequiredService<IInstanceRepository>();
        var archive = new MemoryStream();
        await using (var gzip = new GZipStream(archive, CompressionLevel.Optimal, leaveOpen: true))
        await using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            await AddEntryAsync(tar, "manifest.json",
                JsonSerializer.SerializeToUtf8Bytes(BuildManifest(domain, record, BaseUrl(http)), ManifestOptions), record.CreatedAt, ct);

            foreach (var component in record.Components)
            {
                InstanceAndDataModel? stored;
                using (schema.Change(component.Flow))
                    stored = await repository.FindActiveDataAsync(component.Key, component.Version, ct);
                if (stored?.InstanceData is null)
                    continue;

                var file = new JsonObject
                {
                    ["key"] = component.Key,
                    ["version"] = component.Version,
                    ["domain"] = domain,
                    ["flow"] = component.Flow,
                    ["flowVersion"] = stored.Instance.FlowVersion,
                    ["tags"] = new JsonArray(stored.Instance.Tags.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray()),
                    ["attributes"] = JsonNode.Parse(stored.InstanceData.Data.Json)
                };
                await AddEntryAsync(tar, component.Path,
                    Encoding.UTF8.GetBytes(file.ToJsonString(ManifestOptions) + "\n"), record.CreatedAt, ct);
            }
        }

        return Results.File(archive.ToArray(), "application/gzip", ArchiveName(domain, record.Revision));
    }

    private static async Task<IResult> FileAsync(string domain, int? revision, string path, HttpContext http, CancellationToken ct)
    {
        var services = http.RequestServices;
        using var scope = EnterDomain(services, domain);
        var cache = services.GetRequiredService<GitRepositoryCache>();

        string repository;
        GitPushRecord head;
        using (await cache.LockAsync(domain, ct))
            (repository, head) = await cache.EnsureAsync(domain, services, ct);

        var shown = await services.GetRequiredService<GitCli>().RunAsync(
            repository, ["cat-file", "blob", $"refs/tags/{GitRepositoryCache.TagOf(revision ?? head.Revision)}:{path}"],
            allowFailure: true, cancellationToken: ct);
        return shown.ExitCode != 0
            ? Results.NotFound()
            : Results.Bytes(shown.Output, path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "application/json" : "text/plain");
    }

    private static object BuildManifest(string domain, GitPushRecord record, string baseUrl)
    {
        var root = $"{baseUrl}/{domain}/revisions/{record.Revision}";
        return new
        {
            domain,
            commit = record.Commit,
            revision = record.Revision,
            branch = "main",
            createdAt = record.CreatedAt,
            author = record.Author,
            kind = record.Kind,
            title = TitleOf(record),
            package = new
            {
                tag = GitRepositoryCache.TagOf(record.Revision),
                archive = new { name = ArchiveName(domain, record.Revision), url = $"{root}/archive" }
            },
            components = record.Components.Select(c => new
            {
                type = c.Type,
                flow = c.Flow,
                key = c.Key,
                version = c.Version,
                tag = $"{c.Flow}/{c.Key}@{c.Version}",
                hash = c.Hash,
                path = c.Path,
                changed = c.Changed,
                level = c.Level,
                reasons = c.Reasons,
                file = new { commit = c.FileCommit, raw = $"{root}/files/{c.Path}" }
            })
        };
    }

    private static string TitleOf(GitPushRecord record)
    {
        var changed = record.Components.Where(c => c.Changed).ToList();
        var what = changed.Count switch
        {
            0 => record.Kind == GitPushKinds.Baseline ? "baseline" : "no component changed",
            1 => $"{changed[0].Key} {changed[0].Version}",
            _ => $"{changed[0].Key} {changed[0].Version} and {changed.Count - 1} more"
        };
        return $"rev {record.Revision} · {what}";
    }

    private static string ArchiveName(string domain, int revision) => $"{domain}-runtime-rev-{revision}.tgz";

    private static async Task AddEntryAsync(TarWriter tar, string name, byte[] content, DateTime modified, CancellationToken ct)
    {
        var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
        {
            DataStream = new MemoryStream(content),
            ModificationTime = new DateTimeOffset(DateTime.SpecifyKind(modified, DateTimeKind.Utc))
        };
        await tar.WriteEntryAsync(entry, ct);
    }

    // ── shared ───────────────────────────────────────────────────────────────

    private static IDisposable EnterDomain(IServiceProvider services, string domain)
    {
        var runtime = services.GetRequiredService<IRuntimeInfoProvider>();
        runtime.Check(domain);
        return runtime.UseDomain(domain);
    }

    private static Stream RequestBody(HttpContext http) =>
        string.Equals(http.Request.Headers.ContentEncoding, "gzip", StringComparison.OrdinalIgnoreCase)
            ? new GZipStream(http.Request.Body, CompressionMode.Decompress)
            : http.Request.Body;

    private static Dictionary<string, string>? ProtocolEnvironment(HttpContext http)
    {
        var protocol = http.Request.Headers["Git-Protocol"].ToString();
        return protocol.Length == 0 || protocol.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '=' or ':' or '.' or '-'))
            ? null
            : new Dictionary<string, string> { ["GIT_PROTOCOL"] = protocol };
    }

    private static string BaseUrl(HttpContext http)
    {
        var configured = http.RequestServices.GetRequiredService<IOptions<GitHostOptions>>().Value.PublicBaseUrl;
        return string.IsNullOrWhiteSpace(configured)
            ? $"{http.Request.Scheme}://{http.Request.Host}"
            : configured.TrimEnd('/');
    }
}
