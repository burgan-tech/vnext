using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.DistributedCache;
using BBT.Aether.Users;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Instances.Caching;

/// <summary>
/// Unit tests for <see cref="DataFunctionCache"/>: cache-key/ETag composition (caller scoping,
/// data-etag and flow-version sensitivity), workflow-author TTL resolution, failure-degrades-
/// to-miss behavior, and envelope JSON round-trip including the JsonElement data payload.
/// </summary>
public class DataFunctionCacheTests
{
    private const string TestDomain = "test-domain";
    private const string TestWorkflow = "test-flow";
    private const string TestInstance = "instance-1";

    private readonly IDistributedCacheService _distributedCache = Substitute.For<IDistributedCacheService>();
    private readonly ICurrentUser _currentUser = Substitute.For<ICurrentUser>();

    private DataFunctionCache CreateSut(
        InstanceFunctionCacheOptions? options = null, bool maskingEnabled = true,
        BBT.Workflow.Authorization.SchemaEncryptionOptions? encryption = null) =>
        new(_distributedCache,
            _currentUser,
            Options.Create(options ?? new InstanceFunctionCacheOptions()),
            Substitute.For<ILogger<DataFunctionCache>>(),
            Options.Create(new BBT.Workflow.Authorization.SchemaMaskingOptions { Enabled = maskingEnabled }),
            Options.Create(encryption ?? new BBT.Workflow.Authorization.SchemaEncryptionOptions()));

    private static GetInstanceDataInput CreateInput(
        IReadOnlyList<string>? roles = null,
        string[]? extensions = null,
        string? version = null,
        Dictionary<string, string?>? headers = null) => new()
    {
        Domain = TestDomain,
        Workflow = TestWorkflow,
        Instance = TestInstance,
        Roles = roles,
        Extensions = extensions,
        Version = version,
        Headers = headers ?? new Dictionary<string, string?>(),
        QueryParameters = new Dictionary<string, string?>()
    };

    private static InstanceDataFingerprint CreateFingerprint() =>
        new(Guid.Parse("22222222-2222-2222-2222-222222222222"), "test-key",
            41L, "1.0.0", "review", HasActiveSubFlow: false);

    [Fact]
    public void Options_Defaults_AreEnabledWith60SecondDefaultTtl()
    {
        var options = new InstanceFunctionCacheOptions();

        options.Enabled.ShouldBeTrue();
        options.DefaultTtlSeconds.ShouldBe(60);
    }

    [Fact]
    public void BuildKey_ContainsDomainWorkflowAndInstance()
    {
        var key = CreateSut().BuildKey(CreateInput());

        // The v2 segment is a cache generation: bump it whenever a change alters what a cached body
        // means for a given caller hash — v1 for provider-resolved caller roles, v2 for x-masking, v3 for x-encryption encrypt.
        key.ShouldStartWith($"data-fn:v4:{TestDomain}:{TestWorkflow}:{TestInstance}:");
    }

    [Fact]
    public void ComputeEtag_IsDeterministicAndRolesOrderInsensitive()
    {
        var sut = CreateSut();
        var fingerprint = CreateFingerprint();

        var etag1 = sut.ComputeEtag(CreateInput(roles: ["b", "a"]), fingerprint);
        var etag2 = sut.ComputeEtag(CreateInput(roles: ["a", "b"]), fingerprint);

        etag1.ShouldBe(etag2);
        etag1.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public void ComputeEtag_ChangesWithEveryFingerprintComponent()
    {
        var sut = CreateSut();
        var input = CreateInput();
        var fingerprint = CreateFingerprint();
        var baseline = sut.ComputeEtag(input, fingerprint);

        sut.ComputeEtag(input, fingerprint with { Id = Guid.NewGuid() }).ShouldNotBe(baseline);
        sut.ComputeEtag(input, fingerprint with { DataSequence = 42L }).ShouldNotBe(baseline);
        sut.ComputeEtag(input, fingerprint with { FlowVersion = "2.0.0" }).ShouldNotBe(baseline);
        sut.ComputeEtag(input, fingerprint with { EffectiveState = "approved" }).ShouldNotBe(baseline);
    }

    /// <summary>
    /// The case the state component exists for: a transition that writes no instance data. The data
    /// row is untouched, so <c>DataSequence</c> is identical and every other component is equal —
    /// only the state moved. Without it in the material the two reads share an ETag and the second
    /// is answered 304, handing the caller the previous state's enrichment (observed in the field as
    /// a client replaying the previous state's nextTransition and being rejected).
    /// </summary>
    [Fact]
    public void ComputeEtag_ChangesWhenOnlyTheStateMoved()
    {
        var sut = CreateSut();
        var input = CreateInput();
        var beforeHop = CreateFingerprint();
        var afterHop = beforeHop with { EffectiveState = "approved" };

        // Same instance, same data row, same flow version, same caller — only the state differs.
        afterHop.DataSequence.ShouldBe(beforeHop.DataSequence);

        sut.ComputeEtag(input, afterHop).ShouldNotBe(sut.ComputeEtag(input, beforeHop));
    }

    /// <summary>
    /// The counterpart: the state moving must NOT retire the cached body. An entry holds the
    /// field-filtered data payload only, which a data-less transition leaves untouched — folding the
    /// state into the cache identity would discard a still-correct body on every such hop
    /// (auto-transition chains included) and pay for the x-roles filtering pass again for nothing.
    /// </summary>
    [Fact]
    public void ComputeDataEtag_IsUnchangedWhenOnlyTheStateMoved()
    {
        var sut = CreateSut();
        var input = CreateInput();
        var beforeHop = CreateFingerprint();
        var afterHop = beforeHop with { EffectiveState = "approved" };

        sut.ComputeDataEtag(input, afterHop).ShouldBe(sut.ComputeDataEtag(input, beforeHop));
    }

    /// <summary>
    /// The cache identity still has to react to everything that DOES change the stored body, so the
    /// split must not have dropped a component on the way.
    /// </summary>
    [Fact]
    public void ComputeDataEtag_ChangesWithEveryBodyAffectingComponent()
    {
        var sut = CreateSut();
        var input = CreateInput();
        var fingerprint = CreateFingerprint();
        var baseline = sut.ComputeDataEtag(input, fingerprint);

        sut.ComputeDataEtag(input, fingerprint with { Id = Guid.NewGuid() }).ShouldNotBe(baseline);
        sut.ComputeDataEtag(input, fingerprint with { DataSequence = 42L }).ShouldNotBe(baseline);
        sut.ComputeDataEtag(input, fingerprint with { FlowVersion = "2.0.0" }).ShouldNotBe(baseline);
        sut.ComputeDataEtag(CreateInput(roles: ["admin"]), fingerprint).ShouldNotBe(baseline);
    }

    /// <summary>
    /// The two identities must never coincide for the same input — a single hash serving both
    /// purposes is exactly the conflation this split removes.
    /// </summary>
    [Fact]
    public void ComputeEtagAndComputeDataEtag_AreDistinct()
    {
        var sut = CreateSut();
        var input = CreateInput();
        var fingerprint = CreateFingerprint();

        sut.ComputeEtag(input, fingerprint).ShouldNotBe(sut.ComputeDataEtag(input, fingerprint));
    }

    [Fact]
    public void ComputeEtag_ChangesWithCallerScope()
    {
        var sut = CreateSut();
        var fingerprint = CreateFingerprint();

        _currentUser.ActorUserName.Returns("alice");
        var aliceEtag = sut.ComputeEtag(CreateInput(), fingerprint);

        _currentUser.ActorUserName.Returns("bob");
        var bobEtag = sut.ComputeEtag(CreateInput(), fingerprint);

        aliceEtag.ShouldNotBe(bobEtag);

        var withCulture = sut.ComputeEtag(CreateInput(headers: new Dictionary<string, string?>
        {
            ["Accept-Language"] = "tr-TR"
        }), fingerprint);
        var withVersion = sut.ComputeEtag(CreateInput(version: "1.0.0"), fingerprint);

        withCulture.ShouldNotBe(bobEtag);
        withVersion.ShouldNotBe(bobEtag);
    }

    /// <summary>
    /// Extensions are outside the caller scope: the ETag tracks the data change point and the
    /// key is shared across extension variants (the body cache only serves extensionless
    /// requests; extension demand always rebuilds fresh).
    /// </summary>
    [Fact]
    public void ComputeEtagAndBuildKey_IgnoreRequestedExtensions()
    {
        var sut = CreateSut();
        var fingerprint = CreateFingerprint();

        sut.ComputeEtag(CreateInput(extensions: ["ext-a"]), fingerprint)
            .ShouldBe(sut.ComputeEtag(CreateInput(), fingerprint));
        sut.BuildKey(CreateInput(extensions: ["ext-a"]))
            .ShouldBe(sut.BuildKey(CreateInput()));
    }

    [Fact]
    public void ResolveTtlSeconds_PrefersWorkflowAuthorValue()
    {
        var sut = CreateSut(new InstanceFunctionCacheOptions { DefaultTtlSeconds = 60 });

        sut.ResolveTtlSeconds(FunctionCacheFromJson("""{ "ttlSeconds": 120 }""")).ShouldBe(120);
        sut.ResolveTtlSeconds(FunctionCacheFromJson("""{ "ttlSeconds": null }""")).ShouldBe(60);
        sut.ResolveTtlSeconds(FunctionCacheFromJson("""{ "ttlSeconds": 0 }""")).ShouldBe(60);
        sut.ResolveTtlSeconds(FunctionCacheFromJson("""{ "ttlSeconds": -5 }""")).ShouldBe(60);
        sut.ResolveTtlSeconds(null).ShouldBe(60);
    }

    [Fact]
    public void Workflow_JsonBinding_ReadsFunctionCacheDefinition()
    {
        var json = """
                   {
                       "type": "F",
                       "config": { "functionCache": { "ttlSeconds": 120 } },
                       "labels": [], "functions": [], "features": [], "states": [],
                       "sharedTransitions": [], "extensions": [],
                       "startTransition": {"key": "start", "from": null, "target": "review", "triggerType": "Manual", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [], "view": null}
                   }
                   """;
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };

        var workflow = JsonSerializer.Deserialize<Definitions.Workflow>(json, options);

        workflow.ShouldNotBeNull();
        workflow!.Config.ShouldNotBeNull();
        workflow.Config!.FunctionCache.ShouldNotBeNull();
        workflow.Config.FunctionCache!.TtlSeconds.ShouldBe(120);
    }

    [Fact]
    public async Task GetAsync_WhenCacheThrows_ReturnsNull()
    {
        _distributedCache
            .GetAsync<DataFunctionCacheEntry>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("redis down"));

        var entry = await CreateSut().GetAsync("some-key", CancellationToken.None);

        entry.ShouldBeNull();
    }

    [Fact]
    public async Task SetAsync_WhenCacheThrows_DoesNotThrow()
    {
        _distributedCache
            .SetAsync(Arg.Any<string>(), Arg.Any<DataFunctionCacheEntry>(),
                Arg.Any<DistributedCacheEntryOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("redis down"));

        await Should.NotThrowAsync(() =>
            CreateSut().SetAsync("some-key", new DataFunctionCacheEntry(), 60, CancellationToken.None));
    }

    [Fact]
    public async Task SetAsync_UsesGivenTtl()
    {
        DistributedCacheEntryOptions? captured = null;
        _distributedCache
            .SetAsync(Arg.Any<string>(), Arg.Any<DataFunctionCacheEntry>(),
                Arg.Do<DistributedCacheEntryOptions>(o => captured = o), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var before = DateTimeOffset.UtcNow;
        await CreateSut().SetAsync("some-key", new DataFunctionCacheEntry(), 120, CancellationToken.None);
        var after = DateTimeOffset.UtcNow;

        captured.ShouldNotBeNull();
        captured!.AbsoluteExpiration.ShouldNotBeNull();
        captured.AbsoluteExpiration!.Value.ShouldBeGreaterThanOrEqualTo(before.AddSeconds(119));
        captured.AbsoluteExpiration!.Value.ShouldBeLessThanOrEqualTo(after.AddSeconds(121));
    }

    [Fact]
    public void CacheEntry_JsonRoundTrip_PreservesData()
    {
        using var doc = JsonDocument.Parse("""{ "name": "Ada", "age": 36 }""");
        var entry = new DataFunctionCacheEntry
        {
            Etag = "etag-1",
            EntityEtag = "entity-1",
            Data = doc.RootElement.Clone()
        };

        var json = JsonSerializer.Serialize(entry);
        var roundTripped = JsonSerializer.Deserialize<DataFunctionCacheEntry>(json);

        roundTripped.ShouldNotBeNull();
        roundTripped!.Etag.ShouldBe("etag-1");
        roundTripped.EntityEtag.ShouldBe("entity-1");
        roundTripped.Data.ShouldNotBeNull();
        roundTripped.Data!.Value.GetProperty("name").GetString().ShouldBe("Ada");
    }

    private static Definitions.FunctionCacheDefinition FunctionCacheFromJson(string json) =>
        JsonSerializer.Deserialize<Definitions.FunctionCacheDefinition>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        })!;

    [Fact]
    public void ComputeEtag_ContainsTheGeneration_SoAPreMaskingEtagNeverValidates()
    {
        // Recompute the v1 material by hand: id | latestDataEtag | flowVersion | callerHash. A client that
        // cached a body under v1 must get a 200, never a 304, from the fingerprint fast path.
        var sut = CreateSut();
        var input = CreateInput();
        var fingerprint = CreateFingerprint();
        var v2 = sut.ComputeEtag(input, fingerprint);
        var callerHash = sut.BuildKey(input).Split(':')[^1];
        var v1Material = string.Join('|', fingerprint.Id, fingerprint.DataSequence, fingerprint.FlowVersion, callerHash);
        var v1 = Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(v1Material)))[..32];

        v2.ShouldNotBe(v1);
    }

    [Fact]
    public void MaskingSwitch_MovesBothTheKeyAndTheEtag()
    {
        var input = CreateInput();
        var fingerprint = CreateFingerprint();
        var on = CreateSut(maskingEnabled: true);
        var off = CreateSut(maskingEnabled: false);

        off.BuildKey(input).ShouldNotBe(on.BuildKey(input));
        off.ComputeEtag(input, fingerprint).ShouldNotBe(on.ComputeEtag(input, fingerprint));
        off.BuildKey(input).ShouldStartWith("data-fn:v4-nomask:");
    }

    // ── Instance GET ETag ────────────────────────────────────────────────────

    private static GetInstanceInput CreateGetInput(string[]? extensions = null, string? language = null) => new()
    {
        Domain = TestDomain,
        Workflow = TestWorkflow,
        Instance = TestInstance,
        Extensions = extensions,
        Headers = language is null ? null : new Dictionary<string, string?> { ["Accept-Language"] = language }
    };

    private static InstanceGetFingerprint CreateGetFingerprint()
    {
        var instance = Instance.Create(Guid.Parse("8e5c3b02-4c1e-4a55-9e0b-0b8b3b1f6a11"), TestWorkflow, "1.0.0", "key-1");
        instance.CreatedAt = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        return InstanceGetFingerprint.FromInstance(instance) with { DataSequence = 7 };
    }

    [Fact]
    public void ComputeInstanceEtag_IsDeterministic_AndRolesOrderInsensitive()
    {
        var sut = CreateSut();
        var fingerprint = CreateGetFingerprint();

        var etag = sut.ComputeInstanceEtag(CreateGetInput(), ["b", "a"], fingerprint);

        etag.Length.ShouldBe(32);
        sut.ComputeInstanceEtag(CreateGetInput(), ["a", "b"], fingerprint with { Tags = [.. fingerprint.Tags] }).ShouldBe(etag);
    }

    /// <summary>
    /// Where each field of the instance GET body comes from, as far as its 304 is concerned: the
    /// <see cref="InstanceGetFingerprint"/> members whose change moves the latest-read ETag, or the reason the field needs
    /// none. A body field added without an entry here fails
    /// <see cref="InstanceGet_EveryBodyField_IsCoveredByAnEtagTerm_OrANamedExemption"/>: the 304 fast path never builds the
    /// body, so a field the ETag does not cover would be served stale behind it.
    /// </summary>
    private static readonly Dictionary<string, (string[] Members, string? Exemption)> InstanceGetBodySources = new()
    {
        ["Id"] = (["Id"], null),
        ["Key"] = (["Key"], null),
        ["Flow"] = (["Flow"], null),
        ["Domain"] = ([], "the request's domain, itself in the ETag material"),
        ["FlowVersion"] = (["FlowVersion"], null),
        ["ETag"] = ([], "the ETag itself"),
        ["EntityEtag"] = (["DataSequence"], null), // the head row's ETag: a new head row moves DataSequence
        ["Tags"] = (["Tags"], null),
        // The head row's data, exposed for the flow version's schema; roles and the masking switch are in the material.
        ["Attributes"] = (["DataSequence", "FlowVersion"], null),
        ["Extensions"] = ([], "accepted staleness: extension output is not tracked, only the requested list (caller scope)"),
        ["Metadata.CurrentState"] = (["CurrentState"], null),
        ["Metadata.EffectiveState"] = (["EffectiveState"], null),
        ["Metadata.Status"] = (["Status"], null),
        ["Metadata.EffectiveStatus"] = (["Status", "EffectiveStatus"], null), // Instance.GetEffectiveStatus
        ["Metadata.Type"] = (["Type"], null),
        ["Metadata.EffectiveStateType"] = (["EffectiveStateType"], null),
        ["Metadata.EffectiveStateSubType"] = (["EffectiveStateSubType"], null),
        ["Metadata.CurrentStateType"] = (["CurrentStateType"], null),
        ["Metadata.CurrentStateSubType"] = (["CurrentStateSubType"], null),
        ["Metadata.Stage"] = (["Stage"], null),
        ["Metadata.CompletedAt"] = (["CompletedAt"], null),
        ["Metadata.Duration"] = (["Duration"], null),
        ["Metadata.CreatedAt"] = (["CreatedAt"], null),
        ["Metadata.ModifiedAt"] = (["ModifiedAt"], null),
        ["Metadata.CreatedBy"] = (["CreatedBy"], null),
        ["Metadata.CreatedByBehalfOf"] = (["CreatedByBehalfOf"], null),
        ["Metadata.ModifiedBy"] = (["ModifiedBy"], null),
        ["Metadata.ModifiedByBehalfOf"] = (["ModifiedByBehalfOf"], null),
        ["Metadata.Incident.HasActiveIncident"] = (["HasActiveIncident"], null),
        ["Metadata.Incident.Active.Href"] = (["HasActiveIncident", "Id"], null), // plus the route's domain and workflow
        ["Metadata.Incident.History.Href"] = (["Id"], null)
    };

    [Fact]
    public void InstanceGet_EveryBodyField_IsCoveredByAnEtagTerm_OrANamedExemption()
    {
        var bodyFields = new List<string>();
        CollectLeafFields(typeof(GetInstanceOutput), prefix: null, bodyFields);

        bodyFields.ShouldBe(InstanceGetBodySources.Keys, ignoreOrder: true,
            "every GetInstanceOutput field needs an InstanceGetBodySources entry (an ETag term or a named exemption)");

        var fingerprintMembers = typeof(InstanceGetFingerprint).GetProperties().Select(p => p.Name)
            .Where(name => name != "EqualityContract").ToHashSet();
        var referenced = InstanceGetBodySources.Values.SelectMany(source => source.Members).ToHashSet();
        referenced.ShouldBeSubsetOf(fingerprintMembers);
        fingerprintMembers.ShouldBeSubsetOf(referenced, "a fingerprint member no body field reads is dead material");
        InstanceGetBodySources.Values.ShouldAllBe(source => source.Members.Length > 0 || source.Exemption != null);
    }

    [Fact]
    public void ComputeInstanceEtag_ChangesWithEveryFingerprintMember()
    {
        var sut = CreateSut();
        var fingerprint = CreateGetFingerprint();
        var input = CreateGetInput();
        var baseline = sut.ComputeInstanceEtag(input, ["maker"], fingerprint);
        var constructor = typeof(InstanceGetFingerprint).GetConstructors().MaxBy(c => c.GetParameters().Length)!;
        var parameters = constructor.GetParameters();

        foreach (var changed in parameters)
        {
            var arguments = parameters
                .Select(p => typeof(InstanceGetFingerprint).GetProperty(p.Name!)!.GetValue(fingerprint))
                .ToArray();
            arguments[changed.Position] = Different(changed.ParameterType, arguments[changed.Position]);
            var variant = (InstanceGetFingerprint)constructor.Invoke(arguments);

            sut.ComputeInstanceEtag(input, ["maker"], variant).ShouldNotBe(baseline, changed.Name);
        }

        sut.ComputeInstanceEtag(input, ["maker"], fingerprint with { DataSequence = null }).ShouldNotBe(baseline);
    }

    private static void CollectLeafFields(Type type, string? prefix, List<string> fields)
    {
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var path = prefix is null ? property.Name : $"{prefix}.{property.Name}";
            var propertyType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            var isComposite = propertyType.IsClass
                && propertyType != typeof(string)
                && propertyType != typeof(InstanceStatus)
                && propertyType != typeof(InstanceType)
                && !typeof(System.Collections.IEnumerable).IsAssignableFrom(propertyType)
                && propertyType.Namespace?.StartsWith("BBT.Workflow", StringComparison.Ordinal) == true;

            if (isComposite)
                CollectLeafFields(propertyType, path, fields);
            else
                fields.Add(path);
        }
    }

    /// <summary>A value of <paramref name="type"/> unequal to <paramref name="value"/>; a new member type must be added.</summary>
    private static object? Different(Type type, object? value)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        return underlying switch
        {
            _ when underlying == typeof(string) => (value as string ?? string.Empty) + "x",
            _ when underlying == typeof(Guid) => Guid.NewGuid(),
            _ when underlying == typeof(bool) => !(bool)value!,
            _ when underlying == typeof(long) => ((long?)value ?? 0) + 1,
            _ when underlying == typeof(DateTime) => ((DateTime?)value ?? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)).AddTicks(1),
            _ when underlying == typeof(TimeSpan) => ((TimeSpan?)value ?? TimeSpan.Zero) + TimeSpan.FromTicks(1),
            _ when underlying == typeof(IReadOnlyList<string>) => new List<string>((IReadOnlyList<string>)value!) { "x" },
            _ when underlying == typeof(InstanceStatus) => Equals(value, InstanceStatus.Busy) ? InstanceStatus.Active : InstanceStatus.Busy,
            _ when underlying == typeof(InstanceType) => Equals(value, InstanceType.Root) ? InstanceType.SubFlow : InstanceType.Root,
            _ when underlying.IsEnum => Enum.GetValues(underlying).Cast<object>().First(candidate => !candidate.Equals(value)),
            _ => throw new NotSupportedException($"Add a different value for fingerprint member type {type}.")
        };
    }

    [Fact]
    public void ComputeInstanceEtag_ChangesWithTheCallerScope_AndTheMaskingSwitch()
    {
        var sut = CreateSut();
        var fingerprint = CreateGetFingerprint();
        var baseline = sut.ComputeInstanceEtag(CreateGetInput(), ["maker"], fingerprint);

        sut.ComputeInstanceEtag(CreateGetInput(), ["checker"], fingerprint).ShouldNotBe(baseline);
        sut.ComputeInstanceEtag(CreateGetInput(extensions: ["ext-a"]), ["maker"], fingerprint).ShouldNotBe(baseline);
        sut.ComputeInstanceEtag(CreateGetInput(language: "tr-TR"), ["maker"], fingerprint).ShouldNotBe(baseline);
        CreateSut(maskingEnabled: false).ComputeInstanceEtag(CreateGetInput(), ["maker"], fingerprint).ShouldNotBe(baseline);
    }

    [Fact]
    public void ComputeInstanceEtag_DoesNotLetAFreeTextTermShiftIntoTheNext()
    {
        var sut = CreateSut();
        var fingerprint = CreateGetFingerprint();

        sut.ComputeInstanceEtag(CreateGetInput(), null, fingerprint with { CreatedBy = "a|b", CreatedByBehalfOf = "c" })
            .ShouldNotBe(sut.ComputeInstanceEtag(CreateGetInput(), null, fingerprint with { CreatedBy = "a", CreatedByBehalfOf = "b|c" }));
        sut.ComputeInstanceEtag(CreateGetInput(), null, fingerprint with { Tags = ["a,b"] })
            .ShouldNotBe(sut.ComputeInstanceEtag(CreateGetInput(), null, fingerprint with { Tags = ["a", "b"] }));
    }
}
