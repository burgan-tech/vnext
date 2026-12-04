using System;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.MultiSchema;
using BBT.Workflow.Data;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Testcontainers.PostgreSql;
using Xunit;

namespace BBT.Workflow.Domains.Instances;

/// <summary>
/// The instance-GET fingerprint projection against a real PostgreSQL: the compiled and the uncompiled forms return
/// exactly what <see cref="InstanceGetFingerprint.FromInstance"/> takes from the loaded aggregate, so the 304 fast path
/// and the full path compute the same ETag. Id-then-key resolution mirrors the other fingerprints.
/// </summary>
public sealed class InstanceGetFingerprintQueryTests : IAsyncLifetime
{
    private const string Flow = "get-fingerprint-flow";

    private PostgreSqlContainer _postgres = null!;
    private string _connectionString = null!;

    async Task IAsyncLifetime.InitializeAsync()
    {
        _postgres = new PostgreSqlBuilder()
            .WithImage("postgres:16-alpine")
            .WithDatabase("testdb").WithUsername("test").WithPassword("test")
            .Build();
        await _postgres.StartAsync();
        _connectionString = _postgres.GetConnectionString();

        await using var ctx = CreateContext();
        await ctx.Database.EnsureCreatedAsync();
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await _postgres.StopAsync();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task Compiled_and_uncompiled_projections_equal_the_loaded_aggregate()
    {
        var instance = Instance.Create(Guid.NewGuid(), Flow, "2.0.0", "gfp-key");
        instance.AddTags(["b", "a"]);
        instance.ChangeState(State.Create("review", StateType.Intermediate, StateSubType.Human, VersionStrategy.None.Code));
        instance.SetEffectiveState("review");
        instance.ModifiedBy = "user-2";
        await SeedAsync(instance, dataSequence: 9);

        await using var ctx = CreateContext();
        var loaded = InstanceGetFingerprint.FromInstance(await ctx.Instances.AsNoTracking().SingleAsync(i => i.Id == instance.Id));
        var compiled = EfCoreInstanceRepository.CompiledFingerprintQueries.For(ctx);

        foreach (var projected in new[]
                 {
                     await EfCoreInstanceRepository.QueryInstanceFingerprintAsync(ctx.Instances.AsNoTracking(), instance.Id.ToString(), CancellationToken.None),
                     await EfCoreInstanceRepository.QueryInstanceFingerprintAsync(ctx.Instances.AsNoTracking(), "gfp-key", CancellationToken.None),
                     await compiled.GetById(ctx, instance.Id, CancellationToken.None),
                     await compiled.GetByKey(ctx, "gfp-key", CancellationToken.None)
                 })
        {
            projected.ShouldNotBeNull();
            (projected with { Tags = loaded.Tags }).ShouldBe(loaded);
            projected.Tags.ShouldBe(loaded.Tags);
        }

        loaded.DataSequence.ShouldBe(9);
        loaded.CurrentStateSubType.ShouldBe(StateSubType.Human);
        loaded.Tags.ShouldBe(["b", "a"]);
    }

    [Fact]
    public async Task By_key_returns_the_most_recent_row_and_an_unknown_identifier_returns_null()
    {
        var older = Instance.Create(Guid.NewGuid(), Flow, "1.0.0", "gfp-dup");
        await SeedAsync(older, createdAt: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var newer = Instance.Create(Guid.NewGuid(), Flow, "1.0.0", "gfp-dup");
        await SeedAsync(newer, createdAt: new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));

        await using var ctx = CreateContext();
        var compiled = EfCoreInstanceRepository.CompiledFingerprintQueries.For(ctx);

        (await compiled.GetByKey(ctx, "gfp-dup", CancellationToken.None))!.Id.ShouldBe(newer.Id);
        (await EfCoreInstanceRepository.QueryInstanceFingerprintAsync(ctx.Instances.AsNoTracking(), "gfp-dup", CancellationToken.None))!
            .Id.ShouldBe(newer.Id);
        (await compiled.GetById(ctx, Guid.NewGuid(), CancellationToken.None)).ShouldBeNull();
        (await EfCoreInstanceRepository.QueryInstanceFingerprintAsync(ctx.Instances.AsNoTracking(), "gfp-none", CancellationToken.None))
            .ShouldBeNull();
    }

    private async Task SeedAsync(Instance instance, long? dataSequence = null, DateTime? createdAt = null)
    {
        await using var ctx = CreateContext();
        ctx.Instances.Add(instance);
        await ctx.SaveChangesAsync();

        // The head columns are written by the data write service only; set them as it would.
        if (dataSequence is not null)
        {
            await ctx.Database.ExecuteSqlRawAsync(
                "UPDATE \"public\".\"Instances\" SET \"DataMajor\" = 1, \"DataMinor\" = 0, \"DataPatch\" = 0, \"DataSequence\" = {0} WHERE \"Id\" = {1}",
                dataSequence.Value, instance.Id);
        }

        if (createdAt is not null)
        {
            await ctx.Database.ExecuteSqlRawAsync(
                "UPDATE \"public\".\"Instances\" SET \"CreatedAt\" = {0} WHERE \"Id\" = {1}", createdAt.Value, instance.Id);
        }
    }

    private WorkflowDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<WorkflowDbContext>().UseNpgsql(_connectionString).Options,
            new StaticCurrentSchema("public"));
}
