using System;
using System.Collections.Generic;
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
/// Unit tests for <see cref="StateFunctionCache"/>: cache-key composition (caller scoping),
/// TTL propagation, failure-degrades-to-miss behavior, and envelope JSON round-trip.
/// </summary>
public class StateFunctionCacheTests
{
    private const string TestDomain = "test-domain";
    private const string TestWorkflow = "test-flow";
    private const string TestInstance = "instance-1";

    private readonly IDistributedCacheService _distributedCache = Substitute.For<IDistributedCacheService>();
    private readonly ICurrentUser _currentUser = Substitute.For<ICurrentUser>();

    private StateFunctionCache CreateSut(StateFunctionCacheOptions? options = null) =>
        new(_distributedCache,
            _currentUser,
            Options.Create(options ?? new StateFunctionCacheOptions()),
            Substitute.For<ILogger<StateFunctionCache>>());

    private static GetInstanceStateInput CreateInput(
        string? role = null,
        IReadOnlyList<string>? roles = null,
        string[]? extensions = null,
        string? version = null,
        Dictionary<string, string?>? headers = null) => new()
    {
        Domain = TestDomain,
        Workflow = TestWorkflow,
        Instance = TestInstance,
        Role = role,
        Roles = roles,
        Extensions = extensions,
        Version = version,
        Headers = headers ?? new Dictionary<string, string?>(),
        QueryParams = new Dictionary<string, string?>()
    };

    [Fact]
    public void Options_Defaults_AreEnabledWith60SecondTtl()
    {
        var options = new StateFunctionCacheOptions();

        options.Enabled.ShouldBeTrue();
        options.TtlSeconds.ShouldBe(60);
    }

    [Fact]
    public void BuildKey_ContainsResponseShapeVersionDomainWorkflowAndInstance()
    {
        var key = CreateSut().BuildKey(CreateInput());

        // The response-shape version segment is part of the key so that a runtime change to the
        // state body (v2 added the workflow-level updateData/exit transitions; v3 the workflow's
        // `functions` discovery links; v4 replaced that list with a hasFunctions flag plus a catalog
        // link; v6 started listing scheduled transitions inside transitions as kind:"scheduled"
        // entries with executeAtUtc; v7 gave scheduled entries the uniform href/view/schema links
        // with hardcoded-false flags and retired entries written before caller roles became
        // provider-resolved; v8 added the always-present `incident` block; v9 turned that block's
        // content into links; v10 added the `timeout` block; v11 made the `interaction` block's
        // PRESENCE follow whether an acknowledge is actually pending rather than whether the state
        // declares one; v12 added `annotations` to scheduled entries and the `timeout` block; v13
        // restored the block for a non-terminating long poll, which never arms an acknowledge; v14
        // added `labels` and a `target` object to every transitions[] entry, plus `stateSubType` and
        // `stateLabels`; v16 put the instance row's DataSequence in the ETag material) cannot
        // be served from entries written by an earlier build.
        // Bump this literal in the same commit as ResponseShapeVersion — the assertion exists to make
        // a silent shape change impossible.
        key.ShouldStartWith($"state-fn:v16:{TestDomain}:{TestWorkflow}:{TestInstance}:");
    }

    [Fact]
    public void BuildKey_IsRolesOrderInsensitive()
    {
        var sut = CreateSut();

        var key1 = sut.BuildKey(CreateInput(roles: ["backoffice", "admin"]));
        var key2 = sut.BuildKey(CreateInput(roles: ["admin", "backoffice"]));

        key1.ShouldBe(key2);
    }

    [Fact]
    public void BuildKey_DiffersByRoles()
    {
        var sut = CreateSut();

        var key1 = sut.BuildKey(CreateInput(roles: ["admin"]));
        var key2 = sut.BuildKey(CreateInput(roles: ["backoffice"]));

        key1.ShouldNotBe(key2);
    }

    [Fact]
    public void BuildKey_DiffersByActorIdentity()
    {
        var sut = CreateSut();

        _currentUser.ActorUserName.Returns("alice");
        var key1 = sut.BuildKey(CreateInput());

        _currentUser.ActorUserName.Returns("bob");
        var key2 = sut.BuildKey(CreateInput());

        key1.ShouldNotBe(key2);
    }

    [Fact]
    public void BuildKey_DiffersByCulture()
    {
        var sut = CreateSut();

        var key1 = sut.BuildKey(CreateInput(headers: new Dictionary<string, string?>
        {
            ["Accept-Language"] = "tr-TR"
        }));
        var key2 = sut.BuildKey(CreateInput(headers: new Dictionary<string, string?>
        {
            ["Accept-Language"] = "en-US"
        }));

        key1.ShouldNotBe(key2);
    }

    [Fact]
    public void BuildKey_DiffersByExtensionsAndVersion()
    {
        var sut = CreateSut();

        var baseline = sut.BuildKey(CreateInput());
        var withExtensions = sut.BuildKey(CreateInput(extensions: ["ext-a"]));
        var withVersion = sut.BuildKey(CreateInput(version: "2.0.0"));

        withExtensions.ShouldNotBe(baseline);
        withVersion.ShouldNotBe(baseline);
    }

    [Fact]
    public async Task GetAsync_WhenCacheThrows_ReturnsNull()
    {
        _distributedCache
            .GetAsync<StateFunctionCacheEntry>(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("redis down"));

        var entry = await CreateSut().GetAsync("some-key", CancellationToken.None);

        entry.ShouldBeNull();
    }

    [Fact]
    public async Task SetAsync_WhenCacheThrows_DoesNotThrow()
    {
        _distributedCache
            .SetAsync(Arg.Any<string>(), Arg.Any<StateFunctionCacheEntry>(),
                Arg.Any<DistributedCacheEntryOptions>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("redis down"));

        await Should.NotThrowAsync(() =>
            CreateSut().SetAsync("some-key", new StateFunctionCacheEntry(), CancellationToken.None));
    }

    [Fact]
    public async Task SetAsync_UsesConfiguredTtl()
    {
        DistributedCacheEntryOptions? captured = null;
        _distributedCache
            .SetAsync(Arg.Any<string>(), Arg.Any<StateFunctionCacheEntry>(),
                Arg.Do<DistributedCacheEntryOptions>(o => captured = o), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var sut = CreateSut(new StateFunctionCacheOptions { TtlSeconds = 120 });
        var before = DateTimeOffset.UtcNow;
        await sut.SetAsync("some-key", new StateFunctionCacheEntry(), CancellationToken.None);
        var after = DateTimeOffset.UtcNow;

        captured.ShouldNotBeNull();
        captured!.AbsoluteExpiration.ShouldNotBeNull();
        captured.AbsoluteExpiration!.Value.ShouldBeGreaterThanOrEqualTo(before.AddSeconds(119));
        captured.AbsoluteExpiration!.Value.ShouldBeLessThanOrEqualTo(after.AddSeconds(121));
    }

    [Fact]
    public void CacheEntry_JsonRoundTrip_PreservesEtagsAndOutput()
    {
        var entry = new StateFunctionCacheEntry
        {
            Etag = "etag-1",
            EntityEtag = "entity-1",
            Output = new GetInstanceStateOutput
            {
                State = "review",
                StateType = "intermediate",
                Status = InstanceStatus.Active,
                Transitions = [],
                ActiveCorrelations = []
            }
        };

        var json = JsonSerializer.Serialize(entry);
        var roundTripped = JsonSerializer.Deserialize<StateFunctionCacheEntry>(json);

        roundTripped.ShouldNotBeNull();
        roundTripped!.Etag.ShouldBe("etag-1");
        roundTripped.EntityEtag.ShouldBe("entity-1");
        roundTripped.Output.State.ShouldBe("review");
        roundTripped.Output.Status.ShouldBe(InstanceStatus.Active);
    }

    [Fact]
    public void ComputeEtag_IsDeterministic()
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
        sut.ComputeEtag(input, fingerprint with { EffectiveState = "approved" }).ShouldNotBe(baseline);
        sut.ComputeEtag(input, fingerprint with { Status = InstanceStatus.Busy }).ShouldNotBe(baseline);
        sut.ComputeEtag(input, fingerprint with { EffectiveStatus = InstanceStatus.Busy }).ShouldNotBe(baseline);
        sut.ComputeEtag(input, fingerprint with { FlowVersion = "2.0.0" }).ShouldNotBe(baseline);
    }

    /// <summary>
    /// The response body carries the full correlation set, so every way that set can change must move the
    /// ETag even though the instance's own state, status and flow version are untouched. Without this a
    /// long-polling client would keep receiving 304 and never see a sub item start, finish or advance.
    /// </summary>
    [Fact]
    public void ComputeEtag_ChangesWithEveryCorrelationSetMutation()
    {
        var sut = CreateSut();
        var input = CreateInput();
        var fingerprint = CreateFingerprint(
            correlationCount: 2,
            completedCorrelationCount: 1,
            lastCorrelationCompletedAt: new DateTime(2026, 4, 5, 6, 7, 8, DateTimeKind.Utc),
            lastSubFlowStateChangedAt: new DateTime(2026, 4, 5, 6, 7, 7, DateTimeKind.Utc));
        var baseline = sut.ComputeEtag(input, fingerprint);

        // A new sub item started.
        sut.ComputeEtag(input, fingerprint with { CorrelationCount = 3 }).ShouldNotBe(baseline);
        // A sub item terminated (or a completion was reverted) without changing the total.
        sut.ComputeEtag(input, fingerprint with { CompletedCorrelationCount = 2 }).ShouldNotBe(baseline);
        // Revert-then-recomplete leaves both counts as they were; the timestamp separates them.
        sut.ComputeEtag(input, fingerprint with
        {
            LastCorrelationCompletedAt = new DateTime(2026, 4, 5, 6, 7, 9, DateTimeKind.Utc)
        }).ShouldNotBe(baseline);
        // A sub item advanced its own state — no count moves.
        sut.ComputeEtag(input, fingerprint with
        {
            LastSubFlowStateChangedAt = new DateTime(2026, 4, 5, 6, 7, 10, DateTimeKind.Utc)
        }).ShouldNotBe(baseline);
    }

    /// <summary>
    /// The counterpart guarantee: an unchanged correlation set must reproduce the same ETag, so a quiet
    /// instance keeps answering 304 instead of re-sending the body on every poll.
    /// </summary>
    [Fact]
    public void ComputeEtag_IsStableForAnUnchangedCorrelationSet()
    {
        var sut = CreateSut();
        var input = CreateInput();
        var completedAt = new DateTime(2026, 4, 5, 6, 7, 8, DateTimeKind.Utc);

        var first = sut.ComputeEtag(input, CreateFingerprint(
            correlationCount: 2, completedCorrelationCount: 1, lastCorrelationCompletedAt: completedAt));
        var second = sut.ComputeEtag(input, CreateFingerprint(
            correlationCount: 2, completedCorrelationCount: 1, lastCorrelationCompletedAt: completedAt));

        second.ShouldBe(first);
    }

    /// <summary>
    /// Counts must not collapse into one another in the hash material: 2 total / 1 completed must never
    /// hash the same as 1 total / 2 completed (a naive concatenation would let "21" collide with "12").
    /// </summary>
    [Fact]
    public void ComputeEtag_DoesNotConflateCorrelationCounts()
    {
        var sut = CreateSut();
        var input = CreateInput();

        var twoOfOne = sut.ComputeEtag(input,
            CreateFingerprint(correlationCount: 21, completedCorrelationCount: 1));
        var oneOfTwo = sut.ComputeEtag(input,
            CreateFingerprint(correlationCount: 2, completedCorrelationCount: 11));

        oneOfTwo.ShouldNotBe(twoOfOne);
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
    }

    [Fact]
    public void ComputeEtag_SubFlowOverload_FoldsDisplayedStateAndStatusIntoHash()
    {
        var sut = CreateSut();
        var input = CreateInput();
        var fingerprint = CreateFingerprint();
        var plain = sut.ComputeEtag(input, fingerprint);

        var subFlowActive = sut.ComputeEtag(input, fingerprint, new GetInstanceStateOutput
        {
            State = "sub-review",
            Status = InstanceStatus.Active
        });
        var subFlowBusy = sut.ComputeEtag(input, fingerprint, new GetInstanceStateOutput
        {
            State = "sub-review",
            Status = InstanceStatus.Busy
        });

        // Subflow Busy/Active flips within the same subflow state must produce distinct ETags,
        // and the subflow variant must never collide with the plain fingerprint ETag.
        subFlowActive.ShouldNotBe(plain);
        subFlowBusy.ShouldNotBe(subFlowActive);
    }

    [Fact]
    public void ComputeEtag_ChangesWhenHasActiveIncidentFlips()
    {
        // An error-boundary transition can open (Abort + transition) or close (FinalizeTransitionStep)
        // an incident without moving state or status; the body's incident block must not be served
        // from a stale 304.
        var sut = CreateSut();
        var input = CreateInput();

        var without = sut.ComputeEtag(input, CreateFingerprint(hasActiveIncident: false));
        var with = sut.ComputeEtag(input, CreateFingerprint(hasActiveIncident: true));

        with.ShouldNotBe(without);
    }

    [Fact]
    public void ComputeEtag_ChangesWhenOnlyTheDataSequenceMoves()
    {
        // An updateData writes a data row without moving state or status; the state body's data
        // links and attributes follow it, so a parked poller must not keep getting 304.
        var sut = CreateSut();
        var input = CreateInput();
        var fingerprint = CreateFingerprint();

        var before = sut.ComputeEtag(input, fingerprint with { DataSequence = 4 });
        var after = sut.ComputeEtag(input, fingerprint with { DataSequence = 5 });

        after.ShouldNotBe(before);
        sut.ComputeEtag(input, fingerprint with { DataSequence = 4 }).ShouldBe(before);
    }

    [Fact]
    public void ComputeEtag_ChangesWhenOnlyTheLongPollAckTokenClears()
    {
        // An ack-timeout resume commits the status flip first and clears the ack token in a later
        // commit. A poll that rebuilt the body between the two cached the still-armed interaction
        // block under the final ETag; observed in e2e as 45 s of hits on a stale body. With status,
        // state and everything else unchanged, the token clear alone must move the ETag.
        var sut = CreateSut();
        var input = CreateInput();
        var resumed = CreateFingerprint();

        var tokenStillArmed = sut.ComputeEtag(input, resumed with { IsAwaitingLongPollAck = true });
        var tokenCleared = sut.ComputeEtag(input, resumed with { IsAwaitingLongPollAck = false });

        tokenCleared.ShouldNotBe(tokenStillArmed);
    }

    [Fact]
    public void ComputeEtag_ChangesWhenOnlyTheEffectiveStatusMoves()
    {
        // The reported defect in one assertion: an accept that reserves a SubFlow chain flips the
        // LEAF's status and nothing else. The parent's own Status, state, correlation counts and
        // timestamps are all untouched, so EffectiveStatus is the only member that can carry that
        // flip — without it the cached body stays valid across exactly the transition it must not
        // survive.
        var sut = CreateSut();
        var input = CreateInput();
        var parked = CreateFingerprint() with { Status = InstanceStatus.Busy, HasActiveSubFlow = true };

        var beforeAccept = sut.ComputeEtag(input, parked with { EffectiveStatus = InstanceStatus.Active });
        var afterAccept = sut.ComputeEtag(input, parked with { EffectiveStatus = InstanceStatus.Busy });

        afterAccept.ShouldNotBe(beforeAccept);
    }

    /// <summary>
    /// Byte-identity pin: the key and both ETag variants for fixed inputs. A cache key or ETag that
    /// moves for an unchanged instance and caller would make every parked poller refetch (key) or,
    /// worse, never match again (ETag) — an observable contract change. Literals captured from the
    /// implementation before the caller-scope hash was memoised and the material join stopped boxing;
    /// the two ETags were re-captured once when <c>IsAwaitingLongPollAck</c> joined the material (the
    /// key did not move).
    /// </summary>
    [Fact]
    public void BuildKey_and_ComputeEtag_are_byte_identical_for_fixed_inputs()
    {
        _currentUser.Id.Returns("user-1");
        _currentUser.ActorUserName.Returns("actor-1");
        _currentUser.UserName.Returns("subject-1");
        var sut = CreateSut();
        var input = CreateInput(
            role: "maker",
            roles: ["maker", "checker"],
            extensions: ["ext-b", "ext-a"],
            version: "1.2.0",
            headers: new Dictionary<string, string?> { ["Accept-Language"] = "tr-TR" });
        var fingerprint = CreateFingerprint(
            correlationCount: 3,
            completedCorrelationCount: 2,
            lastCorrelationCompletedAt: new DateTime(2026, 1, 2, 3, 4, 5, 678, DateTimeKind.Utc),
            lastSubFlowStateChangedAt: new DateTime(2026, 2, 3, 4, 5, 6, 789, DateTimeKind.Utc),
            hasActiveIncident: true);

        var key = sut.BuildKey(input);
        var etag = sut.ComputeEtag(input, fingerprint);
        var subFlowEtag = sut.ComputeEtag(input, fingerprint with { HasActiveSubFlow = true },
            new GetInstanceStateOutput { State = "sub-review", Status = InstanceStatus.Busy });

        key.ShouldBe("state-fn:v16:test-domain:test-flow:instance-1:b543189985b3b2e3");
        etag.ShouldBe("4001e9aed5aff2936d491cc4d62854bd");
        subFlowEtag.ShouldBe("cf43b257668be76c74a1c654cbc17387");

        // Same answers on repeated calls with the same request (the per-request memo) ...
        sut.BuildKey(input).ShouldBe(key);
        sut.ComputeEtag(input, fingerprint).ShouldBe(etag);

        // ... and with a fresh, equal request object (no reliance on reference identity for the value).
        var equalInput = CreateInput(
            role: "maker",
            roles: ["checker", "maker"],
            extensions: ["ext-a", "ext-b"],
            version: "1.2.0",
            headers: new Dictionary<string, string?> { ["Accept-Language"] = "tr-TR" });
        CreateSut().BuildKey(equalInput).ShouldBe(key);
    }

    [Fact]
    public void Caller_scope_is_recomputed_when_the_caller_identity_changes_on_the_same_request_object()
    {
        var sut = CreateSut();
        var input = CreateInput();
        var fingerprint = CreateFingerprint();

        _currentUser.ActorUserName.Returns("alice");
        var aliceKey = sut.BuildKey(input);
        var aliceEtag = sut.ComputeEtag(input, fingerprint);

        _currentUser.ActorUserName.Returns("bob");
        sut.BuildKey(input).ShouldNotBe(aliceKey);
        sut.ComputeEtag(input, fingerprint).ShouldNotBe(aliceEtag);

        input.Role = "checker";
        _currentUser.ActorUserName.Returns("alice");
        sut.BuildKey(input).ShouldNotBe(aliceKey);
    }

    private static InstanceStateFingerprint CreateFingerprint(
        int correlationCount = 0,
        int completedCorrelationCount = 0,
        DateTime? lastCorrelationCompletedAt = null,
        DateTime? lastSubFlowStateChangedAt = null,
        bool hasActiveIncident = false) =>
        new(Guid.Parse("11111111-1111-1111-1111-111111111111"), "test-key", "review",
            InstanceStatus.Active, InstanceStatus.Active, "1.0.0", HasActiveSubFlow: false,
            CorrelationCount: correlationCount,
            CompletedCorrelationCount: completedCorrelationCount,
            LastCorrelationCompletedAt: lastCorrelationCompletedAt,
            LastSubFlowStateChangedAt: lastSubFlowStateChangedAt,
            HasActiveIncident: hasActiveIncident);
}
