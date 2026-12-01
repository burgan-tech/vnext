using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BBT.Workflow.Infrastructure.Execution.ResourceLock;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using StackExchange.Redis;
using Xunit;

namespace BBT.Workflow.Infrastructure.Tests.Execution.ResourceLock;

/// <summary>
/// Unit tests for <see cref="RedisResourceLockService"/>: the prefixed key and owner/TTL arguments reach
/// the script, and each script result maps onto the <c>IResourceLockService</c> contract.
/// </summary>
public sealed class RedisResourceLockServiceTests
{
    private const string ResourceKey = "seat:concert1:A1";
    private const string Owner = "instance-123";

    private readonly IDatabase _database = Substitute.For<IDatabase>();
    private readonly RedisResourceLockService _service;

    public RedisResourceLockServiceTests()
    {
        var connection = Substitute.For<IConnectionMultiplexer>();
        connection.GetDatabase(Arg.Any<int>(), Arg.Any<object?>()).Returns(_database);
        _service = new RedisResourceLockService(connection, NullLogger<RedisResourceLockService>.Instance);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public async Task AcquireAsync_maps_the_script_result(long scriptResult, bool expected)
    {
        Returns(scriptResult);

        var acquired = await _service.AcquireAsync(ResourceKey, Owner, 30, CancellationToken.None);

        acquired.ShouldBe(expected);
        await _database.Received(1).ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Is<RedisKey[]>(k => k.Single() == "wfres:" + ResourceKey),
            Arg.Is<RedisValue[]>(v => v[0] == Owner && (long)v[1] == 30_000),
            Arg.Any<CommandFlags>());
    }

    [Theory]
    [InlineData(1, true)]   // released by this owner
    [InlineData(0, true)]   // already gone: idempotent
    [InlineData(-1, false)] // held by someone else
    public async Task ReleaseAsync_maps_the_script_result(long scriptResult, bool expected)
    {
        Returns(scriptResult);

        var released = await _service.ReleaseAsync(ResourceKey, Owner, CancellationToken.None);

        released.ShouldBe(expected);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public async Task ExtendAsync_maps_the_script_result(long scriptResult, bool expected)
    {
        Returns(scriptResult);

        var extended = await _service.ExtendAsync(ResourceKey, Owner, 60, CancellationToken.None);

        extended.ShouldBe(expected);
    }

    [Fact]
    public async Task Non_positive_ttl_is_clamped_to_one_second_instead_of_a_redis_error()
    {
        Returns(1);

        await _service.AcquireAsync(ResourceKey, Owner, 0, CancellationToken.None);

        await _database.Received(1).ScriptEvaluateAsync(
            Arg.Any<string>(),
            Arg.Any<RedisKey[]>(),
            Arg.Is<RedisValue[]>(v => (long)v[1] == 1_000),
            Arg.Any<CommandFlags>());
    }

    private void Returns(long scriptResult)
    {
        _database
            .ScriptEvaluateAsync(Arg.Any<string>(), Arg.Any<RedisKey[]>(), Arg.Any<RedisValue[]>(), Arg.Any<CommandFlags>())
            .Returns(RedisResult.Create((RedisValue)scriptResult));
    }
}
