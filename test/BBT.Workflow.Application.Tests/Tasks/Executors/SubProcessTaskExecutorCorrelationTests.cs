using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Guids;
using BBT.Aether.Results;
using BBT.Workflow.Definitions;
using BBT.Workflow.Discovery;
using BBT.Workflow.Execution;
using BBT.Workflow.Gateway;
using BBT.Workflow.Instances;
using BBT.Workflow.Runtime;
using BBT.Workflow.Scripting;
using BBT.Workflow.SubFlow;
using BBT.Workflow.Tasks;
using BBT.Workflow.Tasks.Executors;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;
using TaskEnvelope = BBT.Workflow.Tasks.TaskEnvelope;
using TaskTraceContext = BBT.Workflow.Tasks.TaskTraceContext;
using TaskInvocationResult = BBT.Workflow.Tasks.TaskInvocationResult;

namespace BBT.Workflow.Application.Tests.Tasks.Executors;

/// <summary>
/// vnext#1259 — the SubProcess task records the child on its parent BEFORE it starts it (a child can end inside its own
/// start, and across domains its end has one delivery), pins the record to the resolved version after a start that
/// succeeded, and withdraws it after a start that failed or threw. Same order on the local and the remote path.
/// </summary>
public sealed class SubProcessTaskExecutorCorrelationTests
{
    private const string LocalDomain = "core";
    private const string RemoteDomain = "partner";
    private const string AuthoredVersion = "1.0";

    private readonly Instance _parent;
    private readonly ISubProcessCorrelationRecorder _recorder = Substitute.For<ISubProcessCorrelationRecorder>();
    private readonly IInstanceCommandGateway _gateway = Substitute.For<IInstanceCommandGateway>();
    private readonly IRemoteInvokerService _remote = Substitute.For<IRemoteInvokerService>();
    private readonly IDomainDiscoveryResolver _discovery = Substitute.For<IDomainDiscoveryResolver>();
    private readonly List<string> _calls = [];
    private readonly List<InstanceCorrelation> _recorded = [];
    private readonly List<int> _recordedBeforeStart = [];
    private StartInstanceInput? _localStart;
    private TaskEnvelope? _remoteStart;

    public SubProcessTaskExecutorCorrelationTests()
    {
        _parent = Instance.Create(Guid.NewGuid(), "parent-flow", "1.0", "parent-key");
        _parent.ChangeState(State.Create("spawning", StateType.Intermediate, StateSubType.None, "Patch"));

        _recorder.RecordAsync(Arg.Any<InstanceCorrelation>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var correlation = call.Arg<InstanceCorrelation>();
                _calls.Add("record");
                _recorded.Add(correlation);
                return Result<SubProcessCorrelationRecord>.Ok(new SubProcessCorrelationRecord(_parent, correlation));
            });
        _recorder.PinVersionAsync(Arg.Any<SubProcessCorrelationRecord>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _calls.Add($"pin:{call.ArgAt<string?>(1) ?? "null"}");
                return Task.CompletedTask;
            });
        _recorder.WithdrawAsync(Arg.Any<SubProcessCorrelationRecord>())
            .Returns(_ =>
            {
                _calls.Add("withdraw");
                return SubProcessCorrelationWithdrawal.Withdrawn;
            });

        _discovery.GetEndpointAsync(Arg.Any<string>(), Arg.Any<EndpointKind>(), Arg.Any<CancellationToken>())
            .Returns(Result.Ok(new DiscoveryEndpoint(EndpointKind.Url, new Uri("https://partner.local"), null)));
        _remote.CreateTraceContext(Arg.Any<ScriptContext>()).Returns(new TaskTraceContext());
    }

    // ── the order: record, then start ─────────────────────────────────────

    [Fact]
    public async Task Local_TheChildIsRecordedBeforeItIsStarted()
    {
        LocalStartAnswers(_ => Result<StartInstanceOutput>.Ok(new StartInstanceOutput { FlowVersion = "1.0.3" }));

        await RunAsync(LocalDomain);

        _calls.ShouldBe(["record", "start", "pin:1.0.3"]);
        _recordedBeforeStart.ShouldBe([1], "the start was called before its child was recorded");
        var correlation = _recorded.ShouldHaveSingleItem();
        correlation.SubFlowInstanceId.ShouldBe(_localStart!.Instance.Id!.Value);
        AssertRecordedFor(correlation, LocalDomain);
    }

    [Fact]
    public async Task Remote_TheChildIsRecordedBeforeItIsStarted()
    {
        RemoteStartAnswers(_ => Result<TaskInvocationResult>.Ok(
            TaskInvocationResult.Success(statusCode: 200, taskType: "SubProcess", metadata: RemoteVersion("1.1.0"))));

        await RunAsync(RemoteDomain);

        _calls.ShouldBe(["record", "start", "pin:1.1.0"]);
        _recordedBeforeStart.ShouldBe([1], "the start was called before its child was recorded");
        var correlation = _recorded.ShouldHaveSingleItem();
        correlation.SubFlowInstanceId.ShouldBe(BindingInstanceId(_remoteStart!));
        AssertRecordedFor(correlation, RemoteDomain);
    }

    [Fact]
    public async Task TheRecordIdsAreTheOnesTheResultReports()
    {
        LocalStartAnswers(_ => Result<StartInstanceOutput>.Ok(new StartInstanceOutput()));

        var response = await RunAsync(LocalDomain);

        var correlation = _recorded.ShouldHaveSingleItem();
        response.IsSuccess.ShouldBeTrue();
        response.Value!.IsSuccess.ShouldBeTrue();
        var data = JsonSerializer.SerializeToElement((object)response.Value.Data!);
        data.GetProperty("SubFlowInstanceId").GetGuid().ShouldBe(correlation.SubFlowInstanceId);
        data.GetProperty("CorrelationId").GetGuid().ShouldBe(correlation.Id);
    }

    // ── after a start that succeeded: pin ─────────────────────────────────

    [Fact]
    public async Task APinThatIsCancelled_NeverWithdrawsTheRecordOfAStartedChild()
    {
        // The child is started: whatever happens to the pin, its record stays (the pin sits outside the withdraw guard).
        LocalStartAnswers(_ => Result<StartInstanceOutput>.Ok(new StartInstanceOutput { FlowVersion = "1.0.3" }));
        _recorder.PinVersionAsync(Arg.Any<SubProcessCorrelationRecord>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ =>
            {
                _calls.Add("pin:cancelled");
                throw new OperationCanceledException();
            });

        await Should.ThrowAsync<OperationCanceledException>(() => RunAsync(LocalDomain));

        _calls.ShouldBe(["record", "start", "pin:cancelled"]);
        await _recorder.DidNotReceiveWithAnyArgs().WithdrawAsync(default!);
    }

    [Fact]
    public async Task Remote_NoReportedVersion_PinsNothing()
    {
        // An older remote runtime reports no version: the recorder is asked with null and keeps the authored reference.
        RemoteStartAnswers(_ => Result<TaskInvocationResult>.Ok(
            TaskInvocationResult.Success(statusCode: 200, taskType: "SubProcess")));

        await RunAsync(RemoteDomain);

        _calls.ShouldBe(["record", "start", "pin:null"]);
    }

    // ── after a start that failed: withdraw ───────────────────────────────

    [Fact]
    public async Task Local_AFailedStart_WithdrawsTheRecord()
    {
        LocalStartAnswers(_ => Result<StartInstanceOutput>.Fail(Error.Conflict("Instance:100001", "key in use")));

        var response = await RunAsync(LocalDomain);

        _calls.ShouldBe(["record", "start", "withdraw"]);
        response.Value!.IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task Local_AStartThatThrows_WithdrawsTheRecord()
    {
        // The local path turns an exception into a failed invocation itself.
        LocalStartAnswers(_ => throw new InvalidOperationException("boom"));

        var response = await RunAsync(LocalDomain);

        _calls.ShouldBe(["record", "start", "withdraw"]);
        response.Value!.IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task Remote_AFailedCall_WithdrawsTheRecord()
    {
        RemoteStartAnswers(_ => Result<TaskInvocationResult>.Fail(Error.Transient("remote_network_error", "unreachable")));

        var response = await RunAsync(RemoteDomain);

        _calls.ShouldBe(["record", "start", "withdraw"]);
        response.Value!.IsSuccess.ShouldBeFalse();
    }

    [Fact]
    public async Task Remote_AStartTheOtherDomainRefused_WithdrawsTheRecord()
    {
        RemoteStartAnswers(_ => Result<TaskInvocationResult>.Ok(
            TaskInvocationResult.Failure(error: "flow not found", statusCode: 404, taskType: "SubProcess")));

        var response = await RunAsync(RemoteDomain);

        _calls.ShouldBe(["record", "start", "withdraw"]);
        response.Value!.IsSuccess.ShouldBeFalse();
    }

    [Theory]
    [InlineData(typeof(OperationCanceledException))]
    [InlineData(typeof(TimeoutException))]
    public async Task Remote_ACallThatThrows_WithdrawsTheRecord_AndRethrows(Type exceptionType)
    {
        // A cancelled or timed-out call says nothing about whether the child started: the record is withdrawn (an end
        // that already closed it keeps it — the recorder's decision), and the exception goes on to the task.
        var exception = (Exception)Activator.CreateInstance(exceptionType, "no answer")!;
        _remote.InvokeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TaskEnvelope>(),
                Arg.Any<TaskTraceContext>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<TaskInvocationResult>>>(_ =>
            {
                _calls.Add("start");
                throw exception;
            });

        var thrown = await Should.ThrowAsync<Exception>(() => RunAsync(RemoteDomain));

        // An async method that throws an OperationCanceledException ends Canceled: the awaiter sees a TaskCanceledException.
        thrown.ShouldBeAssignableTo(exceptionType);
        _calls.ShouldBe(["record", "start", "withdraw"]);
    }

    [Fact]
    public async Task Remote_AnEndpointThatCannotBeResolved_WithdrawsTheRecord()
    {
        // The record is written before anything can fail, so every failure after it withdraws it.
        _discovery.GetEndpointAsync(Arg.Any<string>(), Arg.Any<EndpointKind>(), Arg.Any<CancellationToken>())
            .Returns(Result<DiscoveryEndpoint>.Fail(Error.NotFound("Discovery:404", "no partner")));

        var response = await RunAsync(RemoteDomain);

        _calls.ShouldBe(["record", "withdraw"]);
        response.Value!.IsSuccess.ShouldBeFalse();
        await _remote.DidNotReceiveWithAnyArgs().InvokeAsync(default!, default!, default!, default!, default);
    }

    // ── a record that could not be written: no child ──────────────────────

    [Fact]
    public async Task ARecordThatCannotBeWritten_StartsNoChild()
    {
        _recorder.RecordAsync(Arg.Any<InstanceCorrelation>(), Arg.Any<CancellationToken>())
            .Returns(Result<SubProcessCorrelationRecord>.Fail(
                Error.Failure(WorkflowErrorCodes.TriggerSubProcessExecutionFailed, "database down")));

        var response = await RunAsync(LocalDomain);

        response.IsSuccess.ShouldBeTrue();
        response.Value!.IsSuccess.ShouldBeFalse();
        response.Value.ErrorMessage.ShouldContain("database down");
        await _gateway.DidNotReceiveWithAnyArgs().StartAsync(default!, default);
        await _recorder.DidNotReceiveWithAnyArgs().WithdrawAsync(default!);
        await _recorder.DidNotReceiveWithAnyArgs().PinVersionAsync(default!, default, default);
    }

    [Fact]
    public async Task AParentWithNoStateYet_StartsNoChild()
    {
        // A start transition's onExecute runs before the first state is entered: a correlation needs the state that
        // started the child, so the task fails — before the fix only after the child was already started (an orphan).
        var stateless = Instance.Create(Guid.NewGuid(), "parent-flow", "1.0", "parent-key");

        var response = await RunAsync(LocalDomain, stateless);

        response.Value!.IsSuccess.ShouldBeFalse();
        response.Value.ErrorMessage!.ShouldContain("Failed to create correlation");
        await _recorder.DidNotReceiveWithAnyArgs().RecordAsync(default!, default);
        await _gateway.DidNotReceiveWithAnyArgs().StartAsync(default!, default);
    }

    // ── plumbing ──────────────────────────────────────────────────────────

    private void AssertRecordedFor(InstanceCorrelation correlation, string domain)
    {
        correlation.ParentInstanceId.ShouldBe(_parent.Id);
        correlation.ParentState.ShouldBe("spawning");
        correlation.SubFlowType.ShouldBe(SubFlowType.SubProcess);
        correlation.SubFlowDomain.ShouldBe(domain);
        correlation.SubFlowName.ShouldBe("doc");
        correlation.SubFlowVersion.ShouldBe(AuthoredVersion);
        correlation.IsCompleted.ShouldBeFalse();
    }

    private void LocalStartAnswers(Func<StartInstanceInput, Result<StartInstanceOutput>> answer) =>
        _gateway.StartAsync(Arg.Any<StartInstanceInput>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _calls.Add("start");
                _recordedBeforeStart.Add(_recorded.Count);
                _localStart = call.Arg<StartInstanceInput>();
                return answer(_localStart);
            });

    private void RemoteStartAnswers(Func<TaskEnvelope, Result<TaskInvocationResult>> answer) =>
        _remote.InvokeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TaskEnvelope>(),
                Arg.Any<TaskTraceContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _calls.Add("start");
                _recordedBeforeStart.Add(_recorded.Count);
                _remoteStart = call.ArgAt<TaskEnvelope>(2);
                return answer(_remoteStart);
            });

    // The remote result's metadata is JSON-deserialized: its values are JsonElement, not string.
    private static Dictionary<string, object> RemoteVersion(string version) =>
        JsonSerializer.Deserialize<Dictionary<string, object>>(
            JsonSerializer.Serialize(new Dictionary<string, string> { [SubProcessMetadataKeys.ResolvedFlowVersion] = version }))!;

    private static Guid BindingInstanceId(TaskEnvelope envelope) =>
        envelope.Binding.EnumerateObject()
            .First(p => string.Equals(p.Name, "InstanceId", StringComparison.OrdinalIgnoreCase))
            .Value.GetGuid();

    private async Task<Result<StandardTaskResponse>> RunAsync(string domain, Instance? parent = null)
    {
        var runtime = Substitute.For<IRuntimeInfoProvider>();
        runtime.Domain.Returns(LocalDomain);
        var guids = Substitute.For<IGuidGenerator>();
        guids.Create().Returns(_ => Guid.NewGuid());

        var executor = new SubProcessTaskExecutor(
            Substitute.For<IScriptEngine>(), runtime, _remote, _gateway, _recorder, guids,
            new ConfigurationBuilder().Build(), _discovery,
            new BBT.Aether.Users.CurrentUser(BBT.Aether.Users.AsyncLocalCurrentUserAccessor.Instance),
            NullLogger<SubProcessTaskExecutor>.Instance);

        var task = SubProcessTask.Create(JsonSerializer.SerializeToElement(new
        {
            key = "spawn-doc", domain, flow = "doc", version = AuthoredVersion
        }));
        task.SetReference(new Reference("spawn-doc", LocalDomain, "sys-tasks", "1.0.0"));
        var scriptContext = new ScriptContext.Builder(NullLogger<ScriptContext>.Instance)
            .SetRuntime(runtime)
            .SetWorkflow(WorkflowFactory.CreateDefault())
            .SetTransition(TransitionFactory.CreateDefault())
            .SetInstance(parent ?? _parent)
            .Build();
        var context = new TaskExecutorContext(task,
            OnExecuteTask.Create(1, task, ScriptCode.FromNative(string.Empty)), scriptContext, null,
            TaskTrigger.OnExecute, TaskExecutionOrigin.Flow);

        return await executor.ExecuteAsync(context, CancellationToken.None);
    }
}
