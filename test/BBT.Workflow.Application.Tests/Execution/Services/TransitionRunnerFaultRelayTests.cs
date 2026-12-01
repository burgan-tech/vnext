using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Events;
using BBT.Aether.MultiSchema;
using BBT.Aether.Results;
using BBT.Aether.Uow;
using BBT.Aether.Users;
using BBT.Workflow.Caching;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.PostCommit.Relay;
using BBT.Workflow.Execution.Services;
using BBT.Workflow.Instances;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Xunit;
using WorkflowDefinition = BBT.Workflow.Definitions.Workflow;

namespace BBT.Workflow.Application.Tests.Execution.Services;

/// <summary>
/// vnext#1259 (A-5): the fault a stage's pipeline committed in a unit of work of its own is relayed by the runner when the
/// stage ends — after the stage's commit and its own relay when the stage succeeds (so the parent's handling never runs
/// before this stage's writes land), at once when the stage failed or threw (no commit follows), and even when the run
/// was cancelled (across domains this relay is the fault's only delivery).
/// </summary>
public sealed class TransitionRunnerFaultRelayTests
{
    private readonly List<string> _calls = [];
    private readonly StageFaultRelayBuffer _buffer = new();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IWorkflowExecutionCore _core = Substitute.For<IWorkflowExecutionCore>();
    private readonly IPostCommitRelayDispatcher _relay = Substitute.For<IPostCommitRelayDispatcher>();
    private readonly DomainEventEnvelope _deferred = Envelope(new DeferredEvent());
    private readonly DomainEventEnvelope _fault = Envelope(new FaultEvent());
    private CancellationToken _faultRelayToken;

    public TransitionRunnerFaultRelayTests()
    {
        _uow.CommitAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            _calls.Add("commit");
            return Task.CompletedTask;
        });
        _relay.RelayAsync(Arg.Any<IReadOnlyList<DomainEventEnvelope>>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var events = call.Arg<IReadOnlyList<DomainEventEnvelope>>();
            if (events.Count == 0)
                return Task.CompletedTask;
            var fault = events.Any(e => e.Event is FaultEvent);
            if (fault)
                _faultRelayToken = call.Arg<CancellationToken>();
            _calls.Add(fault ? $"relay:fault×{events.Count}" : $"relay:deferred×{events.Count}");
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task ASucceedingStage_RelaysItsFault_AfterItsCommitAndItsOwnRelay()
    {
        CoreFaultsThen(Result<TransitionCoreOutput>.Ok(Output()));

        var result = await Runner().RunAsync(Context());

        result.IsSuccess.ShouldBeTrue();
        _calls.ShouldBe(["commit", "relay:deferred×1", "relay:fault×1"]);
    }

    [Fact]
    public async Task AFailingStage_RelaysItsFault_AtOnce_WithoutACommit()
    {
        CoreFaultsThen(Result<TransitionCoreOutput>.Fail(Error.Conflict("Instance:100031", "busy")));

        var result = await Runner().RunAsync(Context());

        result.IsSuccess.ShouldBeFalse();
        _calls.ShouldBe(["relay:fault×1"]);
    }

    [Fact]
    public async Task AStageThatThrows_StillRelaysItsFault()
    {
        _core.ExecuteTransitionCoreAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<TransitionCoreOutput>>>(_ =>
            {
                _buffer.Add([_fault]);
                throw new InvalidOperationException("stage blew up");
            });

        await Should.ThrowAsync<InvalidOperationException>(() => Runner().RunAsync(Context()));

        _calls.ShouldBe(["relay:fault×1"]);
    }

    [Fact]
    public async Task ACancelledRun_StillRelaysItsFault_OnATokenOfItsOwn()
    {
        using var cancelled = new CancellationTokenSource();
        _core.ExecuteTransitionCoreAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _buffer.Add([_fault]);
                cancelled.Cancel();
                return Result<TransitionCoreOutput>.Fail(Error.Failure("Pipeline:Cancelled", "caller went away"));
            });

        await Runner().RunAsync(Context(), cancelled.Token);

        _calls.ShouldBe(["relay:fault×1"]);
        _faultRelayToken.IsCancellationRequested.ShouldBeFalse();
        _faultRelayToken.CanBeCanceled.ShouldBeTrue("the relay stays bounded");
    }

    [Fact]
    public async Task AStageWithoutAFault_RelaysOnlyItsOwnEvents()
    {
        _core.ExecuteTransitionCoreAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionCoreOutput>.Ok(Output()));

        await Runner().RunAsync(Context());

        _calls.ShouldBe(["commit", "relay:deferred×1"]);
    }

    // ── plumbing ──────────────────────────────────────────────────────────

    private void CoreFaultsThen(Result<TransitionCoreOutput> result) =>
        _core.ExecuteTransitionCoreAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _buffer.Add([_fault]);
                return result;
            });

    private TransitionCoreOutput Output() => new(
        new TransitionOutput { Id = Guid.NewGuid(), Status = InstanceStatus.Faulted },
        [_deferred],
        ContinuationSet.Empty,
        new TransitionExecutionContext());

    private TransitionRunner Runner()
    {
        var uowManager = Substitute.For<IUnitOfWorkManager>();
        uowManager.Begin(Arg.Any<UnitOfWorkOptions>()).Returns(_uow);
        var currentSchema = Substitute.For<ICurrentSchema>();
        currentSchema.Change(Arg.Any<string>()).Returns(Substitute.For<IDisposable>());
        var cacheStore = Substitute.For<IComponentCacheStore>();
        cacheStore.GetFlowAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Result<WorkflowDefinition>.Ok(Workflow()));

        var services = new ServiceCollection();
        services.AddSingleton(uowManager);
        services.AddSingleton(_core);
        services.AddSingleton(Substitute.For<IDistributedEventBus>());
        services.AddSingleton(currentSchema);
        services.AddSingleton(cacheStore);
        services.AddSingleton(Substitute.For<ICurrentUser>());
        services.AddSingleton(_relay);
        services.AddSingleton<IStageFaultRelayBuffer>(_buffer);
        var provider = services.BuildServiceProvider();
        return new TransitionRunner(provider.GetRequiredService<IServiceScopeFactory>(), Substitute.For<ILogger<TransitionRunner>>());
    }

    private static WorkflowExecutionContext Context() => new()
    {
        Domain = "test-domain",
        WorkflowKey = "test-flow",
        WorkflowVersion = "1.0.0",
        InstanceId = Guid.NewGuid().ToString(),
        TransitionKey = "start"
    };

    private static DomainEventEnvelope Envelope(IDistributedEvent evt) =>
        new(evt, new EventMetadata(evt.GetType(), "test.event", 1, "pubsub", "topic", "source"));

    private static WorkflowDefinition Workflow()
    {
        const string json = """
            {
              "type": "F", "labels": [], "functions": [], "features": [],
              "states": [ { "key": "state1", "type": "P", "transitions": [] } ],
              "sharedTransitions": [], "extensions": [],
              "startTransition": { "key": "start", "target": "state1", "triggerType": "Manual",
                                   "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [] }
            }
            """;
        return JsonSerializer.Deserialize<WorkflowDefinition>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() }
        })!;
    }

    private sealed class DeferredEvent : IDistributedEvent;

    private sealed class FaultEvent : IDistributedEvent;
}
