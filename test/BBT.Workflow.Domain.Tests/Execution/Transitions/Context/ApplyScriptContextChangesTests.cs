using System;
using System.Linq;
using System.Reflection;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances;
using BBT.Workflow.Scripting;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Execution.Transitions.Context;

/// <summary>
/// Unit tests for <see cref="TransitionExecutionContext.ApplyScriptContextChanges"/> under the
/// immediate-persist model: task outputs are persisted by the write service the moment they are
/// produced, so this method no longer replays data — it only syncs the LIVE aggregate's
/// in-memory latest with the snapshot's freshest persisted row (needed when a parallel-branch
/// scope wrote through its own DbContext) and applies the non-data mutations.
/// </summary>
public class ApplyScriptContextChangesTests
{
    [Fact]
    public void Apply_SnapshotHasNewerPersistedRow_SyncsItIntoTheLiveAggregate()
    {
        var live = CreateInstanceWithLatest("1.2.1");
        var scriptContext = CreateScriptContextSnapshot(live);

        // A branch-scope persist landed on the snapshot: a REAL persisted row (identity assigned).
        var persisted = new InstanceData(
            Guid.NewGuid(), live.Id, "1.2.2", new JsonData("{\"task\":\"result\"}"), true)
        {
            Sequence = 2
        };
        scriptContext.Instance!.AcceptPersistedData(persisted);

        var context = CreateContext(live);
        context.ApplyScriptContextChanges(scriptContext);

        live.LatestData!.Id.ShouldBe(persisted.Id);
        live.DataList.Count(d => d.IsLatest).ShouldBe(1);
    }

    /// <summary>
    /// After the sync, <c>Data</c> becomes later scripts' <c>context.Body</c> (and a state-notify job payload): the row as
    /// stored, so an encrypt field is a token there — exactly as everywhere else; nothing decrypts it in place.
    /// </summary>
    [Fact]
    public void Apply_SyncedProtectedRow_ExposesTheRowAsStored()
    {
        const string token = "ENCRYPTED:AES256:i1:AQIDBAUGBwgJCgsMDQ4PEBESExQ";
        var live = CreateInstanceWithLatest("1.2.1");
        var scriptContext = CreateScriptContextSnapshot(live);
        var persisted = new InstanceData(Guid.NewGuid(), live.Id, "1.2.2",
            new JsonData($$"""{"email":"{{token}}"}"""), "seeded", true) { Sequence = 2 };
        scriptContext.Instance!.AcceptPersistedData(persisted);

        var context = CreateContext(live);
        context.ApplyScriptContextChanges(scriptContext);

        ((string)((dynamic)context.Data!).email).ShouldBe(token);
        ((string)live.Data!.email).ShouldBe(token);
    }

    [Fact]
    public void Apply_RowAlreadyInLiveAggregate_DoesNotDuplicate()
    {
        // Sequential path: EF fixup already attached the persisted row to the live aggregate.
        var live = CreateInstanceWithLatest("1.2.1");
        var scriptContext = CreateScriptContextSnapshot(live);
        var countBefore = live.DataList.Count;

        var context = CreateContext(live);
        context.ApplyScriptContextChanges(scriptContext);
        context.ApplyScriptContextChanges(scriptContext);

        live.DataList.Count.ShouldBe(countBefore);
    }

    /// <summary>
    /// An updateData's onExecute task writes its output through the script context's SNAPSHOT (short funnel, no buffer).
    /// The live aggregate is tracked by the same DbContext, so EF relationship fixup puts the persisted row into the live
    /// data list directly — without <c>AcceptPersistedData</c>: the previous head keeps <c>IsLatest</c> in memory and the
    /// live <c>DataSequence</c> still names it. The sync must still take the row as the live head, or the state's
    /// automatic rule evaluates the data from before the task (the parked gate that never fires after updateData).
    /// </summary>
    [Fact]
    public void Apply_RowAttachedByEfFixup_BecomesTheLiveHead()
    {
        var live = CreateInstanceWithLatest("1.2.0");
        var scriptContext = CreateScriptContextSnapshot(live);
        var persisted = new InstanceData(
            Guid.NewGuid(), live.Id, "1.2.1", new JsonData("{\"labUpdateCount\":3}"), true)
        {
            Sequence = 2
        };
        scriptContext.Instance!.AcceptPersistedData(persisted);
        AttachAsEfFixupWould(live, persisted);

        var context = CreateContext(live);
        context.ApplyScriptContextChanges(scriptContext);

        live.LatestData!.Id.ShouldBe(persisted.Id);
        live.DataSequence.ShouldBe(2);
        live.DataList.Count(d => d.IsLatest).ShouldBe(1);
        ((int)((dynamic)context.Data!).labUpdateCount).ShouldBe(3);
    }

    [Fact]
    public void Apply_SnapshotHeadOlderThanTheLiveHead_LeavesTheLiveHead()
    {
        var live = CreateInstanceWithLatest("1.2.0");
        var scriptContext = CreateScriptContextSnapshot(live);
        var newer = new InstanceData(Guid.NewGuid(), live.Id, "1.2.1", new JsonData("{\"n\":2}"), true) { Sequence = 2 };
        live.AcceptPersistedData(newer);

        var context = CreateContext(live);
        context.ApplyScriptContextChanges(scriptContext);

        live.LatestData!.Id.ShouldBe(newer.Id);
        live.DataSequence.ShouldBe(2);
        live.DataList.Count(d => d.IsLatest).ShouldBe(1);
    }

    [Fact]
    public void Apply_OnLatestOnlyLoadedAggregate_DoesNotThrow()
    {
        var live = CreateInstanceWithLatest("1.2.1");
        live.MarkDataPartiallyLoaded();
        var scriptContext = CreateScriptContextSnapshot(live);
        scriptContext.Instance!.AcceptPersistedData(new InstanceData(
            Guid.NewGuid(), live.Id, "1.2.2", new JsonData("{\"task\":1}"), true)
        {
            Sequence = 2
        });

        var context = CreateContext(live);

        Should.NotThrow(() => context.ApplyScriptContextChanges(scriptContext));
        live.LatestData!.Version.ShouldBe("1.2.2");
    }

    private static Instance CreateInstanceWithLatest(string version)
    {
        var instance = Instance.Create(Guid.NewGuid(), "test-flow", "1.0.0");
        instance.AcceptPersistedData(new InstanceData(
            Guid.NewGuid(), instance.Id, version, new JsonData("{\"seed\":true}"), true)
        {
            Sequence = 1
        });
        return instance;
    }

    /// <summary>
    /// What EF relationship fixup does when the write service attaches a row whose instance is tracked: it adds the row
    /// to the navigation's backing field (<c>_dataList</c>), and nothing else.
    /// </summary>
    private static void AttachAsEfFixupWould(Instance live, InstanceData row)
    {
        var field = typeof(Instance).GetField("_dataList", BindingFlags.Instance | BindingFlags.NonPublic)!;
        ((System.Collections.Generic.List<InstanceData>)field.GetValue(live)!).Add(row);
    }

    private static ScriptContext CreateScriptContextSnapshot(Instance live)
    {
        var scriptContext = new ScriptContext(NullLogger<ScriptContext>.Instance);
        scriptContext.RefreshInstance(live);
        return scriptContext;
    }

    private static TransitionExecutionContext CreateContext(Instance instance) => new()
    {
        InstanceId = instance.Id,
        Domain = "test-domain",
        WorkflowKey = instance.Flow,
        TransitionKey = "test-transition",
        Trigger = TriggerType.Manual,
        CorrelationId = Guid.NewGuid().ToString("N"),
        ExecutionChainId = Guid.NewGuid().ToString("N"),
        RequestedAt = DateTimeOffset.UtcNow,
        Workflow = Definitions.Workflow.Create(),
        Current = StateFactory.CreateDefault("current"),
        Transition = Transition.Create("test-transition", "current", "current", TriggerType.Manual, "Patch"),
        Instance = instance,
        TraceId = Guid.NewGuid().ToString("N"),
        SpanId = Guid.NewGuid().ToString("N")[..16]
    };
}
