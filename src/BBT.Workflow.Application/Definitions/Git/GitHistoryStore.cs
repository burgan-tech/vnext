using System.Text.Json;
using BBT.Aether.Guids;
using BBT.Aether.MultiSchema;
using BBT.Workflow.Instances;
using BBT.Workflow.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace BBT.Workflow.Definitions.Git;

/// <summary>
/// Reads and appends a domain's git push history and reads the components it is built from.
/// </summary>
/// <remarks>
/// The history is the data line of ONE instance with the reserved key
/// <see cref="InstanceConstants.GitHistoryKey"/> in the <c>sys-tasks</c> schema: no table and no schema of
/// its own. Revision <c>n</c> is the row with version <c>1.0.n</c>. Every method takes the service
/// provider to resolve from, so an append can join the transaction of the batch publish it belongs to;
/// the caller must have entered the domain scope.
/// </remarks>
public interface IGitHistoryStore
{
    /// <summary>The latest push record of the current domain, or null when the repository was never built.</summary>
    Task<GitPushRecord?> GetHeadAsync(IServiceProvider services, CancellationToken cancellationToken = default);

    /// <summary>The push record of one revision, or null.</summary>
    Task<GitPushRecord?> GetAsync(IServiceProvider services, int revision, CancellationToken cancellationToken = default);

    /// <summary>All revision numbers of the current domain, ascending.</summary>
    Task<IReadOnlyList<int>> ListRevisionsAsync(IServiceProvider services, CancellationToken cancellationToken = default);

    /// <summary>Appends <paramref name="record"/> as the next revision. Its <c>Revision</c> must be head + 1.</summary>
    Task AppendAsync(IServiceProvider services, GitPushRecord record, CancellationToken cancellationToken = default);

    /// <summary>
    /// Every component loaded in the current domain: for each key, the highest published version of each
    /// major line, with its body.
    /// </summary>
    Task<IReadOnlyList<LoadedComponent>> ReadLoadedComponentsAsync(IServiceProvider services, CancellationToken cancellationToken = default);
}

/// <inheritdoc />
public sealed class GitHistoryStore : IGitHistoryStore
{
    /// <summary>The <c>sys-*</c> flows that hold components, in the order a repository lists them.</summary>
    public static readonly IReadOnlyList<string> ComponentFlows =
    [
        RuntimeSysSchemaInfo.Flows, RuntimeSysSchemaInfo.Tasks, RuntimeSysSchemaInfo.Views,
        RuntimeSysSchemaInfo.Functions, RuntimeSysSchemaInfo.Extensions, RuntimeSysSchemaInfo.Schemas,
        RuntimeSysSchemaInfo.Mappings, RuntimeSysSchemaInfo.Agents
    ];

    private const string HostFlow = RuntimeSysSchemaInfo.Tasks;
    private const string RevisionLine = "1.0";

    private static readonly JsonSerializerOptions RecordOptions = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public async Task<GitPushRecord?> GetHeadAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        using (services.GetRequiredService<ICurrentSchema>().Change(HostFlow))
        {
            var latest = await services.GetRequiredService<IInstanceRepository>()
                .FindLatestDataByKeyAsync(InstanceConstants.GitHistoryKey, cancellationToken);
            return latest is null ? null : Read(latest);
        }
    }

    /// <inheritdoc />
    public async Task<GitPushRecord?> GetAsync(IServiceProvider services, int revision, CancellationToken cancellationToken = default)
    {
        using (services.GetRequiredService<ICurrentSchema>().Change(HostFlow))
        {
            var found = await services.GetRequiredService<IInstanceRepository>()
                .FindActiveDataAsync(InstanceConstants.GitHistoryKey, $"{RevisionLine}.{revision}", cancellationToken);
            return found?.InstanceData is null ? null : Read(found.InstanceData);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> ListRevisionsAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        using (services.GetRequiredService<ICurrentSchema>().Change(HostFlow))
        {
            var versions = await services.GetRequiredService<IInstanceRepository>()
                .GetActiveVersionsByKeyAsync(InstanceConstants.GitHistoryKey, cancellationToken);
            return versions
                .Select(v => v.Split('.'))
                .Where(p => p.Length == 3 && int.TryParse(p[2], out _))
                .Select(p => int.Parse(p[2]))
                .Order()
                .ToList();
        }
    }

    /// <inheritdoc />
    public async Task AppendAsync(IServiceProvider services, GitPushRecord record, CancellationToken cancellationToken = default)
    {
        using (services.GetRequiredService<ICurrentSchema>().Change(HostFlow))
        {
            var repository = services.GetRequiredService<IInstanceRepository>();
            var instance = await repository.FindByIdentifierForDataAppendAsync(InstanceConstants.GitHistoryKey, cancellationToken);
            if (instance is null)
            {
                instance = Instance.Create(
                    services.GetRequiredService<IGuidGenerator>().Create(), HostFlow, "1.0.0", InstanceConstants.GitHistoryKey);
                await repository.InsertAsync(instance, true, cancellationToken);
            }

            var version = $"{RevisionLine}.{record.Revision}";
            if (await repository.FindDataVersionAsync(instance.Id, version, cancellationToken) is not null)
                throw new InvalidOperationException($"Git revision {record.Revision} already exists.");

            await services.GetRequiredService<IInstanceDataWriteService>().AppendExplicitAsync(
                instance,
                services.GetRequiredService<IGuidGenerator>().Create(),
                version,
                new JsonData(JsonSerializer.SerializeToElement(record, RecordOptions)),
                cancellationToken);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LoadedComponent>> ReadLoadedComponentsAsync(
        IServiceProvider services, CancellationToken cancellationToken = default)
    {
        var schema = services.GetRequiredService<ICurrentSchema>();
        var repository = services.GetRequiredService<IInstanceRepository>();
        var components = new List<LoadedComponent>();

        foreach (var flow in ComponentFlows)
        {
            using (schema.Change(flow))
            {
                List<PublishedComponentVersion> published;
                try
                {
                    published = await repository.GetActiveComponentVersionsAsync(cancellationToken);
                }
                catch (Npgsql.PostgresException ex) when (ex.SqlState is "42P01" or "3F000")
                {
                    // A component type this database has no schema for yet (an older core package).
                    continue;
                }

                foreach (var byKey in published.GroupBy(p => p.Key, StringComparer.Ordinal))
                {
                    var versions = byKey.Select(p => p.Version).Distinct(StringComparer.Ordinal).ToList();
                    var majors = versions
                        .Select(InstanceDataVersionComparer.GetMajor)
                        .Where(m => m is not null)
                        .Distinct(StringComparer.Ordinal);

                    foreach (var major in majors)
                    {
                        var version = InstanceDataVersionComparer.FindBestMatch(versions, major);
                        if (version is null)
                            continue;

                        var found = await repository.FindActiveDataAsync(byKey.Key, version, cancellationToken);
                        if (found?.InstanceData is null)
                            continue;

                        components.Add(new LoadedComponent(
                            flow, byKey.Key, version, found.Instance.FlowVersion, [.. found.Instance.Tags],
                            found.InstanceData.Data.Json, versions));
                    }
                }
            }
        }

        return components;
    }

    private static GitPushRecord Read(InstanceData row) =>
        JsonSerializer.Deserialize<GitPushRecord>(row.Data.Json, RecordOptions)
        ?? throw new InvalidOperationException("A git history row holds no record.");
}
