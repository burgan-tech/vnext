using System;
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

    private Task<Result<StandardTaskResponse>> RunAsync(string targetDomain)
    {
        var task = SubProcessTask.Create(
            $$"""{ "key": "sub-proc", "domain": "{{targetDomain}}", "flow": "doc", "version": "1.0.0" }""".ToJsonElement());
        task.SetReference(new Reference("sub-proc", LocalDomain, "sys-tasks", "1.0.0"));
        var executor = new SubProcessTaskExecutor(Substitute.For<IScriptEngine>(), _runtime, _remoteInvoker,
            _gateway, _repository, _guids, new ConfigurationBuilder().Build(), _endpointResolver,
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
