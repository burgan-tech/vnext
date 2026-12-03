using System;
using System.Threading.Tasks;
using BBT.Aether.Domain.EntityFrameworkCore;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.Caching;
using BBT.Workflow.Data;
using BBT.Workflow.Definitions;
using BBT.Workflow.ExceptionHandling;
using BBT.Workflow.Instances;
using BBT.Workflow.Validation;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Infrastructure.Tests.Data;

/// <summary>
/// The write funnel's invariant: instance data stays a JSON object. Every write is merged into it key by key; a delta that
/// is not an object (a mapping or task output that returned an array, a string, a number or a boolean) used to be stored
/// as the WHOLE document by the canonicalizer's non-object branch — or as the raw first row of a new instance. It is now
/// refused before anything is read, locked or written. A JSON null carries nothing to merge and writes nothing.
/// </summary>
public class InstanceDataWriteServiceNonObjectDeltaTests
{
    private readonly IAetherDbContextProvider<WorkflowDbContext> _dbContextProvider =
        Substitute.For<IAetherDbContextProvider<WorkflowDbContext>>();
    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();

    public InstanceDataWriteServiceNonObjectDeltaTests()
        => _serviceProvider.GetService(typeof(IComponentCacheStore)).Returns(Substitute.For<IComponentCacheStore>());

    private InstanceDataWriteService CreateService() => new(
        _dbContextProvider,
        _serviceProvider,
        new JsonSchemaValidator(),
        Options.Create(new WorkflowExecutionOptions()),
        NullLogger<InstanceDataWriteService>.Instance);

    /// <summary>A history: none instance whose in-memory head is <paramref name="json"/> — no database involved.</summary>
    private async Task<Instance> BufferedInstanceAsync(string? json)
    {
        var instance = InstanceFactory.CreateDefault();
        instance.EnableDataBuffering();
        if (json is not null)
            await CreateService().AppendAsync(instance, new JsonData(json), VersionStrategy.IncreaseMinor);
        return instance;
    }

    [Theory]
    [InlineData("[1, 2, 3]", "array")]
    [InlineData("[]", "array")]
    [InlineData("\"secret-value\"", "string")]
    [InlineData("42", "number")]
    [InlineData("true", "boolean")]
    public async Task ANonObjectDelta_IsRefused_AndTheStoredObjectStays(string delta, string kind)
    {
        var instance = await BufferedInstanceAsync("""{"name":"Ali","documents":["a","b"]}""");
        var before = instance.DataBuffer!.Head!.Data.Json;

        var refused = await Should.ThrowAsync<InstanceDataNotAnObjectException>(() =>
            CreateService().AppendAsync(instance, new JsonData(delta), VersionStrategy.IncreaseMinor));

        refused.Code.ShouldBe(WorkflowErrorCodes.InstanceDataNotAnObject);
        refused.Message.ShouldContain($"a JSON {kind}");
        refused.Message.ShouldNotContain("secret-value"); // the kind is named, never the value
        instance.DataBuffer!.Head!.Data.Json.ShouldBe(before);
    }

    [Fact]
    public async Task ANonObjectFirstWrite_IsRefused_AndNoRowIsCreated()
    {
        // The first row of an instance is stored as given (no merge): an array start body became the whole document.
        var instance = await BufferedInstanceAsync(null);

        await Should.ThrowAsync<InstanceDataNotAnObjectException>(() =>
            CreateService().AppendAsync(instance, new JsonData("[1, 2, 3]"), VersionStrategy.IncreaseMinor));

        instance.DataBuffer!.Head.ShouldBeNull();
        instance.DataBuffer!.HasPendingChanges.ShouldBeFalse();
    }

    [Fact]
    public async Task ANonObjectDelta_IsRefusedBeforeTheDatabaseIsTouched()
    {
        var instance = InstanceFactory.CreateDefault(); // not buffered: a real append would open a transaction

        await Should.ThrowAsync<InstanceDataNotAnObjectException>(() =>
            CreateService().AppendAsync(instance, new JsonData("[1, 2, 3]"), VersionStrategy.IncreaseMinor));

        _dbContextProvider.ReceivedCalls().ShouldBeEmpty();
        _serviceProvider.ReceivedCalls().ShouldBeEmpty(); // not even the schema was loaded
    }

    [Fact]
    public async Task ANullDelta_WritesNothing_AndKeepsTheStoredObject()
    {
        var instance = await BufferedInstanceAsync("""{"name":"Ali"}""");
        var before = instance.DataBuffer!.Head!;

        var row = await CreateService().AppendAsync(instance, new JsonData("null"), VersionStrategy.IncreaseMinor);

        row.ShouldBeNull(); // the empty object merged onto the head is the head: deduplicated, no new version
        instance.DataBuffer!.Head.ShouldBeSameAs(before);
    }

    [Fact]
    public async Task ANullFirstWrite_StoresTheEmptyObject_NeverANullDocument()
    {
        // A start mapping that returned null: no throw, and the document stays an object.
        var instance = await BufferedInstanceAsync(null);

        var row = await CreateService().AppendAsync(instance, new JsonData("null"), VersionStrategy.IncreaseMinor);

        // The empty object is a first write of its own (as for a start with an empty body), never a null document.
        row.ShouldNotBeNull();
        row.Data.Json.ShouldBe("{}");
        instance.DataBuffer!.Head!.Data.JsonElement.ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Object);
    }

    [Fact]
    public async Task AnObjectDelta_StillMerges()
    {
        var instance = await BufferedInstanceAsync("""{"name":"Ali"}""");

        var row = await CreateService().AppendAsync(instance, new JsonData("""{"phone":"555"}"""), VersionStrategy.IncreaseMinor);

        row.ShouldNotBeNull();
        row.Data.JsonElement.GetProperty("name").GetString().ShouldBe("Ali");
        row.Data.JsonElement.GetProperty("phone").GetString().ShouldBe("555");
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("null", true)]
    [InlineData("[1]", false)]
    [InlineData("\"x\"", false)]
    [InlineData("1.5", false)]
    [InlineData("false", false)]
    public void RequireObjectDelta_KeepsObjects_MapsNullToEmpty_RefusesTheRest(string json, bool accepted)
    {
        if (accepted)
        {
            InstanceDataWriteService.RequireObjectDelta(Guid.NewGuid(), new JsonData(json))
                .JsonElement.ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Object);
            return;
        }

        Should.Throw<InstanceDataNotAnObjectException>(() =>
            InstanceDataWriteService.RequireObjectDelta(Guid.NewGuid(), new JsonData(json)));
    }
}
