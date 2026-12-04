using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Guids;
using BBT.Aether.Results;
using BBT.Aether.Users;
using BBT.Workflow.Definitions;
using BBT.Workflow.Discovery;
using System.Text.Json;
using BBT.Workflow.Gateway;
using BBT.Workflow.Instances;
using BBT.Workflow.Runtime;
using BBT.Workflow.Scripting;
using BBT.Workflow.SubFlow.PendingCorrelation;
using BBT.Workflow.Tasks;
using BBT.Workflow.Tasks.Executors;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.Tasks.Executors;

/// <summary>
/// Single-commit hop, Phase 4: a SubProcess task started inside a transition hop records the pending relation BEFORE
/// the child is started, and its correlation joins the hop (added to the running hop's aggregate, written by the hop's
/// flush — never saved mid-hop, never by a discarded hop). Outside a hop (function/extension task lists) the
/// correlation is still saved at once.
/// </summary>
public sealed class SubProcessHopCorrelationTests
{
    private const string LocalDomain = "core";
    private const string RemoteDomain = "partner";

    private readonly Guid _subInstanceId = Guid.NewGuid();
    private readonly Guid _correlationId = Guid.NewGuid();
    private readonly IRuntimeInfoProvider _runtime = Substitute.For<IRuntimeInfoProvider>();
    private readonly IInstanceCommandGateway _gateway = Substitute.For<IInstanceCommandGateway>();
    private readonly IRemoteInvokerService _remoteInvoker = Substitute.For<IRemoteInvokerService>();
    private readonly IDomainDiscoveryResolver _endpointResolver = Substitute.For<IDomainDiscoveryResolver>();
    private readonly IInstanceRepository _repository = Substitute.For<IInstanceRepository>();
    private readonly IPendingSubItemCorrelationStore _pending = Substitute.For<IPendingSubItemCorrelationStore>();
    private readonly IGuidGenerator _guids = Substitute.For<IGuidGenerator>();
    private readonly Instance _parent;

    public SubProcessHopCorrelationTests()
    {
        _runtime.Domain.Returns(LocalDomain);
        _guids.Create().Returns(_subInstanceId, _correlationId);
        _gateway.StartAsync(Arg.Any<StartInstanceInput>(), Arg.Any<CancellationToken>())
            .Returns(Result<StartInstanceOutput>.Ok(new StartInstanceOutput()));
        _endpointResolver.GetEndpointAsync(Arg.Any<string>(), Arg.Any<EndpointKind>(), Arg.Any<CancellationToken>())
            .Returns(Result.Ok(new DiscoveryEndpoint(EndpointKind.Url, new Uri("https://partner.local"), null)));
        _remoteInvoker.CreateTraceContext(Arg.Any<ScriptContext>()).Returns(new TaskTraceContext());
        _remoteInvoker.InvokeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TaskEnvelope>(),
                Arg.Any<TaskTraceContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<TaskInvocationResult>.Ok(TaskInvocationResult.Success(data: null, statusCode: 200, taskType: "x")));

        _parent = Instance.Create(Guid.NewGuid(), "parent-flow", "1.0", "parent-key");
        _parent.ChangeState(State.Create("launching", StateType.Intermediate, StateSubType.None, "Patch"));
    }

    [Fact]
    public async Task InsideAHop_RecordsThePendingRelationBeforeTheStart_AndStagesTheCorrelationOnTheHopAggregate()
    {
        using (HopDataView.Enter(_parent))
        {
            (await RunAsync(LocalDomain)).IsSuccess.ShouldBeTrue();
        }

        Received.InOrder(() =>
        {
            _pending.RecordAsync(Arg.Any<PendingSubItemCorrelation>(), Arg.Any<CancellationToken>());
            _gateway.StartAsync(Arg.Any<StartInstanceInput>(), Arg.Any<CancellationToken>());
        });
        await _pending.Received(1).RecordAsync(
            Arg.Is<PendingSubItemCorrelation>(p =>
                p.ParentInstanceId == _parent.Id
                && p.SubInstanceId == _subInstanceId
                && p.CorrelationId == _correlationId
                && p.SubFlowType == SubFlowType.SubProcess.Code
                && p.ParentState == "launching"
                && p.Domain == LocalDomain
                && p.Flow == "doc"
                && p.Version == "1.0.0"),
            Arg.Any<CancellationToken>());

        var correlation = _parent.ChildCorrelations.ShouldHaveSingleItem();
        correlation.Id.ShouldBe(_correlationId);
        correlation.SubFlowInstanceId.ShouldBe(_subInstanceId);
        // Nothing reaches the database from the task: the hop's flush writes the correlation.
        _repository.ReceivedCalls().ShouldBeEmpty();
    }

    [Fact]
    public async Task CrossDomainChild_IsRecordedOnTheParentSideBeforeTheRemoteStart()
    {
        using (HopDataView.Enter(_parent))
        {
            (await RunAsync(RemoteDomain)).IsSuccess.ShouldBeTrue();
        }

        Received.InOrder(() =>
        {
            _pending.RecordAsync(Arg.Any<PendingSubItemCorrelation>(), Arg.Any<CancellationToken>());
            _remoteInvoker.InvokeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TaskEnvelope>(),
                Arg.Any<TaskTraceContext>(), Arg.Any<CancellationToken>());
        });
        await _pending.Received(1).RecordAsync(
            Arg.Is<PendingSubItemCorrelation>(p => p.ParentInstanceId == _parent.Id && p.Domain == RemoteDomain),
            Arg.Any<CancellationToken>());
        _parent.ChildCorrelations.ShouldHaveSingleItem().SubFlowDomain.ShouldBe(RemoteDomain);
    }

    [Fact]
    public async Task APendingRecordThatCannotBeWritten_DoesNotStopTheStart()
    {
        _pending.RecordAsync(Arg.Any<PendingSubItemCorrelation>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("cache down"));

        using (HopDataView.Enter(_parent))
        {
            (await RunAsync(LocalDomain)).IsSuccess.ShouldBeTrue();
        }

        await _gateway.Received(1).StartAsync(Arg.Any<StartInstanceInput>(), Arg.Any<CancellationToken>());
        _parent.ChildCorrelations.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task OutsideAHop_TheCorrelationIsSavedAtOnce()
    {
        _repository.FindWithAllCorrelationsAsync(_parent.Id, Arg.Any<CancellationToken>()).Returns(_parent);

        (await RunAsync(LocalDomain)).IsSuccess.ShouldBeTrue();

        _parent.ChildCorrelations.ShouldHaveSingleItem();
        await _repository.Received(1).UpdateAsync(_parent, true, Arg.Any<CancellationToken>());
    }

    // ---- Phase 5B item 7: a child that finishes inside its own start ----

    private static readonly DateTime ChildDoneAt = new(2026, 12, 4, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>The terminal receiver's in-hop branch, as the inline relay of the child's terminal reaches it.</summary>
    private HopChildTerminalRecording ChildFinishes(Guid? subInstanceId = null, SubItemTerminalOutcome outcome = SubItemTerminalOutcome.Completed)
        => HopDataView.TryRecordChildTerminal(
            _parent.Id, subInstanceId ?? _subInstanceId, new HopChildTerminal(outcome, "child-done", ChildDoneAt));

    [Fact]
    public async Task ChildFinishingInsideItsStart_TheHopCreatesTheCorrelationAfterTheStart_Closed()
    {
        HopChildTerminalRecording? recording = null;
        var seenDuringStart = -1;
        var startReturnedAt = DateTime.MinValue;
        _gateway.StartAsync(Arg.Any<StartInstanceInput>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            recording = ChildFinishes();
            // Nothing joins the aggregate while the child is starting: a parallel task sees what it sees today.
            seenDuringStart = _parent.ChildCorrelations.Count;
            startReturnedAt = DateTime.UtcNow;
            return Result<StartInstanceOutput>.Ok(new StartInstanceOutput());
        });

        using (HopDataView.Enter(_parent))
        {
            (await RunAsync(LocalDomain)).IsSuccess.ShouldBeTrue();
            // The record is gone with the start: a later delivery takes the database path.
            ChildFinishes().ShouldBe(HopChildTerminalRecording.NotExpected);
        }

        recording.ShouldBe(HopChildTerminalRecording.Recorded);
        seenDuringStart.ShouldBe(0);
        var correlation = _parent.ChildCorrelations.ShouldHaveSingleItem();
        correlation.Id.ShouldBe(_correlationId);
        correlation.CreatedAt.ShouldBeGreaterThanOrEqualTo(startReturnedAt); // created after the start, as today
        correlation.IsCompleted.ShouldBeTrue();
        correlation.TerminalOutcome.ShouldBe(SubItemTerminalOutcome.Completed);
        correlation.CompletedAt.ShouldBe(ChildDoneAt);
        correlation.SettledAt.ShouldBe(ChildDoneAt);
        correlation.SubFlowCurrentState.ShouldBe("child-done");
        _repository.ReceivedCalls().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(SubItemTerminalOutcome.Faulted)]
    [InlineData(SubItemTerminalOutcome.Canceled)]
    public async Task ChildFaultingOrCancelingInsideItsStart_TheCorrelationIsCreatedWithThatOutcome(SubItemTerminalOutcome outcome)
    {
        _gateway.StartAsync(Arg.Any<StartInstanceInput>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            ChildFinishes(outcome: outcome).ShouldBe(HopChildTerminalRecording.Recorded);
            ChildFinishes(outcome: outcome).ShouldBe(HopChildTerminalRecording.Duplicate);
            return Result<StartInstanceOutput>.Ok(new StartInstanceOutput());
        });

        using (HopDataView.Enter(_parent))
        {
            (await RunAsync(LocalDomain)).IsSuccess.ShouldBeTrue();
        }

        _parent.ChildCorrelations.ShouldHaveSingleItem().TerminalOutcome.ShouldBe(outcome);
    }

    [Fact]
    public async Task AChildStillRunningWhenItsStartReturns_KeepsAnOpenCorrelation()
    {
        using (HopDataView.Enter(_parent))
        {
            (await RunAsync(LocalDomain)).IsSuccess.ShouldBeTrue();
            ChildFinishes().ShouldBe(HopChildTerminalRecording.NotExpected);
        }

        _parent.ChildCorrelations.ShouldHaveSingleItem().IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task AStartThatFailsAfterTheChildFinished_CreatesNoCorrelation_AndDropsTheStoredTerminal()
    {
        _gateway.StartAsync(Arg.Any<StartInstanceInput>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            ChildFinishes().ShouldBe(HopChildTerminalRecording.Recorded);
            return Result<StartInstanceOutput>.Fail(Error.Failure("Start:Failed", "response could not be built"));
        });

        using (HopDataView.Enter(_parent))
        {
            await RunAsync(LocalDomain);
            // Removed with the failed start, its terminal with it.
            ChildFinishes().ShouldBe(HopChildTerminalRecording.NotExpected);
        }

        _parent.ChildCorrelations.ShouldBeEmpty();
        _repository.ReceivedCalls().ShouldBeEmpty();
    }

    [Fact]
    public async Task AStartThatThrows_LeavesNoRecordAndNoCorrelation()
    {
        _gateway.StartAsync(Arg.Any<StartInstanceInput>(), Arg.Any<CancellationToken>()).Returns<Task<Result<StartInstanceOutput>>>(_ =>
        {
            ChildFinishes().ShouldBe(HopChildTerminalRecording.Recorded);
            throw new InvalidOperationException("boom");
        });

        using (HopDataView.Enter(_parent))
        {
            await RunAsync(LocalDomain);
            ChildFinishes().ShouldBe(HopChildTerminalRecording.NotExpected);
        }

        _parent.ChildCorrelations.ShouldBeEmpty();
    }

    [Fact]
    public async Task OutsideAHop_NoChildIsExpected_AndTheCorrelationIsSavedOpen()
    {
        HopChildTerminalRecording? recording = null;
        _repository.FindWithAllCorrelationsAsync(_parent.Id, Arg.Any<CancellationToken>()).Returns(_parent);
        _gateway.StartAsync(Arg.Any<StartInstanceInput>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            recording = ChildFinishes();
            return Result<StartInstanceOutput>.Ok(new StartInstanceOutput());
        });

        (await RunAsync(LocalDomain)).IsSuccess.ShouldBeTrue();

        recording.ShouldBe(HopChildTerminalRecording.NotExpected);
        _parent.ChildCorrelations.ShouldHaveSingleItem().IsCompleted.ShouldBeFalse();
        await _repository.Received(1).UpdateAsync(_parent, true, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ACrossDomainChild_IsNeverExpected()
    {
        HopChildTerminalRecording? recording = null;
        _remoteInvoker.InvokeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TaskEnvelope>(),
                Arg.Any<TaskTraceContext>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                recording = ChildFinishes();
                return Result<TaskInvocationResult>.Ok(TaskInvocationResult.Success(data: null, statusCode: 200, taskType: "x"));
            });

        using (HopDataView.Enter(_parent))
        {
            (await RunAsync(RemoteDomain)).IsSuccess.ShouldBeTrue();
        }

        recording.ShouldBe(HopChildTerminalRecording.NotExpected);
        _parent.ChildCorrelations.ShouldHaveSingleItem().IsCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task ParallelSubProcessTasksInOneHop_EachChildClosesItsOwnCorrelation()
    {
        const int count = 8;
        var subIds = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        _gateway.StartAsync(Arg.Any<StartInstanceInput>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var sub = call.Arg<StartInstanceInput>().Instance!.Id!.Value;
            // Every child is mid-start at the same time before any finishes.
            if (Interlocked.Increment(ref started) == count) both.SetResult();
            await both.Task;
            // As the receiver does: under the parent's gate.
            using (await InstanceWriteGate.AcquireAsync(_parent.Id))
            {
                ChildFinishes(sub).ShouldBe(HopChildTerminalRecording.Recorded);
            }
            return Result<StartInstanceOutput>.Ok(new StartInstanceOutput());
        });

        using (HopDataView.Enter(_parent))
        {
            var runs = subIds.Select(sub => Task.Run(() =>
            {
                var guids = Substitute.For<IGuidGenerator>();
                guids.Create().Returns(sub, Guid.NewGuid());
                return RunAsync(LocalDomain, guids);
            }));
            (await Task.WhenAll(runs)).ShouldAllBe(r => r.IsSuccess);
        }

        _parent.ChildCorrelations.Count.ShouldBe(count);
        _parent.ChildCorrelations.Select(c => c.SubFlowInstanceId).ShouldBe(subIds, ignoreOrder: true);
        _parent.ChildCorrelations.ShouldAllBe(c => c.IsCompleted && c.TerminalOutcome == SubItemTerminalOutcome.Completed);
    }

    private Task<Result<StandardTaskResponse>> RunAsync(string targetDomain, IGuidGenerator? guids = null)
    {
        var task = SubProcessTask.Create(
            $$"""{ "key": "sub-proc", "domain": "{{targetDomain}}", "flow": "doc", "version": "1.0.0" }""".ToJsonElement());
        task.SetReference(new Reference("sub-proc", LocalDomain, "sys-tasks", "1.0.0"));
        var executor = new SubProcessTaskExecutor(Substitute.For<IScriptEngine>(), _runtime, _remoteInvoker,
            _gateway, _repository, guids ?? _guids, new ConfigurationBuilder().Build(), _endpointResolver,
            Substitute.For<ICurrentUser>(), _pending, NullLogger<SubProcessTaskExecutor>.Instance);

        var scriptContext = new ScriptContext.Builder(NullLogger<ScriptContext>.Instance)
            .SetRuntime(_runtime)
            .SetWorkflow(WorkflowFactory.CreateDefault())
            .SetTransition(TransitionFactory.CreateDefault())
            .SetInstance(_parent)
            .Build();
        return executor.ExecuteAsync(
            new TaskExecutorContext(task, OnExecuteTask.Create(1, task, ScriptCode.FromNative(string.Empty)),
                scriptContext, null, TaskTrigger.OnExecute, TaskExecutionOrigin.Flow),
            CancellationToken.None);
    }
}
