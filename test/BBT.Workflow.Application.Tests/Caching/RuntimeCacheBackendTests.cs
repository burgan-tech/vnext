using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Uow;
using BBT.Workflow.Definitions;
using BBT.Workflow.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Caching;

/// <summary>
/// Pins that <see cref="RuntimeCacheBackend{T}"/> decides which version a request means from the version
/// strings alone and then loads exactly one body — never every stored body of the component.
/// </summary>
public sealed class RuntimeCacheBackendTests
{
    private const string Domain = CacheSetTestHarness.TestDomain;
    private const string Key = CacheSetTestHarness.TestKey;

    private readonly IRuntimeService _runtime = Substitute.For<IRuntimeService>();
    private readonly RuntimeCacheBackend<View> _sut;

    public RuntimeCacheBackendTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_runtime);
        services.AddSingleton(Substitute.For<IRuntimeInfoProvider>());
        services.AddSingleton(Substitute.For<IUnitOfWorkManager>());

        _sut = new RuntimeCacheBackend<View>(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            NullLogger<RuntimeCacheBackend<View>>.Instance);
    }

    [Fact]
    public async Task LoadVersionsAsync_ReturnsTheStoredVersionStrings()
    {
        Published("1.0.9", "1.0.123");

        var result = await _sut.LoadVersionsAsync(Domain, Key);

        result.Value!.ShouldBe(["1.0.9", "1.0.123"]);
    }

    [Fact]
    public async Task ExactVersion_LoadsTheStoredRowAlone()
    {
        Published("1.0.99", "1.0.123");
        Body("1.0.123");

        var result = await _sut.LoadAsync(Domain, Key, "1.0.123");

        result.IsSuccess.ShouldBeTrue();
        result.Value!.Version.ShouldBe("1.0.123");
        await _runtime.DidNotReceive().GetVersionsAsync<View>(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExactVersionNotPublished_IsNotFound_AndNeverAnsweredByANeighbour()
    {
        Published("1.0.99", "1.0.124");
        Body("1.0.99");
        Body("1.0.124");

        var result = await _sut.LoadAsync(Domain, Key, "1.0.123");

        result.IsSuccess.ShouldBeFalse();
        await _runtime.Received(1).GetAsync<View>(Key, "1.0.123", Arg.Any<CancellationToken>());
        await _runtime.DidNotReceive().GetVersionsAsync<View>(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("1.0", "1.0")]
    [InlineData("1", "1")]
    [InlineData("latest", "latest")]
    [InlineData(null, "latest")]
    public async Task FloatingVersion_IsResolvedByTheSingleRowLookup(string? requested, string forwarded)
    {
        _runtime.GetAsync<View>(Key, forwarded, Arg.Any<CancellationToken>())
            .Returns(CacheSetTestHarness.CreateView("1.0.123"));

        var result = await _sut.LoadAsync(Domain, Key, requested);

        result.Value!.Version.ShouldBe("1.0.123");
    }

    private void Published(params string[] versions)
        => _runtime.GetVersionsAsync<View>(Key, Arg.Any<CancellationToken>())
            .Returns(new List<string>(versions));

    private void Body(string version)
        => _runtime.GetAsync<View>(Key, version, Arg.Any<CancellationToken>())
            .Returns(CacheSetTestHarness.CreateView(version));
}
