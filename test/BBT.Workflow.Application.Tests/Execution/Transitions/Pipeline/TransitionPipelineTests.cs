using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Clock;
using BBT.Aether.Results;
using BBT.Aether.Uow;
using BBT.Workflow.Application.Tests.Telemetry;
using BBT.Workflow.BackgroundJobs;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.Continuations;
using BBT.Workflow.Execution.ErrorHandling;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.PostCommit;
using BBT.Workflow.Execution.Validation;
using BBT.Workflow.Files;
using BBT.Workflow.Application.Files;
using BBT.Workflow.Instances;
using BBT.Workflow.Instances.Events;
using BBT.Workflow.SubFlow.Headers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using BBT.Workflow.Logging;
using BBT.Workflow.Shared;
using Microsoft.Extensions.Logging;
using BBT.Workflow.Execution.Persistence;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.Execution.Transitions.Pipeline;

/// <summary>
/// Unit tests for TransitionPipeline.
/// Validates request-scoped lock, reserved transition own lock, auto-chain under single lock,
/// busy marking, and fault handling.
/// </summary>
public class TransitionPipelineTests
{
    private readonly ILogger<TransitionPipeline> _mockLogger;
    private readonly IInstanceBusyManager _mockBusyMarker;
    private readonly ITransitionContextFactory _mockContextFactory;
    private readonly IInstanceRepository _mockInstanceRepository;
    private readonly IInstanceJobRepository _mockInstanceJobRepository;
    private readonly IUnitOfWorkManager _mockUowManager;
    private readonly ITransitionValidationService _mockValidationService;
    private readonly IStateNotificationScheduler _mockStateNotificationScheduler;
    private readonly ITransitionAdmissionService _mockAdmissionService;
    private readonly IInstanceStatusLock _mockStatusLock;
    private readonly List<ITransitionStep> _mockSteps;
    private readonly IFileAdmission _fileAdmission = FileTestDoubles.PassThroughAdmission();
    private static readonly DateTime Now = new(2026, 10, 20, 7, 29, 9, DateTimeKind.Utc);
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IHopCommitter _hopCommitter = HopCommitterTestDoubles.RunningRestWrites();
    private readonly TransitionPipeline _pipeline;

    public TransitionPipelineTests()
    {
        _mockLogger = Substitute.For<ILogger<TransitionPipeline>>();
        _clock.UtcNow.Returns(Now);
        _mockBusyMarker = Substitute.For<IInstanceBusyManager>();
        _mockContextFactory = Substitute.For<ITransitionContextFactory>();
        _mockInstanceRepository = Substitute.For<IInstanceRepository>();
        _mockInstanceJobRepository = Substitute.For<IInstanceJobRepository>();
        // Default: no live transition jobs — a Busy without jobs reads as PARKED.
        _mockInstanceJobRepository
            .GetListActiveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new List<InstanceJob>());
        _mockUowManager = Substitute.For<IUnitOfWorkManager>();
        _mockValidationService = Substitute.For<ITransitionValidationService>();
        _mockStateNotificationScheduler = Substitute.For<IStateNotificationScheduler>();
        _mockAdmissionService = Substitute.For<ITransitionAdmissionService>();
        _mockAdmissionService.CheckAdmission(Arg.Any<TransitionExecutionContext>())
            .Returns(Result.Ok());
        // Default: Classify returns Normal (enum default); reserve and takeover succeed.
        _mockAdmissionService
            .ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Ok());
        _mockAdmissionService
            .TakeOverAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Ok());
        _mockStatusLock = Substitute.For<IInstanceStatusLock>();
        _mockSteps = new List<ITransitionStep>();

        _mockSteps.Add(CreateMockStep(LifecycleOrder.CreateTransition));
        _mockSteps.Add(CreateMockStep(LifecycleOrder.OnExecute));
        _mockSteps.Add(CreateMockStep(LifecycleOrder.CancelScheduledJobs));
        _mockSteps.Add(CreateMockStep(LifecycleOrder.OnExit));
        _mockSteps.Add(CreateMockStep(LifecycleOrder.ChangeState));
        _mockSteps.Add(CreateMockStep(LifecycleOrder.OnEntry));
        _mockSteps.Add(CreateMockStep(LifecycleOrder.Schedule));
        _mockSteps.Add(CreateMockStep(LifecycleOrder.Auto));
        _mockSteps.Add(CreateMockStep(LifecycleOrder.Finalize));

        // Default: busy marker flips the instance
        _mockBusyMarker
            .MarkBusyAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(true);

        // Default: validation succeeds
        _mockValidationService.ValidateAsync(
            Arg.Any<TransitionExecutionContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Ok());

        // The pipeline itself runs policy-only validation per hop (schema is intake-only).
        _mockValidationService.ValidatePolicyAsync(
            Arg.Any<TransitionExecutionContext>(),
            Arg.Any<CancellationToken>())
            .Returns(Result.Ok());

        _mockInstanceRepository
            .UpdateAsync(Arg.Any<Instance>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => Task.FromResult(callInfo.ArgAt<Instance>(0)));

        // Default: the parked-Busy continuation claim is free (one updateData, no competitor).
        _mockInstanceRepository
            .TryClaimContinuationAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTime>(),
                Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);

        // The single-transition step runner now lives in TransitionExecutor (S2).
        // Wrap the mock steps in a real executor so pipeline behavior is preserved.
        var executor = new TransitionExecutor(
            _mockSteps,
            Substitute.For<ILogger<TransitionExecutor>>());

        // Continuation realization is now pluggable (S3); Inline reproduces the
        // original in-process auto-chain.
        var continuationDispatcher = new ContinuationDispatcher(
            new IContinuationStrategy[] { new InlineContinuationStrategy() });

        _pipeline = new TransitionPipeline(
            executor,
            continuationDispatcher,
            _mockBusyMarker,
            _mockContextFactory,
            _mockInstanceRepository,
            _mockInstanceJobRepository,
            _mockUowManager,
            _mockValidationService,
            new PipelineProfileResolver(),
            _mockStateNotificationScheduler,
            _mockAdmissionService,
            _mockStatusLock,
            _fileAdmission,
            _hopCommitter,
            _clock,
            _mockLogger);
    }

    #region Lock Scope Tests

    [Fact]
    public async Task RunAsync_WithValidContext_ShouldReserveOnceAndExecuteAllSteps()
    {
        // Arrange
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        var executionOrder = new List<int>();

        SetupContextFactory(context);

        foreach (var step in _mockSteps)
        {
            var order = step.Order;
            step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    executionOrder.Add(order);
                    return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
                });
        }

        // Act
        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        executionOrder.Count.ShouldBe(_mockSteps.Count);
        executionOrder.ShouldBe(_mockSteps.Select(m => m.Order).OrderBy(o => o).ToList());

        // Admission reserve happens exactly once for the entire request
        await _mockAdmissionService.Received(1)
            .ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// <c>updateData</c> writes data without moving the instance, so the state's lifecycle must not
    /// fire: OnEntry would re-run hooks for a state that was never re-entered and Schedule would
    /// re-arm the state's timers from zero. The transition's own work (OnExecute), the state sync
    /// (ChangeState) and the auto evaluation must still run — the whole point is to advance on the
    /// freshly written data.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenUpdateDataTargetsSelf_ShouldSkipStateLifecycleButStillEvaluateAutoTransitions()
    {
        // Arrange
        var context = CreateSelfTargetExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        var executionOrder = new List<int>();

        SetupContextFactory(context);

        foreach (var step in _mockSteps)
        {
            var order = step.Order;
            step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    executionOrder.Add(order);
                    return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
                });
        }

        // Act
        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        // Assert
        result.IsSuccess.ShouldBeTrue();

        executionOrder.ShouldNotContain(LifecycleOrder.CancelScheduledJobs);
        executionOrder.ShouldNotContain(LifecycleOrder.OnExit);
        executionOrder.ShouldNotContain(LifecycleOrder.OnEntry);
        executionOrder.ShouldNotContain(LifecycleOrder.Schedule);

        executionOrder.ShouldContain(LifecycleOrder.CreateTransition);
        executionOrder.ShouldContain(LifecycleOrder.OnExecute);
        executionOrder.ShouldContain(LifecycleOrder.ChangeState);
        executionOrder.ShouldContain(LifecycleOrder.Auto);
        executionOrder.ShouldContain(LifecycleOrder.Finalize);
    }

    /// <summary>
    /// The lifecycle skip is scoped to <c>updateData</c>, not to every <c>$self</c> target. A shared
    /// transition declaring <c>target: $self</c> is saying "do not move the instance", which is not
    /// the same instruction as "skip the state's hooks" — its state's OnExit/OnEntry must run and its
    /// scheduled transitions must be torn down and re-armed, exactly as before the self profile
    /// existed.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenASharedTransitionTargetsSelf_ShouldStillRunTheFullStateLifecycle()
    {
        // Arrange: $self target, but NOT updateData.
        var context = CreateSelfTargetExecutionContext(transitionKey: "share-mark");
        var workflowContext = CreateWorkflowExecutionContext(context);
        var executionOrder = new List<int>();

        SetupContextFactory(context);

        foreach (var step in _mockSteps)
        {
            var order = step.Order;
            step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    executionOrder.Add(order);
                    return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
                });
        }

        // Act
        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        executionOrder.ShouldContain(LifecycleOrder.CancelScheduledJobs);
        executionOrder.ShouldContain(LifecycleOrder.OnExit);
        executionOrder.ShouldContain(LifecycleOrder.OnEntry);
        executionOrder.ShouldContain(LifecycleOrder.Schedule);
    }

    [Fact]
    public async Task RunAsync_WhenTransitionTargetsAnotherState_ShouldStillRunTheFullStateLifecycle()
    {
        // Arrange: the fixture's default transition targets state1 while the instance has not
        // entered it yet — a real state change, so nothing may be skipped.
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        var executionOrder = new List<int>();

        SetupContextFactory(context);

        foreach (var step in _mockSteps)
        {
            var order = step.Order;
            step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    executionOrder.Add(order);
                    return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
                });
        }

        // Act
        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        executionOrder.ShouldContain(LifecycleOrder.OnExit);
        executionOrder.ShouldContain(LifecycleOrder.OnEntry);
        executionOrder.ShouldContain(LifecycleOrder.Schedule);
    }

    /// <summary>
    /// Regression: the start transition is NOT a self transition, even though its target equals the
    /// instance's current state. InstanceCommandAppService pre-positions the instance into the
    /// initial state at creation (instance.ChangeState(initialState)) before dispatching the start
    /// transition, so target == currentState holds — but the state has not actually been entered
    /// yet, and entering it is precisely this transition's job. Treating it as a self target skips
    /// OnEntry (60) and the initial state's entry tasks never run at all.
    /// </summary>
    [Fact]
    public async Task RunAsync_ForTheStartTransition_ShouldRunOnEntryEvenThoughTargetEqualsCurrentState()
    {
        // Arrange
        var context = CreateStartTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        var executionOrder = new List<int>();

        SetupContextFactory(context);

        foreach (var step in _mockSteps)
        {
            var order = step.Order;
            step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    executionOrder.Add(order);
                    return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
                });
        }

        // Act
        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        // Assert: the initial state must be entered like any other state.
        result.IsSuccess.ShouldBeTrue();
        executionOrder.ShouldContain(LifecycleOrder.OnEntry);
        executionOrder.ShouldContain(LifecycleOrder.Schedule);
    }

    /// <summary>
    /// Regression: retrying a transition that faulted AFTER the state change committed must still
    /// re-run OnEntry. ChangeStateStep persists with saveChanges, and MarkInstanceFaultedAsync
    /// reloads in a RequiresNew UoW — so a fault in OnEntry (60) leaves the instance committed in
    /// the target state. The retry then re-runs the same transition with target == currentState;
    /// treating that as a self target skips the very step that failed, and retry — whose whole
    /// purpose is re-running it, with already-succeeded tasks bypassed per record — becomes a no-op.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenRetryingAfterStateAlreadyCommitted_ShouldStillRunOnEntry()
    {
        // Arrange: instance already in the target state, same transition being retried.
        var context = CreateSelfTargetExecutionContext(
            transitionKey: "advance",
            target: "state1");
        context.RetryOfTransitionRecordId = Guid.NewGuid();

        var workflowContext = CreateWorkflowExecutionContext(context);
        var executionOrder = new List<int>();

        SetupContextFactory(context);

        foreach (var step in _mockSteps)
        {
            var order = step.Order;
            step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    executionOrder.Add(order);
                    return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
                });
        }

        // Act
        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        executionOrder.ShouldContain(LifecycleOrder.OnEntry);
    }

    /// <summary>
    /// A hop that hands off (post-commit work, e.g. a SubFlow start) ends without a settlement, so no Busy
    /// release closes it: a same-state hop's pending ModifiedAt stamp is applied at the handoff, and the
    /// runner's commit sends it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_WhenAHopHandsOff_AppliesOnlyAPendingModifiedAtStamp(bool pending)
    {
        var longAgo = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);

        SetupContextFactory(context);
        SetupStepsToSucceed();
        context.Target = CreateStateWithNotification("waiting-for-post-commit");
        context.Instance.Busy();
        context.Instance.ModifiedAt = longAgo;
        context.Directives.EnqueuePostCommit(Substitute.For<IPostCommitJob>());
        if (pending)
            context.Directives.DeferModifiedAtStamp();

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        if (pending)
            context.Instance.ModifiedAt.ShouldNotBe(longAgo);
        else
            context.Instance.ModifiedAt.ShouldBe(longAgo);
    }

    [Fact]
    public async Task RunAsync_WhenPostCommitJobsAreQueued_ShouldReturnThemWithoutExecutingOrConsumingThem()
    {
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        var postCommitJob = Substitute.For<IPostCommitJob>();
        var next = new NextTransitionRequest("next-transition", "automatic");

        SetupContextFactory(context);
        SetupStepsToSucceed();
        context.Target = CreateStateWithNotification("waiting-for-post-commit");
        context.Instance.Busy();
        context.Directives.RequestNextTransition(next);
        context.Directives.SetResolvedStatus(InstanceStatus.Active);
        context.Directives.EnqueuePostCommit(postCommitJob);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.Directives.PostCommitJobs.Count.ShouldBe(1);
        result.Value.Directives.PostCommitJobs.Single().ShouldBeSameAs(postCommitJob);
        result.Value.Directives.NextTransition.ShouldBeSameAs(next);
        result.Value.Directives.ResolvedStatus.ShouldBe(InstanceStatus.Active);
        await _mockInstanceRepository.DidNotReceive()
            .UpdateAsync(Arg.Any<Instance>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await _mockStateNotificationScheduler.DidNotReceive()
            .ScheduleAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_WhenLegacyEnqueueFlagIsSet_ShouldPreserveContinuationUntilPostCommit()
    {
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        workflowContext.EnqueueContinuations = true;
        var postCommitJob = Substitute.For<IPostCommitJob>();
        var next = new NextTransitionRequest("next-transition", "automatic");
        var jobRepository = Substitute.For<IInstanceJobRepository>();
        jobRepository.InsertAsync(
                Arg.Any<InstanceJob>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo => Task.FromResult(callInfo.ArgAt<InstanceJob>(0)));
        var enqueueGateway = Substitute.For<ITransitionEnqueueGateway>();
        enqueueGateway.EnqueueAsync(
                Arg.Any<BBT.Workflow.BackgroundJobs.Payloads.TransitionJobPayload>(),
                Arg.Any<BBT.Workflow.Execution.Events.TransitionContinuationRequested>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new TransitionEnqueueOutcome(TransitionEnqueuePath.Direct)));
        var enqueueStrategy = new EnqueueContinuationStrategy(jobRepository, enqueueGateway);

        var jobsVisibleDuringEnqueue = false;
        enqueueGateway.EnqueueAsync(
                Arg.Any<BBT.Workflow.BackgroundJobs.Payloads.TransitionJobPayload>(),
                Arg.Any<BBT.Workflow.Execution.Events.TransitionContinuationRequested>(),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                jobsVisibleDuringEnqueue = context.Directives.PostCommitJobs.Single() == postCommitJob;
                return Task.FromResult(new TransitionEnqueueOutcome(TransitionEnqueuePath.Direct));
            });

        SetupContextFactory(context);
        SetupStepsToSucceed();
        context.Directives.RequestNextTransition(next);
        context.Directives.EnqueuePostCommit(postCommitJob);

        var pipeline = CreatePipelineWithContinuationStrategies(enqueueStrategy);

        var result = await pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        jobsVisibleDuringEnqueue.ShouldBeFalse();
        await jobRepository.DidNotReceive().InsertAsync(
            Arg.Any<InstanceJob>(),
            true,
            Arg.Any<CancellationToken>());
        await enqueueGateway.DidNotReceive().EnqueueAsync(
            Arg.Any<BBT.Workflow.BackgroundJobs.Payloads.TransitionJobPayload>(),
            Arg.Any<BBT.Workflow.Execution.Events.TransitionContinuationRequested>(),
            Arg.Any<bool>(),
            Arg.Any<CancellationToken>());
        result.Value!.Directives.PostCommitJobs.Single().ShouldBeSameAs(postCommitJob);
        result.Value.Directives.NextTransition.ShouldBeSameAs(next);
    }

    [Fact]
    public async Task RunAsync_NormalTransition_ShouldReserveViaAdmissionNotBusyMarker()
    {
        // Arrange
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);

        SetupContextFactory(context);
        SetupStepsToSucceed();

        // Act
        await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        // Assert: the short-lock reserve is the only admission-side status flip
        await _mockAdmissionService.Received(1)
            .ReserveAsync(context, Arg.Any<CancellationToken>());
        await _mockBusyMarker.DidNotReceive()
            .MarkBusyAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    #endregion


    #region Auto-Chain Tests

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_WithAutoChain_ShouldAdmitOnlyOnceForTheWholeChain(bool legacyEnqueueContinuations)
    {
        // Arrange
        var context1 = CreateTransitionExecutionContext();
        var context2 = CreateTransitionExecutionContext("auto-transition");
        var workflowContext = CreateWorkflowExecutionContext(context1);
        workflowContext.EnqueueContinuations = legacyEnqueueContinuations;
        var contextCallCount = 0;

        _mockContextFactory.CreateFromPreloaded(Arg.Any<WorkflowExecutionContext>(),
                Arg.Any<Definitions.Workflow>(), Arg.Any<Instance>())
            .Returns(_ => { contextCallCount++; return Result<TransitionExecutionContext>.Ok(context2); });

        _mockContextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                contextCallCount++;
                return Task.FromResult(
                    contextCallCount == 1
                        ? Result<TransitionExecutionContext>.Ok(context1)
                        : Result<TransitionExecutionContext>.Ok(context2));
            });

        foreach (var step in _mockSteps)
        {
            if (step.Order == LifecycleOrder.Auto)
            {
                var callCount = 0;
                step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                    .Returns(callInfo =>
                    {
                        callCount++;
                        if (callCount == 1)
                        {
                            var ctx = callInfo.ArgAt<TransitionExecutionContext>(0);
                            ctx.Directives.RequestNextTransition(
                                new NextTransitionRequest("auto-transition", "auto"));
                            return Task.FromResult(
                                Result<StepOutcome>.Ok(StepOutcome.SkipTo(LifecycleOrder.Finalize)));
                        }
                        return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
                    });
            }
            else
            {
                step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue())));
            }
        }

        // Act
        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        contextCallCount.ShouldBe(2);
        await _mockContextFactory.Received(1).CreateAsync(
            Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>());
        _mockContextFactory.Received(1).CreateFromPreloaded(
            Arg.Any<WorkflowExecutionContext>(), context1.Workflow, context1.Instance);

        // Admission runs only ONCE for the entire chain — hops carry no lock and no re-check
        await _mockAdmissionService.Received(1)
            .ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// The transaction span (job or HTTP request) names the FIRST transition, so that hop needs no
    /// span of its own — that is the whole point of dropping the old <c>transition/{key}</c> child.
    /// A chained hop is a different transition under the same transaction, so it gets a
    /// <c>Transition.{key}</c> group span; without one, two transitions' step spans would sit
    /// side by side under one parent with nothing to tell them apart.
    /// </summary>
    [Fact]
    public async Task RunAsync_WithAutoChain_ShouldGroupOnlyTheChainedHopUnderATransitionSpan()
    {
        // Arrange — same 2-hop inline chain as the admission test above.
        var context1 = CreateTransitionExecutionContext();
        var context2 = CreateTransitionExecutionContext("auto-transition");
        var workflowContext = CreateWorkflowExecutionContext(context1);
        var contextCallCount = 0;

        _mockContextFactory.CreateFromPreloaded(Arg.Any<WorkflowExecutionContext>(),
                Arg.Any<Definitions.Workflow>(), Arg.Any<Instance>())
            .Returns(_ => { contextCallCount++; return Result<TransitionExecutionContext>.Ok(context2); });

        _mockContextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                contextCallCount++;
                return Task.FromResult(
                    contextCallCount == 1
                        ? Result<TransitionExecutionContext>.Ok(context1)
                        : Result<TransitionExecutionContext>.Ok(context2));
            });

        foreach (var step in _mockSteps)
        {
            if (step.Order == LifecycleOrder.Auto)
            {
                var callCount = 0;
                step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                    .Returns(callInfo =>
                    {
                        callCount++;
                        if (callCount == 1)
                        {
                            var ctx = callInfo.ArgAt<TransitionExecutionContext>(0);
                            ctx.Directives.RequestNextTransition(
                                new NextTransitionRequest("auto-transition", "auto"));
                            return Task.FromResult(
                                Result<StepOutcome>.Ok(StepOutcome.SkipTo(LifecycleOrder.Finalize)));
                        }
                        return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
                    });
            }
            else
            {
                step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue())));
            }
        }

        using var spans = new TraceSpanCollector("BBT.Workflow.Pipeline");

        // Act
        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        contextCallCount.ShouldBe(2);

        spans.Spans.Count(a => a.DisplayName == "Transition.auto-transition").ShouldBe(1);
        spans.Spans.Any(a => a.DisplayName == "Transition.test-transition").ShouldBeFalse();
    }

    [Fact]
    public async Task RunAsync_BusyAsMutex_WhenAdmissionRejects_ShouldReturnInstanceBusyWithoutSteps()
    {
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        var stepsExecuted = 0;

        SetupContextFactory(context);
        foreach (var step in _mockSteps)
        {
            step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    stepsExecuted++;
                    return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
                });
        }

        _mockAdmissionService.CheckAdmission(Arg.Any<TransitionExecutionContext>())
            .Returns(Result.Fail(WorkflowErrors.InstanceBusy(context.InstanceId, context.TransitionKey)));

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.InstanceBusy);
        stepsExecuted.ShouldBe(0);
    }

    [Fact]
    public async Task RunAsync_BypassKind_ShouldRunWithoutReserve()
    {
        var context = CreateTransitionExecutionContext("cancel");
        var workflowContext = CreateWorkflowExecutionContext(context);

        SetupContextFactory(context);
        SetupStepsToContinue();

        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.BypassBusyCheck);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        // Bypass kinds are exempt from the Busy 409 but still flip Busy under the short lock.
        await _mockAdmissionService.Received(1)
            .TakeOverAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
        await _mockAdmissionService.DidNotReceive()
            .ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_BypassKindPreReserved_ShouldNotTakeOverAgain()
    {
        // The async accept already flipped Busy under its own status lock and the job re-enters
        // pre-reserved; taking the lock again here would put cancel back on two locks per request.
        var context = CreateTransitionExecutionContext("cancel");
        var workflowContext = CreateWorkflowExecutionContext(context);
        workflowContext.IsPreReserved = true;

        SetupContextFactory(context);
        SetupStepsToContinue();

        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.BypassBusyCheck);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _mockAdmissionService.DidNotReceive()
            .TakeOverAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunAsync_MarksTheWorkflowContextWhenTheRequestIsRelayedToTheActiveSubflow(bool activeSubflow)
    {
        // The sync response's declarative output reads `input` as null for a relayed request: its payload was
        // neither admitted nor swapped here. The mark follows SubflowForwardRule, taken before any step runs.
        var context = CreateTransitionExecutionContext();
        if (activeSubflow)
        {
            context.Instance.ChangeState(context.Current!);
            context.Instance.AddCorrelation(InstanceCorrelation.Create(
                Guid.NewGuid(), context.Instance.Id, "state1", Guid.NewGuid(), SubFlowType.SubFlow.Code,
                "test-domain", "child-flow", "1.0.0"));
        }
        var workflowContext = CreateWorkflowExecutionContext(context);
        SetupContextFactory(context);
        SetupStepsToContinue();

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        workflowContext.HopPayloadNotAdmitted.ShouldBe(activeSubflow);
    }

    [Theory]
    [InlineData(TriggerType.Event)]
    [InlineData(TriggerType.Scheduled)]
    [InlineData(TriggerType.Automatic)]
    public async Task RunAsync_ProfileWithoutForwardStep_ActiveSubflow_StillMarksThePayloadNotAdmitted(TriggerType trigger)
    {
        // FileAdmission skips the x-storage swap whenever SubflowForwardRule.WillForward holds, whatever the
        // profile; the mark must follow the same condition, or a workflow output block's `input` would carry the
        // unswapped (inline base64) payload on an Event / Scheduled / AutoChain hop with an active SubFlow.
        var context = CreateTransitionExecutionContext();
        context.Instance.ChangeState(context.Current!);
        context.Instance.AddCorrelation(InstanceCorrelation.Create(
            Guid.NewGuid(), context.Instance.Id, "state1", Guid.NewGuid(), SubFlowType.SubFlow.Code,
            "test-domain", "child-flow", "1.0.0"));
        var workflowContext = CreateWorkflowExecutionContext(context);
        workflowContext.TriggerType = trigger;
        SetupContextFactory(context);
        SetupStepsToContinue();

        await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        workflowContext.HopPayloadNotAdmitted.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_CancelOnAFaultedInstance_TakesItOverBeforeTheChainRuns(bool preReserved)
    {
        // vnext#1252: the context factory admits the reserved cancel to a Faulted instance, and the
        // takeover (Faulted → Busy, incidents resolved, open records closed) happens here — for a job
        // re-entry too, because the async accept's CAS is Active → Busy and could not flip it.
        var context = CreateTransitionExecutionContext("cancel");
        context.Instance.Fault("test-domain");
        var workflowContext = CreateWorkflowExecutionContext(context);
        workflowContext.IsPreReserved = preReserved;
        SetupContextFactory(context);
        SetupStepsToContinue();
        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.BypassBusyCheck);
        _mockBusyMarker.TryUnfaultIntoBusyAsync(context.Instance, Arg.Any<CancellationToken>())
            .Returns(true);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        context.TookOverFaultedInstance.ShouldBeTrue();
        Received.InOrder(() =>
        {
            _mockBusyMarker.TryUnfaultIntoBusyAsync(context.Instance, Arg.Any<CancellationToken>());
            _mockSteps[0].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
        });
        await _mockAdmissionService.DidNotReceive()
            .TakeOverAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_CancelOnAFaultedInstanceRefusedByValidation_LeavesItFaultedAndUntouched()
    {
        // The takeover resolves the incidents and closes the failed hop's record, so it must come after every
        // check that can still refuse the cancel (availableIn, schema): a refused cancel changes nothing.
        var context = CreateTransitionExecutionContext("cancel");
        context.Instance.Fault("test-domain");
        var workflowContext = CreateWorkflowExecutionContext(context);
        SetupContextFactory(context);
        SetupStepsToContinue();
        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.BypassBusyCheck);
        var refused = Error.Validation(WorkflowErrorCodes.WellKnownTransitionNotAvailableInState, "cancel is not available here");
        _mockValidationService.ValidateAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Fail(refused));
        _mockValidationService.ValidatePolicyAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Fail(refused));

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(refused.Code);
        context.Instance.Status.ShouldBe(InstanceStatus.Faulted);
        await _mockBusyMarker.DidNotReceive()
            .TryUnfaultIntoBusyAsync(Arg.Any<Instance>(), Arg.Any<CancellationToken>());
        await _mockSteps[0].DidNotReceive()
            .ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_CancelThatTookAFaultedInstanceOver_IsFaultedAgainByARefusalThatNormallyReleases()
    {
        // ResourceLockRejected normally hands the Busy back untouched. After the takeover the instance is no
        // longer the Faulted one it was — incidents resolved, the failed hop's record closed — so releasing it
        // would leave it Active with nothing to show for the failure.
        var context = CreateTransitionExecutionContext("cancel");
        context.Instance.Fault("test-domain");
        var workflowContext = CreateWorkflowExecutionContext(context);
        SetupContextFactory(context);
        SetupStepsToContinue();
        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.BypassBusyCheck);
        _mockBusyMarker.TryUnfaultIntoBusyAsync(context.Instance, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<Instance>().Unfault();
                return true;
            });
        _mockSteps[0].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<StepOutcome>.Fail(
                Error.Conflict(WorkflowErrorCodes.ResourceLockRejected, "Resource is already locked"))));

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.ResourceLockRejected);
        await _mockAdmissionService.DidNotReceive()
            .ReleaseReservationAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
        await _hopCommitter.Received(1).CommitFaultAsync(
            Arg.Any<Instance>(), Arg.Any<DiscardedHop>(), Arg.Any<Definitions.Workflow>(),
            Arg.Any<Func<CancellationToken, Task<Instance>>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_CancelOnAFaultedInstanceThatSomeoneElseTookFirst_FailsWithARetryableConflict()
    {
        var context = CreateTransitionExecutionContext("cancel");
        context.Instance.Fault("test-domain");
        var workflowContext = CreateWorkflowExecutionContext(context);
        SetupContextFactory(context);
        SetupStepsToContinue();
        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.BypassBusyCheck);
        _mockBusyMarker.TryUnfaultIntoBusyAsync(context.Instance, Arg.Any<CancellationToken>())
            .Returns(false);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        // The transition job retries ConflictWorkflow; the next attempt reloads what the winner left.
        result.Error.Code.ShouldBe(WorkflowErrorCodes.ConflictWorkflow);
        await _mockSteps[0].DidNotReceive()
            .ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
        await _mockInstanceRepository.DidNotReceive()
            .AcceptPersistedStatusAsync(Arg.Any<Instance>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_BypassKindOnAnInstanceThatIsNotFaulted_DoesNotUnfault()
    {
        var context = CreateTransitionExecutionContext("cancel");
        var workflowContext = CreateWorkflowExecutionContext(context);
        SetupContextFactory(context);
        SetupStepsToContinue();
        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.BypassBusyCheck);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _mockBusyMarker.DidNotReceive()
            .TryUnfaultIntoBusyAsync(Arg.Any<Instance>(), Arg.Any<CancellationToken>());
        await _mockAdmissionService.Received(1)
            .TakeOverAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_BusyParentWithActiveSubflow_ShouldRunWithoutReserve()
    {
        // A Busy parent with an active SubFlow is admitted without a reserve — the chain runs
        // and ForwardToActiveSubflowStep relays the request to the subflow.
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);

        SetupContextFactory(context);
        SetupStepsToContinue();

        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.Normal);
        _mockAdmissionService.IsSubflowForward(Arg.Any<TransitionExecutionContext>())
            .Returns(true);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _mockAdmissionService.DidNotReceive()
            .ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
        await _mockAdmissionService.DidNotReceive()
            .TakeOverAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_UpdateData_WithoutContinuation_NeverOwnsStatusAndNeverReserves()
    {
        // updateData is status-neutral: it runs the full pipeline (data + tasks + auto
        // evaluation) but never reserves and never settles. With no satisfied auto
        // transition there is nothing to hand over, so no reserve happens at all.
        var context = CreateTransitionExecutionContext("update-parent-data");
        var workflowContext = CreateWorkflowExecutionContext(context);

        SetupContextFactory(context);
        SetupStepsToContinue();

        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.Unconditional);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.OwnsStatus.ShouldBeFalse();
        await _mockAdmissionService.DidNotReceive()
            .ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
        await _mockAdmissionService.DidNotReceive()
            .TakeOverAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_UpdateData_SatisfiedAuto_ReservesAtContinuationBoundary()
    {
        // The satisfied auto transition must run as a real owner: the continuation boundary
        // reserves (Active→Busy) and the chained hop inherits the ownership.
        var updateDataContext = CreateTransitionExecutionContext("update-parent-data");
        var chainedContext = CreateTransitionExecutionContext("auto-transition");
        var workflowContext = CreateWorkflowExecutionContext(updateDataContext);

        SetupChainedContextFactory(updateDataContext, chainedContext);
        SetupAutoStepRequestingNextTransition("auto-transition");

        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.Unconditional);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _mockAdmissionService.Received(1)
            .ReserveAsync(updateDataContext, Arg.Any<CancellationToken>());
        updateDataContext.OwnsStatus.ShouldBeTrue();
        chainedContext.OwnsStatus.ShouldBeTrue(); // carried over by the inline continuation
    }

    [Fact]
    public async Task RunAsync_UpdateData_BusyWithLiveOwner_DropsContinuation()
    {
        // A competing chain owns the instance (visible as an active transition job for a
        // DIFFERENT transition): the continuation is dropped (WARN) instead of advancing
        // ownerless — the owner is already progressing and re-evaluates with fresher data.
        var updateDataContext = CreateTransitionExecutionContext("update-parent-data");
        var chainedContext = CreateTransitionExecutionContext("auto-transition");
        var workflowContext = CreateWorkflowExecutionContext(updateDataContext);

        var contextCallCount = SetupChainedContextFactory(updateDataContext, chainedContext);
        SetupAutoStepRequestingNextTransition("auto-transition");

        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.Unconditional);
        _mockAdmissionService
            .ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Fail(WorkflowErrors.InstanceBusy(
                updateDataContext.InstanceId, updateDataContext.TransitionKey)));
        SetupLiveOwnerJob(updateDataContext.InstanceId, "some-running-transition");

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        updateDataContext.OwnsStatus.ShouldBeFalse();
        updateDataContext.Directives.NextTransition.ShouldBeNull(); // consumed and dropped
        contextCallCount().ShouldBe(1); // the chained hop never ran
        await _mockAdmissionService.DidNotReceive()
            .TakeOverAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
        await _mockInstanceRepository.DidNotReceive()
            .UpdateAsync(Arg.Any<Instance>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_UpdateData_ParkedBusy_TakesOverAndContinues()
    {
        // The Busy has NO live owner (a fan-in wait state parks Busy at rest): the handoff
        // takes it over instead of dropping — otherwise the gate could never fire.
        var updateDataContext = CreateTransitionExecutionContext("update-parent-data");
        var chainedContext = CreateTransitionExecutionContext("auto-transition");
        var workflowContext = CreateWorkflowExecutionContext(updateDataContext);

        var contextCallCount = SetupChainedContextFactory(updateDataContext, chainedContext);
        SetupAutoStepRequestingNextTransition("auto-transition");

        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.Unconditional);
        _mockAdmissionService
            .ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Fail(WorkflowErrors.InstanceBusy(
                updateDataContext.InstanceId, updateDataContext.TransitionKey)));
        // Only this updateData's own accept intent is active — not a chain owner.
        SetupLiveOwnerJob(updateDataContext.InstanceId, "update-parent-data");

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _mockAdmissionService.Received(1)
            .TakeOverAsync(updateDataContext, Arg.Any<CancellationToken>());
        updateDataContext.OwnsStatus.ShouldBeTrue();
        chainedContext.OwnsStatus.ShouldBeTrue(); // the gate transition ran as a real owner
        contextCallCount().ShouldBe(2);
    }

    [Fact]
    public async Task RunAsync_UpdateData_ParkedBusy_ClaimsTheStateItLeavesFromAndReleasesWhenTheChainEnds()
    {
        // The takeover is gated by a continuation claim on (instance, Busy, current state); the
        // claim is cleared when the chain ends so a later signal can move the gate again.
        var updateDataContext = CreateTransitionExecutionContext("update-parent-data");
        var chainedContext = CreateTransitionExecutionContext("auto-transition");
        var workflowContext = CreateWorkflowExecutionContext(updateDataContext);
        var parkedState = updateDataContext.Current?.Key ?? updateDataContext.Instance.CurrentState;
        parkedState.ShouldNotBeNull();

        SetupChainedContextFactory(updateDataContext, chainedContext);
        SetupAutoStepRequestingNextTransition("auto-transition");
        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.Unconditional);
        _mockAdmissionService
            .ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Fail(WorkflowErrors.InstanceBusy(
                updateDataContext.InstanceId, updateDataContext.TransitionKey)));

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _mockInstanceRepository.Received(1).TryClaimContinuationAsync(
            updateDataContext.InstanceId, parkedState!, Now, InstanceContinuationClaim.DefaultTtl,
            Arg.Any<CancellationToken>());
        await _mockInstanceRepository.Received(1)
            .ReleaseContinuationClaimAsync(updateDataContext.InstanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_UpdateData_ParkedBusy_WhenAConcurrentContinuationHoldsTheClaim_DropsWithoutTakingOver()
    {
        // Contract domain, measured: three children report "ready" within milliseconds, all three
        // updateData executions satisfy the gate, and before the claim all three took the parked
        // Busy over and ran all-documents-ready in parallel. The loser of the claim must drop.
        var updateDataContext = CreateTransitionExecutionContext("update-parent-data");
        var chainedContext = CreateTransitionExecutionContext("auto-transition");
        var workflowContext = CreateWorkflowExecutionContext(updateDataContext);

        var contextCallCount = SetupChainedContextFactory(updateDataContext, chainedContext);
        SetupAutoStepRequestingNextTransition("auto-transition");
        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.Unconditional);
        _mockAdmissionService
            .ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Fail(WorkflowErrors.InstanceBusy(
                updateDataContext.InstanceId, updateDataContext.TransitionKey)));
        _mockInstanceRepository
            .TryClaimContinuationAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTime>(),
                Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _mockAdmissionService.DidNotReceive()
            .TakeOverAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
        updateDataContext.OwnsStatus.ShouldBeFalse();
        contextCallCount().ShouldBe(1); // the chained transition never ran here
        await _mockInstanceRepository.DidNotReceive()
            .ReleaseContinuationClaimAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_UpdateData_WhoseDataWriteFoundTheInstanceInAnotherState_AsksToRecheckThatStatesGate()
    {
        // ContractSigning, 2026-12-03: the last render callback (updateData) loaded the instance in invoke-loop,
        // evaluated invoke-loop's automatic transitions, and its claim on invoke-loop failed because the chain had
        // moved the instance to awaiting-renders meanwhile — it dropped, and nobody evaluated awaiting-renders' gate
        // with the data it just wrote. Its data write saw the new state under the row lock; that asks for a recheck.
        var context = CreateGateContext("update-parent-data", currentState: "loop");
        context.Instance.NoteStateAtDataWrite("gate");
        var workflowContext = CreateWorkflowExecutionContext(context);

        SetupContextFactory(context);
        SetupAutoStepRequestingNextTransition("to-gate");
        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>()).Returns(AdmissionKind.Unconditional);
        _mockAdmissionService
            .ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Fail(WorkflowErrors.InstanceBusy(context.InstanceId, context.TransitionKey)));
        _mockInstanceRepository
            .TryClaimContinuationAsync(context.InstanceId, "loop", Arg.Any<DateTime>(), Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>())
            .Returns(false);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        context.OwnsStatus.ShouldBeFalse(); // the stale decision (to-gate from loop) is still dropped
        context.GateRecheck.ShouldBe(new ParkedGateRecheck("gate", null, DataMoved: true, "update-parent-data"));
    }

    [Fact]
    public async Task RunAsync_UpdateData_WhoseDataWriteSawTheStateItEvaluated_AsksForNoRecheck()
    {
        var context = CreateGateContext("update-parent-data", currentState: "gate");
        context.Instance.NoteStateAtDataWrite("gate");
        var workflowContext = CreateWorkflowExecutionContext(context);

        SetupContextFactory(context);
        SetupStepsToContinue();
        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>()).Returns(AdmissionKind.Unconditional);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        context.GateRecheck.ShouldBeNull();
    }

    [Fact]
    public async Task RunAsync_OwnerParkingInAGate_AsksToRecheckAgainstTheDataItsGateSaw()
    {
        // The chain parks Busy in a gate whose rule was not satisfied. An updateData may commit data the rule never
        // saw before the recheck reads the head: the recheck compares the head with what the gate saw.
        var context = CreateGateContext("to-gate", currentState: "gate");
        context.Instance.Busy();
        var workflowContext = CreateWorkflowExecutionContext(context);

        SetupContextFactory(context);
        SetupStepsToContinue();
        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>()).Returns(AdmissionKind.Normal);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        context.GateRecheck.ShouldBe(new ParkedGateRecheck(
            "gate", context.Instance.DataSequence, DataMoved: false, RequestingTransitionKey: null));
    }

    [Fact]
    public async Task RunAsync_OwnerParkingInAGate_WhoseFlushMergedOntoAMovedHead_AsksToRecheckWithoutComparing()
    {
        var context = CreateGateContext("to-gate", currentState: "gate");
        context.Instance.Busy();
        context.Instance.EnableDataBuffering();
        context.Instance.DataBuffer!.RecordFlushHead(true);
        var workflowContext = CreateWorkflowExecutionContext(context);

        SetupContextFactory(context);
        SetupStepsToContinue();
        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>()).Returns(AdmissionKind.Normal);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        context.GateRecheck.ShouldBe(new ParkedGateRecheck("gate", null, DataMoved: true, RequestingTransitionKey: null));
    }

    [Fact]
    public async Task RunAsync_OwnerRestingActive_OrInAStateWithoutAGate_AsksForNoRecheck()
    {
        var released = CreateGateContext("to-gate", currentState: "gate"); // not Busy: the rest released it
        var noGate = CreateGateContext("to-loop", currentState: "done");
        noGate.Instance.Busy();

        foreach (var context in new[] { released, noGate })
        {
            SetupContextFactory(context);
            SetupStepsToContinue();
            _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>()).Returns(AdmissionKind.Normal);

            var result = await _pipeline.RunAsync(CreateWorkflowExecutionContext(context), CancellationToken.None);

            result.IsSuccess.ShouldBeTrue();
            context.GateRecheck.ShouldBeNull();
        }
    }

    [Fact]
    public async Task RunAsync_AGateWinnerHandedOverByTheRecheck_ReleasesTheClaimItArrivedWith()
    {
        var context = CreateGateContext("go", currentState: "gate");
        var workflowContext = CreateWorkflowExecutionContext(context);
        workflowContext.IsPreReserved = true;
        workflowContext.HoldsContinuationClaim = true;

        SetupContextFactory(context);
        SetupStepsToContinue();
        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>()).Returns(AdmissionKind.OwnerReentry);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _mockInstanceRepository.Received(1)
            .ReleaseContinuationClaimAsync(context.InstanceId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_AHopThatFailsWhileParkedInAGate_IsDiscarded_AndAsksForNoRecheck()
    {
        // A discarded hop never reaches its rest point: no recheck, and a moved-head verdict from an earlier flush is
        // reset by the discard, so nothing of the failed hop reaches TransitionRunner's recheck.
        var context = CreateGateContext("to-gate", currentState: "gate");
        context.Instance.Busy();
        context.Instance.EnableDataBuffering();
        context.Instance.DataBuffer!.RecordFlushHead(true);
        var buffer = context.Instance.DataBuffer;
        var workflowContext = CreateWorkflowExecutionContext(context);

        SetupContextFactory(context);
        SetupStepsToContinue();
        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>()).Returns(AdmissionKind.Normal);
        _mockSteps.Single(s => s.Order == LifecycleOrder.Auto)
            .ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<StepOutcome>.Fail(Error.Failure("rule.failed", "the gate's rule threw")));

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        context.Instance.Status.ShouldBe(InstanceStatus.Faulted);
        context.GateRecheck.ShouldBeNull();
        buffer.FlushedOntoMovedHead.ShouldBeFalse();
        await _hopCommitter.DidNotReceiveWithAnyArgs().CommitAtRestAsync(default!, default!, default, default!, default);
    }

    [Fact]
    public async Task RunAsync_AGateWinnerThatFaults_GoesThroughTheFaultWrite_ThenReleasesTheClaim()
    {
        // The recheck's takeover stage is a hop like any other: its failure is discarded and written by the fault, and
        // the claim it arrived with is released after that write (the fault reload neither reads nor writes the claim).
        var context = CreateGateContext("go", currentState: "gate");
        var workflowContext = CreateWorkflowExecutionContext(context);
        workflowContext.IsPreReserved = true;
        workflowContext.HoldsContinuationClaim = true;

        SetupContextFactory(context);
        SetupStepsToContinue();
        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>()).Returns(AdmissionKind.OwnerReentry);
        _mockSteps.Single(s => s.Order == LifecycleOrder.OnEntry)
            .ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<StepOutcome>.Fail(Error.Failure("step.failed", "boom")));

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        context.Instance.Status.ShouldBe(InstanceStatus.Faulted);
        context.GateRecheck.ShouldBeNull();
        Received.InOrder(() =>
        {
            _hopCommitter.CommitFaultAsync(
                Arg.Any<Instance>(), Arg.Any<DiscardedHop>(), Arg.Any<Definitions.Workflow>(),
                Arg.Any<Func<CancellationToken, Task<Instance>>>(), Arg.Any<CancellationToken>());
            _mockInstanceRepository.ReleaseContinuationClaimAsync(context.InstanceId, Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task RunAsync_UpdateData_ReservedFromActive_NeedsNoClaim()
    {
        // An Active instance is reserved by the Busy CAS itself, which is already exclusive.
        var updateDataContext = CreateTransitionExecutionContext("update-parent-data");
        var chainedContext = CreateTransitionExecutionContext("auto-transition");
        var workflowContext = CreateWorkflowExecutionContext(updateDataContext);

        SetupChainedContextFactory(updateDataContext, chainedContext);
        SetupAutoStepRequestingNextTransition("auto-transition");
        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.Unconditional);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _mockInstanceRepository.DidNotReceive().TryClaimContinuationAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<TimeSpan>(),
            Arg.Any<CancellationToken>());
        await _mockInstanceRepository.DidNotReceive()
            .ReleaseContinuationClaimAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_UpdateData_BusySubtypeWaitWithArmedTimeout_TakesOverAndContinues()
    {
        // QA reproduction (digital-investment, contract-initial-wait): a Busy-subtype wait state
        // arms a 2-hour timeout and rests Busy. The contract callback's updateData satisfies the
        // auto gate two seconds later. The only other active job is that ARMED timer — it holds
        // nothing, so the Busy is parked and must be taken over, not dropped as owned.
        // (The domain's custom updateData key is international-account-process-update-data; the
        // test workflow knows only the well-known alias.)
        var updateDataContext = CreateTransitionExecutionContext("update-parent-data");
        var chainedContext = CreateTransitionExecutionContext("intl-contract-is-ready");
        var workflowContext = CreateWorkflowExecutionContext(updateDataContext);

        var contextCallCount = SetupChainedContextFactory(updateDataContext, chainedContext);
        SetupAutoStepRequestingNextTransition("intl-contract-is-ready");

        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.Unconditional);
        _mockAdmissionService
            .ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Fail(WorkflowErrors.InstanceBusy(
                updateDataContext.InstanceId, updateDataContext.TransitionKey)));
        SetupActiveJobs(
            updateDataContext.InstanceId,
            AsyncTransitionJob(updateDataContext.InstanceId, "update-parent-data"),
            ScheduledTransitionJob(updateDataContext.InstanceId, "intl-contract-timeout", Now.AddHours(2)));

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _mockAdmissionService.Received(1)
            .TakeOverAsync(updateDataContext, Arg.Any<CancellationToken>());
        updateDataContext.OwnsStatus.ShouldBeTrue();
        chainedContext.OwnsStatus.ShouldBeTrue();
        contextCallCount().ShouldBe(2); // intl-contract-is-ready ran
    }

    [Fact]
    public async Task RunAsync_UpdateData_BusyWithDueScheduledTimer_DropsContinuation()
    {
        // A timer that has reached its time is firing (or about to) and takes Busy through its
        // own admission — that one IS a live owner, so the continuation is still dropped.
        var updateDataContext = CreateTransitionExecutionContext("update-parent-data");
        var chainedContext = CreateTransitionExecutionContext("auto-transition");
        var workflowContext = CreateWorkflowExecutionContext(updateDataContext);

        var contextCallCount = SetupChainedContextFactory(updateDataContext, chainedContext);
        SetupAutoStepRequestingNextTransition("auto-transition");

        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.Unconditional);
        _mockAdmissionService
            .ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Fail(WorkflowErrors.InstanceBusy(
                updateDataContext.InstanceId, updateDataContext.TransitionKey)));
        SetupActiveJobs(
            updateDataContext.InstanceId,
            ScheduledTransitionJob(updateDataContext.InstanceId, "some-timeout", Now.AddSeconds(-1)));

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        updateDataContext.OwnsStatus.ShouldBeFalse();
        updateDataContext.Directives.NextTransition.ShouldBeNull();
        contextCallCount().ShouldBe(1);
        await _mockAdmissionService.DidNotReceive()
            .TakeOverAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_TimerInInteractionWait_TakesOverTheParkedBusyAndRuns()
    {
        // A Busy-subtype state declaring an interaction parks the instance Busy on purpose and waits
        // for an updateData. When that never comes the state's timer is the way out: it must take
        // the ownerless Busy over, not be refused (the refusal consumed the timer for good).
        var (context, workflowContext) = CreateInteractionWaitTimer(withInteraction: true);
        SetupContextFactory(context);
        SetupStepsToContinue();
        RejectAsBusyAtThePreCheck(context);
        // The timer's own job row is active while it runs — not an owner.
        SetupActiveJobs(context.InstanceId,
            ScheduledTransitionJob(context.InstanceId, context.TransitionKey, Now.AddSeconds(-1)));

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.OwnsStatus.ShouldBeTrue();
        _mockAdmissionService.DidNotReceive().CheckAdmission(Arg.Any<TransitionExecutionContext>());
        await _mockAdmissionService.Received(1)
            .TakeOverAsync(context, Arg.Any<CancellationToken>());
        await _mockAdmissionService.DidNotReceive()
            .ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_TimerInInteractionWait_WithALiveOwner_IsStillRefusedAsBusy()
    {
        // Another transition owns the Busy (an accepted request's job): the timer does not barge in.
        var (context, workflowContext) = CreateInteractionWaitTimer(withInteraction: true);
        SetupContextFactory(context);
        SetupStepsToContinue();
        RejectAsBusyAtThePreCheck(context);
        SetupActiveJobs(context.InstanceId, AsyncTransitionJob(context.InstanceId, "update-parent-data"));

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.InstanceBusy);
        await _mockAdmissionService.DidNotReceive()
            .TakeOverAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_TimerInBusySubtypeWithoutInteraction_IsStillRefusedAsBusy()
    {
        // The takeover is scoped to interaction waits; a plain Busy-subtype state keeps the old rule.
        var (context, workflowContext) = CreateInteractionWaitTimer(withInteraction: false);
        SetupContextFactory(context);
        SetupStepsToContinue();
        RejectAsBusyAtThePreCheck(context);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.InstanceBusy);
        await _mockAdmissionService.DidNotReceive()
            .TakeOverAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_TimerInInteractionWait_WhileAwaitingLongPollAck_IsStillRefusedAsBusy()
    {
        // A paused long-poll (token armed) resumes through the acknowledge or its fallback only.
        var (context, workflowContext) = CreateInteractionWaitTimer(withInteraction: true);
        context.Instance.ArmLongPollAck(Guid.NewGuid());
        SetupContextFactory(context);
        SetupStepsToContinue();
        RejectAsBusyAtThePreCheck(context);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        await _mockAdmissionService.DidNotReceive()
            .TakeOverAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_ManualRequestInInteractionWait_IsStillRefusedAsBusy()
    {
        // Only the timer itself (inbound trigger Scheduled) qualifies — a client request does not.
        var (context, workflowContext) = CreateInteractionWaitTimer(withInteraction: true);
        workflowContext.TriggerType = TriggerType.Manual;
        SetupContextFactory(context);
        SetupStepsToContinue();
        RejectAsBusyAtThePreCheck(context);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.InstanceBusy);
        await _mockAdmissionService.DidNotReceive()
            .TakeOverAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_OwnerReentry_ShouldRunWithoutReserve()
    {
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);

        SetupContextFactory(context);
        SetupStepsToContinue();

        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.OwnerReentry);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _mockAdmissionService.DidNotReceive()
            .ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_NormalReserveWon_ShouldMirrorBusyOntoTheTrackedAggregateWithoutAWrite()
    {
        // The reserve's CAS committed Busy in its own unit of work after the load. The pipeline must
        // mirror it with the tracker aligned (AcceptPersistedBusyAsync) — leaving it to SetBusyStep's
        // in-memory flip made the transition-record insert carry a second UPDATE of Status.
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        SetupContextFactory(context);
        SetupStepsToContinue();

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        Received.InOrder(() =>
        {
            _mockAdmissionService.ReserveAsync(context, Arg.Any<CancellationToken>());
            _mockInstanceRepository.AcceptPersistedBusyAsync(context.Instance, Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task RunAsync_NormalReserveLost_ShouldNotMirrorBusy()
    {
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        SetupContextFactory(context);
        _mockAdmissionService
            .ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Fail(WorkflowErrors.InstanceBusy(context.InstanceId, context.TransitionKey)));

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        await _mockInstanceRepository.DidNotReceive()
            .AcceptPersistedBusyAsync(Arg.Any<Instance>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_SubFlowResumeOnBusyParent_ShouldSkipTheNoOpBusyConfirm()
    {
        // The parent of an S SubFlow is Busy for the subflow's lifetime: on a fresh load that reads
        // Busy, the Active → Busy CAS cannot match, so it is not issued.
        var context = CreateTransitionExecutionContext();
        context.Instance.Busy();
        context.Directives.MarkAsSubFlowResume(Guid.NewGuid());
        var workflowContext = CreateWorkflowExecutionContext(context);
        SetupContextFactory(context);
        SetupStepsToContinue();
        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.OwnerReentry);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _mockBusyMarker.DidNotReceive()
            .MarkBusyAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_SubFlowResumeOnActiveParent_ShouldStillConfirmBusy()
    {
        var context = CreateTransitionExecutionContext();
        context.Directives.MarkAsSubFlowResume(Guid.NewGuid());
        var workflowContext = CreateWorkflowExecutionContext(context);
        SetupContextFactory(context);
        SetupStepsToContinue();
        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.OwnerReentry);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _mockBusyMarker.Received(1)
            .MarkBusyAsync(context.InstanceId, Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Stubs every fixture step to return Continue.
    /// </summary>
    private void SetupStepsToContinue()
    {
        foreach (var step in _mockSteps)
        {
            step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue())));
        }
    }

    /// <summary>
    /// Stubs the active-job probe with one active async-transition job targeting
    /// <paramref name="transitionKey"/> — a live owner when the key differs from the
    /// execution's own, this execution's own accept intent when it matches.
    /// </summary>
    private void SetupLiveOwnerJob(Guid instanceId, string transitionKey)
    {
        var jobId = Guid.NewGuid();
        var jobName = JobName.ForAsyncTransition(instanceId, "some-state", transitionKey, jobId);
        _mockInstanceJobRepository
            .GetListActiveAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(new List<InstanceJob>
            {
                InstanceJob.Create(jobId, jobName, jobId, "test-domain", "test-flow", instanceId)
            });
    }

    /// <summary>
    /// A timer firing in a Busy-subtype wait state, the instance resting Busy there. With
    /// <paramref name="withInteraction"/> the state declares <c>interaction.longPoll</c>.
    /// </summary>
    private (TransitionExecutionContext Context, WorkflowExecutionContext WorkflowContext) CreateInteractionWaitTimer(
        bool withInteraction)
    {
        var context = CreateTransitionExecutionContext("wait-timeout");
        var interaction = withInteraction
            ? """, "interaction": { "longPoll": { "terminate": false } }"""
            : "";
        context.Current = System.Text.Json.JsonSerializer.Deserialize<State>(
            $$"""{ "key": "wait", "stateType": "Intermediate", "subType": "Busy", "versionStrategy": "Patch"{{interaction}} }""",
            JsonSerializerConstants.JsonOptions)!;
        context.Current.IsInteractionWait.ShouldBe(withInteraction);
        context.Instance.Busy();

        var workflowContext = CreateWorkflowExecutionContext(context);
        workflowContext.TriggerType = TriggerType.Scheduled;
        workflowContext.Actor = ExecutionActor.System;
        return (context, workflowContext);
    }

    /// <summary>The cheap pre-check refuses a Busy instance, as the real admission service does.</summary>
    private void RejectAsBusyAtThePreCheck(TransitionExecutionContext context)
        => _mockAdmissionService.CheckAdmission(Arg.Any<TransitionExecutionContext>())
            .Returns(Result.Fail(WorkflowErrors.InstanceBusy(context.InstanceId, context.TransitionKey)));

    private void SetupActiveJobs(Guid instanceId, params InstanceJob[] jobs)
        => _mockInstanceJobRepository
            .GetListActiveAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(jobs.ToList());

    private static InstanceJob AsyncTransitionJob(Guid instanceId, string transitionKey)
    {
        var jobId = Guid.NewGuid();
        return InstanceJob.Create(jobId,
            JobName.ForAsyncTransition(instanceId, "some-state", transitionKey, jobId),
            jobId, "test-domain", "test-flow", instanceId);
    }

    private static InstanceJob ScheduledTransitionJob(Guid instanceId, string transitionKey, DateTime executeAtUtc)
    {
        var jobId = Guid.NewGuid();
        return InstanceJob.Create(jobId,
            JobName.ForScheduledTransition(instanceId, "some-state", transitionKey, jobId),
            jobId, "test-domain", "test-flow", instanceId, new DateTimeOffset(executeAtUtc));
    }

    /// <summary>
    /// Serves <paramref name="first"/> to the first context creation and <paramref name="chained"/>
    /// to every later one. Returns an accessor for the number of contexts created, so a test can
    /// assert whether the chained hop actually ran.
    /// </summary>
    private Func<int> SetupChainedContextFactory(
        TransitionExecutionContext first,
        TransitionExecutionContext chained)
    {
        var contextCallCount = 0;
        _mockContextFactory.CreateFromPreloaded(Arg.Any<WorkflowExecutionContext>(),
                Arg.Any<Definitions.Workflow>(), Arg.Any<Instance>())
            .Returns(_ => { contextCallCount++; return Result<TransitionExecutionContext>.Ok(chained); });
        _mockContextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                contextCallCount++;
                return Task.FromResult(contextCallCount == 1
                    ? Result<TransitionExecutionContext>.Ok(first)
                    : Result<TransitionExecutionContext>.Ok(chained));
            });

        return () => contextCallCount;
    }

    /// <summary>
    /// Stubs the fixture steps so the Auto step requests <paramref name="nextTransitionKey"/> on
    /// its first invocation (as a satisfied auto condition does) and continues afterwards.
    /// </summary>
    private void SetupAutoStepRequestingNextTransition(string nextTransitionKey)
    {
        foreach (var step in _mockSteps)
        {
            if (step.Order != LifecycleOrder.Auto)
            {
                step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue())));
                continue;
            }

            var autoCallCount = 0;
            step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    autoCallCount++;
                    if (autoCallCount > 1)
                        return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));

                    callInfo.ArgAt<TransitionExecutionContext>(0).Directives
                        .RequestNextTransition(new NextTransitionRequest(nextTransitionKey, "auto"));
                    return Task.FromResult(
                        Result<StepOutcome>.Ok(StepOutcome.SkipTo(LifecycleOrder.Finalize)));
                });
        }
    }

    #endregion

    #region x-storage File Admission Tests

    /// <summary>
    /// The sync path's single validation point is also its x-storage swap point (spec §3): the
    /// swap runs once, after validation and before the status reserve.
    /// </summary>
    [Fact]
    public async Task RunAsync_RequestNotYetValidated_AppliesTheFileSwapOnceBeforeTheReserve()
    {
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        SetupContextFactory(context);
        SetupStepsToContinue();
        var order = new List<string>();
        _mockValidationService.ValidateAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => { order.Add("validate"); return Result.Ok(); });
        _fileAdmission.ApplyAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => { order.Add("files"); return Result.Ok(); });
        _mockAdmissionService.ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => { order.Add("reserve"); return Result.Ok(); });

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _fileAdmission.Received(1).ApplyAsync(context, workflowContext, Arg.Any<CancellationToken>());
        order.ShouldBe(new[] { "validate", "files", "reserve" });
    }

    /// <summary>A job re-entry carries the payload the async accept already swapped.</summary>
    [Fact]
    public async Task RunAsync_PreReservedJobReentry_DoesNotSwapAgain()
    {
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        workflowContext.IsPreReserved = true;
        SetupContextFactory(context);
        SetupStepsToContinue();

        await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        await _fileAdmission.DidNotReceiveWithAnyArgs().ApplyAsync(default!, default!, default);
    }

    /// <summary>
    /// Ruling 17: an older-version parent relays with the chain-reserve claim, so the leaf enters
    /// pre-reserved — but no level ran the x-storage swap on that client body (the older parent's
    /// accept left it to the leaf). The swap must run here despite IsPreReserved, or the bytes are
    /// persisted at the leaf. The schema is still not re-validated (unchanged owner re-entry semantics).
    /// </summary>
    [Fact]
    public async Task RunAsync_ChainReservedRelayFromAnOlderParent_SwapsDespitePreReserved()
    {
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        workflowContext.IsPreReserved = true;
        workflowContext.SubflowChainReserved = true;
        workflowContext.ChainReservedRelay = true;
        SetupContextFactory(context);
        SetupStepsToContinue();

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _fileAdmission.Received(1).ApplyAsync(context, workflowContext, Arg.Any<CancellationToken>());
        await _mockValidationService.Received(1)
            .ValidatePolicyAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
        await _mockValidationService.DidNotReceive()
            .ValidateAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// The discriminator is the relay flag, not the claim: a job re-entry of an accept that took (or
    /// inherited) the chain reserve carries SubflowChainReserved too, and its payload was swapped at
    /// that accept — it must not be swapped again.
    /// </summary>
    [Fact]
    public async Task RunAsync_JobReentryCarryingTheChainClaim_DoesNotSwapAgain()
    {
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        workflowContext.IsPreReserved = true;
        workflowContext.SubflowChainReserved = true;
        SetupContextFactory(context);
        SetupStepsToContinue();

        await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        await _fileAdmission.DidNotReceiveWithAnyArgs().ApplyAsync(default!, default!, default);
    }

    /// <summary>The start path swapped before persisting the instance row and says so.</summary>
    [Fact]
    public async Task RunAsync_PayloadAlreadyValidatedByStart_DoesNotSwapAgain()
    {
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        workflowContext.PayloadSchemaValidated = true;
        SetupContextFactory(context);
        SetupStepsToContinue();

        await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        await _fileAdmission.DidNotReceiveWithAnyArgs().ApplyAsync(default!, default!, default);
    }

    /// <summary>A store failure answers the caller before anything is reserved or run.</summary>
    [Fact]
    public async Task RunAsync_FileSwapFails_ReturnsTheErrorWithoutReserveOrSteps()
    {
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        SetupContextFactory(context);
        SetupStepsToContinue();
        _fileAdmission.ApplyAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Fail(WorkflowErrors.FileStoreUnavailable("vnext-blob-local")));

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileStoreUnavailable);
        await _mockAdmissionService.DidNotReceiveWithAnyArgs().ReserveAsync(default!, default);
        foreach (var step in _mockSteps)
            await step.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default);
    }

    #endregion

    #region History None Tests (vnext#1006)

    private TransitionExecutionContext CreateHistoryNoneContext()
    {
        var context = CreateTransitionExecutionContext();
        context.Workflow.SetHistory(HistoryMode.None);
        context.Instance.EnableDataBuffering();
        return context;
    }

    /// <summary>
    /// While a hop's steps run, a reader that reaches the instance by id (a script's GetFileAsync) sees the hop's
    /// pending data through <see cref="HopDataView"/>; after the run it reads the database again.
    /// </summary>
    [Fact]
    public async Task RunAsync_ExposesTheHopsPendingDataToReadersOfItsOwnInstance_OnlyWhileTheHopRuns()
    {
        var context = CreateTransitionExecutionContext();
        context.Instance.EnableDataBuffering();
        SetupContextFactory(context);
        SetupStepsToSucceed();
        InstanceData? seenInsideTheHop = null;
        _mockSteps.Single(s => s.Order == LifecycleOrder.OnEntry)
            .ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var instance = call.ArgAt<TransitionExecutionContext>(0).Instance;
                var delta = new JsonData("""{"passport":"moved"}""");
                instance.DataBuffer!.Accept(instance.Id, delta, InstanceData.ComputeDataHash(delta), "1.0.1", delta, VersionStrategy.IncreasePatch);
                seenInsideTheHop = HopDataView.PendingLatestOf(instance.Id);
                return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
            });

        await _pipeline.RunAsync(CreateWorkflowExecutionContext(context), CancellationToken.None);

        seenInsideTheHop.ShouldNotBeNull();
        HopDataView.PendingLatestOf(context.Instance.Id).ShouldBeNull();
    }

    /// <summary>
    /// Every hop buffers its data (the hop flush writes it), so "buffered" no longer means <c>history: none</c>.
    /// A full-history flow — buffered as the context factory now builds it — that rests at a non-Finish state
    /// settles normally: no <c>Instance:100046</c>, no fault, one rest flush.
    /// </summary>
    [Fact]
    public async Task FullHistory_BufferedHopRestingAtNonFinishState_SettlesWithoutFaulting()
    {
        var context = CreateTransitionExecutionContext();
        context.Instance.EnableDataBuffering();
        context.Instance.EnableTaskJournal();
        context.Workflow.SuppressesHistory.ShouldBeFalse();
        context.Instance.Busy();
        context.Directives.SetResolvedStatus(InstanceStatus.Active);
        SetupContextFactory(context);
        SetupStepsToSucceed();
        _mockInstanceRepository.TryReleaseBusyAsync(Arg.Any<Instance>(), Arg.Any<CancellationToken>()).Returns(true);

        var result = await _pipeline.RunAsync(CreateWorkflowExecutionContext(context), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        context.Instance.Status.ShouldNotBe(InstanceStatus.Faulted);
        context.Instance.GetPendingIncidents().ShouldBeEmpty();
        await _hopCommitter.Received(1).CommitAtRestAsync(
            context.Instance, context.Workflow, Arg.Any<BusyRelease?>(), Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>());
        await _mockInstanceRepository.DidNotReceive().UpdateAsync(
            Arg.Is<Instance>(x => x.Status.Equals(InstanceStatus.Faulted)), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A full-history chain that cannot build its next hop returns the failure as before; only a
    /// <c>history: none</c> stage is faulted there. Buffering must not turn it into a fault.
    /// </summary>
    [Fact]
    public async Task FullHistory_BufferedChainThatCannotContinue_ReturnsTheFailureWithoutFaulting()
    {
        var context = CreateTransitionExecutionContext();
        context.Instance.EnableDataBuffering();
        SetupContextFactory(context);
        _mockContextFactory.CreateFromPreloaded(Arg.Any<WorkflowExecutionContext>(),
                Arg.Any<Definitions.Workflow>(), Arg.Any<Instance>())
            .Returns(Result<TransitionExecutionContext>.Fail(Error.Failure("next.hop", "cannot build")));
        SetupStepsToSucceed();
        _mockSteps.Single(s => s.Order == LifecycleOrder.Auto)
            .ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.ArgAt<TransitionExecutionContext>(0).Directives.RequestNextTransition(
                    new NextTransitionRequest("auto-transition", "auto"));
                return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
            });

        var result = await _pipeline.RunAsync(CreateWorkflowExecutionContext(context), CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe("next.hop");
        context.Instance.Status.ShouldNotBe(InstanceStatus.Faulted);
    }

    [Fact]
    public async Task HistoryNone_StageRestingAtNonFinishState_IsWrittenThenFaulted()
    {
        // The hop that rests at a non-Finish state completed: it is written (its state and the stage's single data
        // write: a full flush, not an inline one), and only then is the instance faulted.
        var context = CreateHistoryNoneContext();
        SetupContextFactory(context);
        SetupStepsToSucceed();
        var hopInstance = context.Instance;

        var result = await _pipeline.RunAsync(CreateWorkflowExecutionContext(context), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        context.Instance.Status.ShouldBe(InstanceStatus.Faulted);
        context.Instance.GetPendingIncidents()
            .ShouldContain(i => i.ErrorCode == WorkflowErrorCodes.HistoryNoneNotTerminal);
        Received.InOrder(() =>
        {
            _hopCommitter.CommitAsync(hopInstance, context.Workflow, false, Arg.Any<CancellationToken>());
            _hopCommitter.DiscardAsync(hopInstance, Arg.Any<InstanceTransition?>(), Arg.Any<CancellationToken>());
        });
        await _hopCommitter.DidNotReceiveWithAnyArgs().CommitAtRestAsync(default!, default!, default, default!, default);
        await _mockStateNotificationScheduler.DidNotReceiveWithAnyArgs()
            .ScheduleAsync(default!, default);
    }

    [Fact]
    public async Task HistoryNone_StageThatCompleted_IsNotFaulted_AndRestsWithItsData()
    {
        var context = CreateHistoryNoneContext();
        SetupContextFactory(context);
        SetupStepsToSucceed();
        _mockSteps.Single(s => s.Order == LifecycleOrder.Finalize)
            .ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                callInfo.ArgAt<TransitionExecutionContext>(0).Instance.Complete(context.Domain);
                return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
            });

        var result = await _pipeline.RunAsync(CreateWorkflowExecutionContext(context), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        context.Instance.Status.ShouldBe(InstanceStatus.Completed);
        await _mockInstanceRepository.DidNotReceive().UpdateAsync(
            Arg.Is<Instance>(x => x.Status.Equals(InstanceStatus.Faulted)), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await _hopCommitter.Received(1).CommitAtRestAsync(
            context.Instance, context.Workflow, Arg.Any<BusyRelease?>(), Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HistoryNone_StepFailure_DiscardsTheHop_AndTheFaultWritesTheStage()
    {
        // history: none: the failed hop writes nothing of its own; the fault writes the stage's data (what its completed
        // hops buffered) together with the Faulted instance, and no record, since the flow keeps none.
        var context = CreateHistoryNoneContext();
        context.Items[WellKnownItems.InstanceTransition] = InstanceTransition.Create(
            Guid.NewGuid(), context.InstanceId, context.TransitionKey, "state1", TriggerType.Manual,
            new JsonData("{}"), new JsonData("{}"));
        SetupContextFactory(context);
        SetupStepsToSucceed();
        _mockSteps[0].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<StepOutcome>.Fail(Error.Failure("step.failed", "boom"))));

        var result = await _pipeline.RunAsync(CreateWorkflowExecutionContext(context), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        context.Instance.Status.ShouldBe(InstanceStatus.Faulted);
        await _hopCommitter.DidNotReceiveWithAnyArgs().CommitAsync(default!, default!, default, default);
        await _hopCommitter.Received(1).DiscardAsync(Arg.Any<Instance>(), null, Arg.Any<CancellationToken>());
        await _hopCommitter.Received(1).CommitFaultAsync(
            Arg.Any<Instance>(), Arg.Any<DiscardedHop>(), Arg.Any<Definitions.Workflow>(),
            Arg.Any<Func<CancellationToken, Task<Instance>>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AJobArmedByTheHop_IsEnqueuedOnlyAfterTheHopsFlushCommitted()
    {
        // Phase 4: the job row joins the flush; the scheduler is reached only once that flush committed.
        var context = CreateTransitionExecutionContext();
        SetupContextFactory(context);
        SetupStepsToSucceed();
        var order = new List<string>();
        _mockSteps.Single(s => s.Order == LifecycleOrder.Schedule)
            .ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<TransitionExecutionContext>().Directives.DeferJobArmUntilFlushed(_ =>
                {
                    order.Add("arm");
                    return Task.CompletedTask;
                });
                return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
            });
        _hopCommitter
            .CommitAtRestAsync(Arg.Any<Instance>(), Arg.Any<Definitions.Workflow>(), Arg.Any<BusyRelease?>(),
                Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                order.Add("flush");
                return call.Arg<Func<CancellationToken, Task>>()(call.Arg<CancellationToken>());
            });

        var result = await _pipeline.RunAsync(CreateWorkflowExecutionContext(context), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        order.ShouldBe(["flush", "arm"]);
        context.Directives.ConsumeJobArms().ShouldBeEmpty();
    }

    [Fact]
    public async Task AJobArmedByAHopThatFailsLater_IsNeverEnqueued()
    {
        // Phase 4: a discarded hop leaves no job — neither its row (cleared with the hop's change set) nor a scheduler
        // entry (its deferred enqueue is dropped with the hop).
        var context = CreateTransitionExecutionContext();
        SetupContextFactory(context);
        SetupStepsToSucceed();
        var armed = false;
        _mockSteps.Single(s => s.Order == LifecycleOrder.Schedule)
            .ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<TransitionExecutionContext>().Directives.DeferJobArmUntilFlushed(_ =>
                {
                    armed = true;
                    return Task.CompletedTask;
                });
                return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
            });
        _mockSteps.Single(s => s.Order == LifecycleOrder.Finalize)
            .ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<StepOutcome>.Fail(Error.Failure("step.failed", "boom"))));

        var result = await _pipeline.RunAsync(CreateWorkflowExecutionContext(context), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        context.Instance.Status.ShouldBe(InstanceStatus.Faulted);
        armed.ShouldBeFalse();
        await _hopCommitter.Received(1).DiscardAsync(Arg.Any<Instance>(), Arg.Any<InstanceTransition?>(), Arg.Any<CancellationToken>());
        await _hopCommitter.DidNotReceiveWithAnyArgs().CommitAtRestAsync(default!, default!, default, default!, default);
    }

    [Fact]
    public async Task AJobEnqueueThatFailsAfterTheFlush_DoesNotFaultTheWrittenHop()
    {
        var context = CreateTransitionExecutionContext();
        SetupContextFactory(context);
        SetupStepsToSucceed();
        _mockSteps.Single(s => s.Order == LifecycleOrder.Schedule)
            .ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<TransitionExecutionContext>().Directives.DeferJobArmUntilFlushed(
                    _ => throw new InvalidOperationException("scheduler down"));
                return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
            });

        var result = await _pipeline.RunAsync(CreateWorkflowExecutionContext(context), CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        context.Instance.Status.ShouldNotBe(InstanceStatus.Faulted);
        await _hopCommitter.DidNotReceiveWithAnyArgs().DiscardAsync(default!, default, default);
    }

    #endregion

    #region Fault Handling Tests

    [Fact]
    public async Task RunAsync_WhenStepFails_Stamps_Filtered_Request_Headers_On_SubFaultedEvent()
    {
        var policy = new CarriedHeaderPolicy(
            Options.Create(new SubFlowCarriedHeadersOptions()), NullLogger<CarriedHeaderPolicy>.Instance);
        var pipeline = new TransitionPipeline(
            new TransitionExecutor(_mockSteps, Substitute.For<ILogger<TransitionExecutor>>()),
            new ContinuationDispatcher(new IContinuationStrategy[] { new InlineContinuationStrategy() }),
            _mockBusyMarker, _mockContextFactory, _mockInstanceRepository, _mockInstanceJobRepository,
            _mockUowManager, _mockValidationService, new PipelineProfileResolver(),
            _mockStateNotificationScheduler, _mockAdmissionService, _mockStatusLock, _fileAdmission,
            _hopCommitter, _clock, _mockLogger, carriedHeaderPolicy: policy);
        var context = CreateTransitionExecutionContext(headers: new Dictionary<string, string?>
        {
            ["sub"] = "u1", ["Authorization"] = "Bearer x", ["X-Custom"] = "v"
        });
        var instance = context.Instance;
        instance.ExtraProperties[DomainConsts.MetaDataKeys.FlowType] = WorkflowType.SubFlow.Code;
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Id] = Guid.NewGuid().ToString();
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Domain] = "parent-domain";
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Flow] = "parent-flow";
        instance.ExtraProperties[DomainConsts.MetaDataKeys.Version] = "1.0.0";
        SetupContextFactory(context);
        SetupStepsToSucceed();
        _mockSteps[0].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<StepOutcome>.Fail(Error.Failure("step.failed", "boom"))));

        await pipeline.RunAsync(CreateWorkflowExecutionContext(context), CancellationToken.None);

        var evt = instance.GetDomainEvents().Select(e => e.Event).OfType<InstanceSubFaultedEvent>().Single();
        evt.CarriedHeaders!.OrderBy(k => k.Key).ToDictionary(k => k.Key, k => k.Value)
            .ShouldBe(new Dictionary<string, string?> { ["sub"] = "u1", ["x-custom"] = "v" });
    }

    /// <summary>
    /// vnext#1268: a step that throws (an agent script, say) faults the hop, and the fault incident
    /// keeps the exception's full rendering — type, message, inner exception and frames.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenAStepThrows_TheFaultIncidentKeepsTheStackTrace()
    {
        var context = CreateTransitionExecutionContext();
        SetupContextFactory(context);
        SetupStepsToSucceed();
        var thrown = new InvalidOperationException("agent script failed", new FormatException("bad hint"));
        _mockSteps[1].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns<Task<Result<StepOutcome>>>(_ => throw thrown);

        await _pipeline.RunAsync(CreateWorkflowExecutionContext(context), CancellationToken.None);

        var incident = context.Instance.GetLoadedIncidents().ShouldHaveSingleItem();
        incident.ErrorCode.ShouldBe(nameof(InvalidOperationException));
        var trace = incident.StackTrace.ShouldNotBeNull();
        trace.ShouldBe(thrown.ToString());
        trace.ShouldContain(nameof(FormatException));
    }

    /// <summary>
    /// vnext#1268: a step that reports a script failure as an error (transition mapping, resource-lock
    /// key, timer) leaves the exception on the context; the fault incident takes its stack trace from
    /// there, while its code and message stay the step's own error.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenAStepRecordsAFailureCause_TheFaultIncidentKeepsItsStackTrace()
    {
        var context = CreateTransitionExecutionContext();
        SetupContextFactory(context);
        SetupStepsToSucceed();
        var cause = new ArgumentException("the transition mapping found no customer");
        _mockSteps[1].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<TransitionExecutionContext>().FailureCause = cause;
                return Task.FromResult(Result<StepOutcome>.Fail(
                    Error.Failure("Execution:200002", "Failed to execute transition mapping: " + cause.Message)));
            });

        await _pipeline.RunAsync(CreateWorkflowExecutionContext(context), CancellationToken.None);

        var incident = context.Instance.GetLoadedIncidents().ShouldHaveSingleItem();
        incident.ErrorCode.ShouldBe("Execution:200002");
        incident.Message.ShouldBe("Failed to execute transition mapping: " + cause.Message);
        incident.StackTrace.ShouldBe(cause.ToString());
    }

    /// <summary>
    /// vnext#1268: an exception outside any step — here a step's directive mutation, which runs in the
    /// executor's own loop — is caught by the executor's outer catch and kept the same way.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenTheExecutorLoopThrows_TheFaultIncidentKeepsTheStackTrace()
    {
        var context = CreateTransitionExecutionContext();
        SetupContextFactory(context);
        SetupStepsToSucceed();
        var thrown = new InvalidOperationException("directive mutation failed");
        _mockSteps[1].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.With(_ => throw thrown))));

        await _pipeline.RunAsync(CreateWorkflowExecutionContext(context), CancellationToken.None);

        var incident = context.Instance.GetLoadedIncidents().ShouldHaveSingleItem();
        incident.ErrorCode.ShouldBe("PipelineException");
        incident.StackTrace.ShouldBe(thrown.ToString());
    }

    /// <summary>vnext#1268: the fault's log line carries the same exception the incident keeps.</summary>
    [Fact]
    public async Task RunAsync_WhenAStepRecordsAFailureCause_TheFaultLogCarriesTheException()
    {
        var context = CreateTransitionExecutionContext();
        SetupContextFactory(context);
        SetupStepsToSucceed();
        _mockLogger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var cause = new ArgumentException("the transition mapping found no customer");
        _mockSteps[1].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<TransitionExecutionContext>().FailureCause = cause;
                return Task.FromResult(Result<StepOutcome>.Fail(Error.Failure("Execution:200002", "mapping failed")));
            });

        await _pipeline.RunAsync(CreateWorkflowExecutionContext(context), CancellationToken.None);

        _mockLogger.Received(1).Log(
            LogLevel.Warning,
            Arg.Is<EventId>(e => e.Id == 10130),
            Arg.Any<Arg.AnyType>(),
            cause,
            Arg.Any<Func<Arg.AnyType, Exception?, string>>());
    }

    [Fact]
    public async Task RunAsync_WhenAStepFailsWithoutAnException_TheFaultIncidentHasNoStackTrace()
    {
        var context = CreateTransitionExecutionContext();
        SetupContextFactory(context);
        SetupStepsToSucceed();
        _mockSteps[1].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<StepOutcome>.Fail(Error.Failure("step.failed", "boom"))));

        await _pipeline.RunAsync(CreateWorkflowExecutionContext(context), CancellationToken.None);

        context.Instance.GetLoadedIncidents().ShouldHaveSingleItem().StackTrace.ShouldBeNull();
    }

    [Fact]
    public async Task RunAsync_WhenStepFails_ShouldMarkInstanceFaultedWithSuccessResult()
    {
        // Arrange
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        var error = Error.Failure("step.failed", "Step execution failed");
        var executionCount = 0;

        SetupContextFactory(context);

        for (int i = 0; i < 2; i++)
        {
            _mockSteps[i].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    executionCount++;
                    return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
                });
        }

        _mockSteps[2].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                executionCount++;
                return Task.FromResult(Result<StepOutcome>.Fail(error));
            });

        for (int i = 3; i < _mockSteps.Count; i++)
        {
            _mockSteps[i].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue())));
        }

        // Act
        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        executionCount.ShouldBe(3);
        await _hopCommitter.Received(1).CommitFaultAsync(
            Arg.Any<Instance>(), Arg.Any<DiscardedHop>(), Arg.Any<Definitions.Workflow>(),
            Arg.Any<Func<CancellationToken, Task<Instance>>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_WhenAHopFaults_TheRunCarriesTheFaultedReload()
    {
        // vnext#1252 / single-commit hop: the fault is written on a reload in a unit of work of its own. The aggregate the
        // run held carries the failed hop's in-memory work and is discarded, so the run — the sync response is built from
        // it — carries the faulted reload, as written. The discarded aggregate keeps none of the failed hop's events.
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        var hopInstance = context.Instance;
        var reloaded = Instance.Create(context.InstanceId, context.WorkflowKey, "1.0.0");
        SetupContextFactory(context);
        _mockInstanceRepository
            .FindWithAllCorrelationsAndDataAsync(context.InstanceId, Arg.Any<CancellationToken>())
            .Returns(reloaded);
        _mockSteps[0].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<StepOutcome>.Fail(Error.Failure("step.failed", "Step execution failed")));

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.Instance.ShouldBeSameAs(reloaded);
        reloaded.Status.ShouldBe(InstanceStatus.Faulted);
        reloaded.HasActiveIncident.ShouldBeTrue();
        hopInstance.GetDomainEvents().ShouldBeEmpty();
        await _hopCommitter.Received(1).DiscardAsync(hopInstance, Arg.Any<InstanceTransition?>(), Arg.Any<CancellationToken>());
        await _mockInstanceRepository.DidNotReceiveWithAnyArgs().AcceptPersistedStatusAsync(default!, default);
    }

    /// <summary>
    /// One failure, one incident: the incident a task step recorded on the failed hop (a boundary's verdict, an
    /// unhandled task failure) is moved onto the reload the fault writes, and the fault adds no fallback of its own.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenTheFailedHopRecordedItsIncident_TheFaultWritesExactlyThatOne()
    {
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        var reloaded = Instance.Create(context.InstanceId, context.WorkflowKey, "1.0.0");
        SetupContextFactory(context);
        SetupStepsToSucceed();
        _mockInstanceRepository
            .FindWithAllCorrelationsAndDataAsync(context.InstanceId, Arg.Any<CancellationToken>())
            .Returns(reloaded);
        _mockSteps.Single(s => s.Order == LifecycleOrder.OnExecute)
            .ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.ArgAt<TransitionExecutionContext>(0).Instance.AddIncident(InstanceIncidentFactory.Create(
                    "state1", context.TransitionKey, "failing-task", "downstream refused", "500", "Task"));
                return Task.FromResult(Result<StepOutcome>.Fail(Error.Failure("500", "downstream refused")));
            });

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        reloaded.Status.ShouldBe(InstanceStatus.Faulted);
        reloaded.GetPendingIncidents().ShouldHaveSingleItem().Task.ShouldBe("failing-task");
    }

    /// <summary>
    /// A failure that recorded nothing (a pipeline error with no task error behind it) gets the fallback pipeline
    /// incident — exactly one.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenTheFailedHopRecordedNoIncident_TheFaultWritesOneFallback()
    {
        var context = CreateTransitionExecutionContext();
        var reloaded = Instance.Create(context.InstanceId, context.WorkflowKey, "1.0.0");
        SetupContextFactory(context);
        SetupStepsToSucceed();
        _mockInstanceRepository
            .FindWithAllCorrelationsAndDataAsync(context.InstanceId, Arg.Any<CancellationToken>())
            .Returns(reloaded);
        _mockSteps.Single(s => s.Order == LifecycleOrder.OnExecute)
            .ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<StepOutcome>.Fail(Error.Failure("pipeline.failed", "no task behind it")));

        await _pipeline.RunAsync(CreateWorkflowExecutionContext(context), CancellationToken.None);

        var incident = reloaded.GetPendingIncidents().ShouldHaveSingleItem();
        incident.ErrorCode.ShouldBe("pipeline.failed");
        incident.ErrorLayer.ShouldBe("Pipeline");
    }

    private TransitionPipeline CreatePipelineWithCleanupDecider(ITerminalCleanupDecider decider) =>
        new(
            new TransitionExecutor(_mockSteps, Substitute.For<ILogger<TransitionExecutor>>()),
            new ContinuationDispatcher(new IContinuationStrategy[] { new InlineContinuationStrategy() }),
            _mockBusyMarker,
            _mockContextFactory,
            _mockInstanceRepository,
            _mockInstanceJobRepository,
            _mockUowManager,
            _mockValidationService,
            new PipelineProfileResolver(),
            _mockStateNotificationScheduler,
            _mockAdmissionService,
            _mockStatusLock,
            _fileAdmission,
            _hopCommitter,
            _clock,
            _mockLogger,
            cleanupDecider: decider);

    private static ITerminalCleanupDecider CleanupDeciderAnswering(TerminalCleanupReason reason)
    {
        var decider = Substitute.For<ITerminalCleanupDecider>();
        decider.DecideAsync(Arg.Any<Instance>(), Arg.Any<Definitions.Workflow>(), Arg.Any<State?>(), Arg.Any<CancellationToken>())
            .Returns(reason);
        return decider;
    }

    private async Task<Instance> RunFaultingHopAsync(ITerminalCleanupDecider? decider, Action<Instance>? prepareReload = null)
    {
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        var reloaded = Instance.Create(context.InstanceId, context.WorkflowKey, "1.0.0");
        prepareReload?.Invoke(reloaded);
        SetupContextFactory(context);
        _mockInstanceRepository
            .FindWithAllCorrelationsAndDataAsync(context.InstanceId, Arg.Any<CancellationToken>())
            .Returns(reloaded);
        _mockSteps[0].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<StepOutcome>.Fail(Error.Failure("step.failed", "Step execution failed")));

        var pipeline = decider is null ? _pipeline : CreatePipelineWithCleanupDecider(decider);
        var result = await pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        reloaded.Status.ShouldBe(InstanceStatus.Faulted);
        return reloaded;
    }

    private static IEnumerable<object> RaisedEvents(Instance instance) =>
        instance.GetDomainEvents().Select(e => (object)e.Event);

    [Fact]
    public async Task RunAsync_WhenAHopFaultsWithNothingToCleanUp_NoFaultCleanupEventIsRaised()
    {
        var decider = CleanupDeciderAnswering(TerminalCleanupReason.NotNeeded);

        var reloaded = await RunFaultingHopAsync(decider);

        RaisedEvents(reloaded).OfType<InstanceFaultedCleanupEvent>().ShouldBeEmpty();
        // Decided as a fault (no terminal state), before the fault's own unit of work.
        await decider.Received(1).DecideAsync(
            Arg.Any<Instance>(), Arg.Any<Definitions.Workflow>(), null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_WhenAHopFaultsAndTheReloadTracksAResourceLock_TheFaultCleanupEventIsRaised()
    {
        // Nothing releases a lock in-request on a fault: the cleanup is the release, whichever copy knows the lock.
        var reloaded = await RunFaultingHopAsync(
            CleanupDeciderAnswering(TerminalCleanupReason.NotNeeded),
            r => r.TrackResourceLock("txnlimit:a"));

        RaisedEvents(reloaded).OfType<InstanceFaultedCleanupEvent>().ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData(TerminalCleanupReason.ActiveJobs)]
    [InlineData(TerminalCleanupReason.ResourceLocks)]
    [InlineData(TerminalCleanupReason.FlowTimeout)]
    [InlineData(TerminalCleanupReason.ProbeFailed)]
    public async Task RunAsync_WhenAHopFaultsWithSomethingToCleanUp_TheFaultCleanupEventIsRaised(TerminalCleanupReason reason)
    {
        var reloaded = await RunFaultingHopAsync(CleanupDeciderAnswering(reason));

        var cleanup = RaisedEvents(reloaded).OfType<InstanceFaultedCleanupEvent>().ShouldHaveSingleItem();
        cleanup.FaultedAt.ShouldBe(reloaded.CompletedAt!.Value);
    }

    [Fact]
    public async Task RunAsync_WhenAHopFaultsWithoutADecider_TheFaultCleanupEventIsRaisedAsBefore()
    {
        var reloaded = await RunFaultingHopAsync(decider: null);

        RaisedEvents(reloaded).OfType<InstanceFaultedCleanupEvent>().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task RunAsync_WhenTheFaultReloadFindsNothing_TheFaultedRunInstanceIsNotMirroredOntoItself()
    {
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        SetupContextFactory(context);
        _mockSteps[0].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<StepOutcome>.Fail(Error.Failure("step.failed", "Step execution failed")));

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        context.Instance.Status.ShouldBe(InstanceStatus.Faulted);
        await _mockInstanceRepository.DidNotReceive()
            .AcceptPersistedStatusAsync(Arg.Any<Instance>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_WhenHopFailsAfterTokenCancelled_FaultWriteUsesLiveToken()
    {
        // The caller's token is cancelled (client disconnect) while a step runs and the step then
        // fails. The fault write exists because of that failure, so it must not run on the
        // cancelled token or the instance stays Busy.
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        using var cts = new CancellationTokenSource();
        SetupContextFactory(context);

        foreach (var step in _mockSteps)
        {
            step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue())));
        }

        _mockSteps[2].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cts.Cancel();
                return Task.FromResult(Result<StepOutcome>.Fail(Error.Failure("step.failed", "Step execution failed")));
            });

        await _pipeline.RunAsync(workflowContext, cts.Token);

        await _hopCommitter.Received(1).CommitFaultAsync(
            Arg.Any<Instance>(), Arg.Any<DiscardedHop>(), Arg.Any<Definitions.Workflow>(),
            Arg.Any<Func<CancellationToken, Task<Instance>>>(), Arg.Is<CancellationToken>(t => !t.IsCancellationRequested));
    }

    [Fact]
    public async Task RunAsync_WhenStepFailsWithClientFacingError_ShouldFaultInstanceAndReturnFailure()
    {
        // A caller-actionable failure (ResourceLockConflict) must fault the instance AND surface the
        // failure so the HTTP layer returns the mapped status (409) instead of "200 + Status=F".
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        var error = Error.Conflict(WorkflowErrorCodes.ResourceLockConflict, "Resource is already locked");

        SetupContextFactory(context);

        _mockSteps[0].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<StepOutcome>.Fail(error)));
        for (int i = 1; i < _mockSteps.Count; i++)
        {
            _mockSteps[i].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue())));
        }

        // Act
        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        // Assert: instance still faulted...
        await _hopCommitter.Received(1).CommitFaultAsync(
            Arg.Any<Instance>(), Arg.Any<DiscardedHop>(), Arg.Any<Definitions.Workflow>(),
            Arg.Any<Func<CancellationToken, Task<Instance>>>(), Arg.Any<CancellationToken>());
        // ...but the failure is propagated to the caller (→ 409), not swallowed into a success.
        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.ResourceLockConflict);
    }

    [Fact]
    public async Task RunAsync_WhenStepReturnsStop_ShouldStopPipeline()
    {
        // Arrange
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        var executionCount = 0;

        SetupContextFactory(context);

        for (int i = 0; i < 2; i++)
        {
            _mockSteps[i].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    executionCount++;
                    return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
                });
        }

        _mockSteps[2].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                executionCount++;
                return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Stop()));
            });

        for (int i = 3; i < _mockSteps.Count; i++)
        {
            _mockSteps[i].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue())));
        }

        // Act
        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        executionCount.ShouldBe(3);
    }

    [Fact]
    public async Task RunAsync_WhenSkipImmediateExecution_ShouldNotReserveOrExecuteSteps()
    {
        // Arrange
        var context = CreateTransitionExecutionContext();
        context.SkipImmediateExecution = true;
        var workflowContext = CreateWorkflowExecutionContext(context);

        SetupContextFactory(context);

        // Act
        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        await _mockAdmissionService.DidNotReceive()
            .ReserveAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    #endregion

    #region Error boundary rerouting of pipeline failures

    /// <summary>
    /// A lock conflict is a "come back later", not a broken instance: ResourceLock fails at order 25,
    /// so nothing ran and the instance never left its state. When the state's own errorBoundary names
    /// a transition for Execution:200010, the pipeline must hop there instead of faulting — that is
    /// what keeps a limit-management child (and the approvals its parent already collected) alive.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenResourceLockConflicts_AndTheStateBoundaryNamesATransition_ShouldRerouteWithoutFaulting()
    {
        // Arrange
        var context = CreateContextWithStateBoundary(BoundaryRoutingToWaitState());
        var rerouted = CreateTransitionExecutionContext("limit-lock-busy");
        var workflowContext = CreateWorkflowExecutionContext(context);
        var pipeline = CreatePipelineWithErrorBoundary();

        SetupContextFactory(context);
        WorkflowExecutionContext? hopContext = null;
        _mockContextFactory.CreateFromPreloaded(Arg.Any<WorkflowExecutionContext>(),
                Arg.Any<Definitions.Workflow>(), Arg.Any<Instance>())
            .Returns(callInfo =>
            {
                hopContext = callInfo.ArgAt<WorkflowExecutionContext>(0);
                return Result<TransitionExecutionContext>.Ok(rerouted);
            });

        SetupStepsToSucceed();
        var conflictedOnce = false;
        _mockSteps[0].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                // Only the first hop conflicts; the boundary transition itself must run clean.
                if (conflictedOnce)
                    return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
                conflictedOnce = true;
                return Task.FromResult(Result<StepOutcome>.Fail(
                    Error.Conflict(WorkflowErrorCodes.ResourceLockConflict, "Resource is already locked")));
            });

        // Act
        var result = await pipeline.RunAsync(workflowContext, CancellationToken.None);

        // Assert — rerouted, not faulted.
        result.IsSuccess.ShouldBeTrue();
        hopContext.ShouldNotBeNull();
        hopContext!.TransitionKey.ShouldBe("limit-lock-busy");
        await _mockInstanceRepository.DidNotReceive()
            .UpdateAsync(
                Arg.Is<Instance>(x => x.Status.Equals(InstanceStatus.Faulted)),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>());

        // ...and the reroute left a trace, so "why did this instance change course?" is answerable.
        var incident = context.Instance.GetLoadedIncidents().ShouldHaveSingleItem();
        incident.ErrorCode.ShouldBe(WorkflowErrorCodes.ResourceLockConflict);
        incident.ErrorLayer.ShouldBe(ErrorLayer.Pipeline.ToString());
    }

    /// <summary>
    /// The boundary is opt-in. A workflow that declares no rule for the conflict keeps the old
    /// behaviour exactly: faulted instance plus a propagated failure the API maps to 409.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenResourceLockConflicts_AndNoBoundaryRuleMatches_ShouldStillFaultAndPropagate()
    {
        // Arrange — a boundary that only handles an unrelated code.
        var unrelated = new ErrorBoundary(
            [new ErrorHandlerRule { ErrorCodes = ["Task:400007"], Action = ErrorAction.Rollback, Transition = "somewhere-else" }],
            null);
        var context = CreateContextWithStateBoundary(unrelated);
        var workflowContext = CreateWorkflowExecutionContext(context);
        var pipeline = CreatePipelineWithErrorBoundary();

        SetupContextFactory(context);
        SetupStepsToSucceed();
        _mockSteps[0].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<StepOutcome>.Fail(
                Error.Conflict(WorkflowErrorCodes.ResourceLockConflict, "Resource is already locked"))));

        // Act
        var result = await pipeline.RunAsync(workflowContext, CancellationToken.None);

        // Assert
        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.ResourceLockConflict);
        await _hopCommitter.Received(1).CommitFaultAsync(
            Arg.Any<Instance>(), Arg.Any<DiscardedHop>(), Arg.Any<Definitions.Workflow>(),
            Arg.Any<Func<CancellationToken, Task<Instance>>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// onConflict: Reject is the "tell the caller, touch nothing" policy. The step never started, so
    /// faulting a healthy instance over a condition the caller can simply retry would be wrong: the
    /// failure is returned (→ 409) and the instance is left exactly as it was. It must not reach the
    /// boundary either — rerouting a rejection would defeat the point of asking the caller to retry.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenResourceLockIsRejected_ShouldReturnFailureWithoutFaultingOrRerouting()
    {
        // Arrange — the boundary would match ANY code, so a reroute here would be visible.
        var catchAll = new ErrorBoundary(
            [new ErrorHandlerRule { ErrorCodes = ["*"], Action = ErrorAction.Rollback, Transition = "limit-lock-busy" }],
            null);
        var context = CreateContextWithStateBoundary(catchAll);
        var workflowContext = CreateWorkflowExecutionContext(context);
        var pipeline = CreatePipelineWithErrorBoundary();

        SetupContextFactory(context);
        SetupStepsToSucceed();
        _mockSteps[0].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<StepOutcome>.Fail(
                Error.Conflict(WorkflowErrorCodes.ResourceLockRejected, "Resource is already locked"))));

        // Act
        var result = await pipeline.RunAsync(workflowContext, CancellationToken.None);

        // Assert
        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.ResourceLockRejected);
        await _mockInstanceRepository.DidNotReceive()
            .UpdateAsync(
                Arg.Is<Instance>(x => x.Status.Equals(InstanceStatus.Faulted)),
                Arg.Any<bool>(),
                Arg.Any<CancellationToken>());
        _mockContextFactory.DidNotReceive().CreateFromPreloaded(
            Arg.Any<WorkflowExecutionContext>(), Arg.Any<Definitions.Workflow>(), Arg.Any<Instance>());
    }

    private static ErrorBoundary BoundaryRoutingToWaitState() => new(
        [
            new ErrorHandlerRule
            {
                ErrorCodes = [WorkflowErrorCodes.ResourceLockConflict],
                Action = ErrorAction.Rollback,
                Transition = "limit-lock-busy",
                Priority = 10,
            }
        ],
        null);

    /// <summary>
    /// Same fixture as <see cref="CreateTransitionExecutionContext"/>, except the instance is already
    /// stamped into state1 (the boundary is looked up by the instance's CURRENT state) and that state
    /// carries the given boundary.
    /// </summary>
    private TransitionExecutionContext CreateContextWithStateBoundary(ErrorBoundary boundary)
    {
        var context = CreateTransitionExecutionContext();
        var state = context.Workflow.GetState("state1").Value!;
        state.SetErrorBoundary(boundary);
        context.Instance.ChangeState(state);
        return context;
    }

    private TransitionPipeline CreatePipelineWithErrorBoundary()
    {
        return new TransitionPipeline(
            new TransitionExecutor(_mockSteps, Substitute.For<ILogger<TransitionExecutor>>()),
            new ContinuationDispatcher(new IContinuationStrategy[] { new InlineContinuationStrategy() }),
            _mockBusyMarker,
            _mockContextFactory,
            _mockInstanceRepository,
            _mockInstanceJobRepository,
            _mockUowManager,
            _mockValidationService,
            new PipelineProfileResolver(),
            _mockStateNotificationScheduler,
            _mockAdmissionService,
            _mockStatusLock,
            _fileAdmission,
            _hopCommitter,
            _clock,
            _mockLogger,
            errorBoundaryResolver: new ErrorBoundaryResolver(Substitute.For<ILogger<ErrorBoundaryResolver>>()));
    }

    #endregion


    #region State Notification Tests

    [Fact]
    public async Task RunAsync_WhenSettledStateDeclaresNotification_ShouldScheduleStateNotification()
    {
        // Arrange
        var context = CreateTransitionExecutionContext();
        context.Target = CreateStateWithNotification("approved");
        var workflowContext = CreateWorkflowExecutionContext(context);

        SetupContextFactory(context);
        SetupStepsToSucceed();

        // Act
        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        // Assert: settled (no next transition) + target declares a state notification -> scheduled once
        result.IsSuccess.ShouldBeTrue();
        await _mockStateNotificationScheduler.Received(1).ScheduleAsync(
            Arg.Is<TransitionExecutionContext>(c => c.Target!.Key == "approved"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_WhenSettledStateHasNoNotification_ShouldNotScheduleStateNotification()
    {
        // Arrange: default target is null / declares no notification
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);

        SetupContextFactory(context);
        SetupStepsToSucceed();

        // Act
        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        // Assert
        result.IsSuccess.ShouldBeTrue();
        await _mockStateNotificationScheduler.DidNotReceive().ScheduleAsync(
            Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_WithAutoChain_ShouldScheduleOnlyForRestingState()
    {
        // Arrange: hop 1 lands on an intermediate state (with a notification) that auto-chains to a
        // second hop landing on the final resting state (also with a notification). Only the resting
        // hop should schedule — intermediate hops carry a next transition and never reach the hook.
        var context1 = CreateTransitionExecutionContext();
        context1.Target = CreateStateWithNotification("intermediate");
        var context2 = CreateTransitionExecutionContext("auto-transition");
        context2.Target = CreateStateWithNotification("final");
        var workflowContext = CreateWorkflowExecutionContext(context1);
        var contextCallCount = 0;
        _mockContextFactory.CreateFromPreloaded(Arg.Any<WorkflowExecutionContext>(),
                Arg.Any<Definitions.Workflow>(), Arg.Any<Instance>())
            .Returns(_ => { contextCallCount++; return Result<TransitionExecutionContext>.Ok(context2); });

        _mockContextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                contextCallCount++;
                return Task.FromResult(
                    contextCallCount == 1
                        ? Result<TransitionExecutionContext>.Ok(context1)
                        : Result<TransitionExecutionContext>.Ok(context2));
            });

        foreach (var step in _mockSteps)
        {
            if (step.Order == LifecycleOrder.Auto)
            {
                var callCount = 0;
                step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                    .Returns(callInfo =>
                    {
                        callCount++;
                        if (callCount == 1)
                        {
                            var ctx = callInfo.ArgAt<TransitionExecutionContext>(0);
                            ctx.Directives.RequestNextTransition(new NextTransitionRequest("auto-transition", "auto"));
                            return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.SkipTo(LifecycleOrder.Finalize)));
                        }
                        return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
                    });
            }
            else
            {
                step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue())));
            }
        }

        // Act
        await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        // Assert: scheduled once, for the resting state only
        await _mockStateNotificationScheduler.Received(1).ScheduleAsync(
            Arg.Is<TransitionExecutionContext>(c => c.Target!.Key == "final"),
            Arg.Any<CancellationToken>());
        await _mockStateNotificationScheduler.DidNotReceive().ScheduleAsync(
            Arg.Is<TransitionExecutionContext>(c => c.Target!.Key == "intermediate"),
            Arg.Any<CancellationToken>());
    }

    #endregion

    #region Hop flush (single-commit hop)

    /// <summary>
    /// A hop is written by ONE flush. When it ends at a rest point, the guarded Busy→Active release runs
    /// inside that flush (same transaction as the state), and the notification job — an external call — is
    /// armed only after it committed.
    /// </summary>
    [Fact]
    public async Task RunAsync_ASingleHop_IsWrittenByOneFlushThatCarriesTheBusyRelease()
    {
        var context = CreateTransitionExecutionContext();
        context.Target = CreateStateWithNotification("approved");
        var workflowContext = CreateWorkflowExecutionContext(context);
        SetupContextFactory(context);
        SetupStepsToSucceed();
        context.Instance.Busy();
        context.Directives.SetResolvedStatus(InstanceStatus.Active);

        var insideFlush = false;
        bool? releasedInsideFlush = null;
        _hopCommitter
            .CommitAtRestAsync(Arg.Any<Instance>(), Arg.Any<Definitions.Workflow>(), Arg.Any<BusyRelease?>(), Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                insideFlush = true;
                await call.Arg<Func<CancellationToken, Task>>()(CancellationToken.None);
                insideFlush = false;
            });
        _mockInstanceRepository.TryReleaseBusyAsync(Arg.Any<Instance>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                releasedInsideFlush = insideFlush;
                return true;
            });

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _hopCommitter.Received(1).CommitAtRestAsync(context.Instance, Arg.Any<Definitions.Workflow>(), Arg.Any<BusyRelease?>(), Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>());
        await _hopCommitter.DidNotReceiveWithAnyArgs().CommitAsync(default!, default!, default, default);
        releasedInsideFlush.ShouldBe(true);
        Received.InOrder(() =>
        {
            _hopCommitter.CommitAtRestAsync(context.Instance, Arg.Any<Definitions.Workflow>(), Arg.Any<BusyRelease?>(), Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>());
            _mockStateNotificationScheduler.ScheduleAsync(context, Arg.Any<CancellationToken>());
        });
    }

    /// <summary>
    /// The guard on the folded release: when the row is no longer Busy the CAS loses, the run's copy keeps
    /// its status (so the flush has no status to write over the winner's) and no activation is claimed.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenTheFoldedBusyReleaseLosesItsGuard_TheFlushWritesNoStatusAndClaimsNoActivation()
    {
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        SetupContextFactory(context);
        SetupStepsToSucceed();
        context.Instance.Busy();
        context.Directives.SetResolvedStatus(InstanceStatus.Active);
        _mockInstanceRepository.TryReleaseBusyAsync(Arg.Any<Instance>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        await _mockInstanceRepository.Received(1).TryReleaseBusyAsync(context.Instance, Arg.Any<CancellationToken>());
        context.Instance.Status.ShouldBe(InstanceStatus.Busy);
        context.Directives.Activation.ShouldBeNull();
        await _hopCommitter.Received(1).CommitAtRestAsync(context.Instance, Arg.Any<Definitions.Workflow>(), Arg.Any<BusyRelease?>(), Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// An inline automatic chain: every hop gets exactly one flush — the first before the next hop's context
    /// is built on the same in-memory instance, the last at the rest point.
    /// </summary>
    [Fact]
    public async Task RunAsync_WithAutoChain_FlushesEveryHopOnceBeforeTheNextHopStarts()
    {
        var context1 = CreateTransitionExecutionContext();
        var context2 = CreateTransitionExecutionContext("auto-transition");
        context2.Instance = context1.Instance;
        var workflowContext = CreateWorkflowExecutionContext(context1);
        SetupContextFactory(context1);
        _mockContextFactory.CreateFromPreloaded(Arg.Any<WorkflowExecutionContext>(),
                Arg.Any<Definitions.Workflow>(), Arg.Any<Instance>())
            .Returns(Result<TransitionExecutionContext>.Ok(context2));
        SetupStepsToSucceed();
        var autoCalls = 0;
        _mockSteps.Single(s => s.Order == LifecycleOrder.Auto)
            .ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (++autoCalls == 1)
                    call.ArgAt<TransitionExecutionContext>(0).Directives.RequestNextTransition(
                        new NextTransitionRequest("auto-transition", "auto"));
                return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
            });

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        // The inline hop's flush says it continues inline: a history: none stage keeps its buffer there.
        await _hopCommitter.Received(1).CommitAsync(
            context1.Instance, context1.Workflow, true, Arg.Any<CancellationToken>());
        await _hopCommitter.Received(1).CommitAtRestAsync(context1.Instance, Arg.Any<Definitions.Workflow>(), Arg.Any<BusyRelease?>(), Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>());
        Received.InOrder(() =>
        {
            _hopCommitter.CommitAsync(context1.Instance, Arg.Any<Definitions.Workflow>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
            _mockContextFactory.CreateFromPreloaded(
                Arg.Any<WorkflowExecutionContext>(), Arg.Any<Definitions.Workflow>(), context1.Instance);
            _hopCommitter.CommitAtRestAsync(context1.Instance, Arg.Any<Definitions.Workflow>(), Arg.Any<BusyRelease?>(), Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>());
        });
    }

    /// <summary>
    /// Single-commit hop: a hop that fails is DISCARDED — nothing of it is flushed, its deferred events and the work it
    /// queued for after the commit are dropped — and the fault reloads the instance at its last committed state.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenAStepFails_TheHopIsDiscardedBeforeTheFaultReloadsTheInstance()
    {
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        var hopInstance = context.Instance;
        SetupContextFactory(context);
        SetupStepsToSucceed();
        _mockSteps.Single(s => s.Order == LifecycleOrder.OnEntry)
            .ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var hop = call.ArgAt<TransitionExecutionContext>(0);
                hop.Directives.DeferEvent(new BBT.Aether.Events.DomainEventEnvelope(
                    Substitute.For<BBT.Aether.Events.IDistributedEvent>(), new BBT.Aether.Events.EventMetadata(typeof(object), "test.event", 1, "pubsub", "topic", "source")));
                hop.Directives.EnqueuePostCommit(Substitute.For<IPostCommitJob>());
                hop.Directives.RequestNextTransition(new NextTransitionRequest("next", "auto"));
                return Task.FromResult(Result<StepOutcome>.Fail(Error.Failure("step.failed", "boom")));
            });

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        context.Instance.Status.ShouldBe(InstanceStatus.Faulted);
        await _hopCommitter.DidNotReceiveWithAnyArgs().CommitAsync(default!, default!, default, default);
        await _hopCommitter.DidNotReceiveWithAnyArgs().CommitAtRestAsync(default!, default!, default, default!, default);
        context.Directives.HasDeferredEvents.ShouldBeFalse();
        context.Directives.ConsumePostCommitJobs().ShouldBeEmpty();
        context.Directives.NextTransition.ShouldBeNull();
        Received.InOrder(() =>
        {
            _hopCommitter.DiscardAsync(hopInstance, Arg.Any<InstanceTransition?>(), Arg.Any<CancellationToken>());
            _mockInstanceRepository.FindWithAllCorrelationsAndDataAsync(context.InstanceId, Arg.Any<CancellationToken>());
        });
    }

    /// <summary>
    /// The failed hop's record is handed to the discard, which gives it to the fault to write unfinished — the shape
    /// retry looks for.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenAStepFails_TheFailedHopsRecordGoesToTheFault()
    {
        var context = CreateTransitionExecutionContext();
        var record = InstanceTransition.Create(
            Guid.NewGuid(), context.InstanceId, context.TransitionKey, "state1", TriggerType.Manual,
            new JsonData("{}"), new JsonData("{}"));
        context.Items[WellKnownItems.InstanceTransition] = record;
        SetupContextFactory(context);
        SetupStepsToSucceed();
        _mockSteps.Single(s => s.Order == LifecycleOrder.OnEntry)
            .ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<StepOutcome>.Fail(Error.Failure("step.failed", "boom"))));

        await _pipeline.RunAsync(CreateWorkflowExecutionContext(context), CancellationToken.None);

        await _hopCommitter.Received(1).CommitFaultAsync(
            Arg.Any<Instance>(), Arg.Is<DiscardedHop>(d => ReferenceEquals(d.Record, record)), Arg.Any<Definitions.Workflow>(),
            Arg.Any<Func<CancellationToken, Task<Instance>>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A flush that throws is a hop failure like a step that throws: the instance is faulted (never left
    /// Busy with nothing written) and the settlement verdict that never committed is dropped.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenTheHopFlushFails_TheInstanceIsFaultedInsteadOfLeftBusy()
    {
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        SetupContextFactory(context);
        SetupStepsToSucceed();
        context.Instance.Busy();
        context.Directives.SetResolvedStatus(InstanceStatus.Active);
        _mockInstanceRepository.TryReleaseBusyAsync(Arg.Any<Instance>(), Arg.Any<CancellationToken>())
            .Returns(true);
        _hopCommitter
            .CommitAtRestAsync(Arg.Any<Instance>(), Arg.Any<Definitions.Workflow>(), Arg.Any<BusyRelease?>(), Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await call.Arg<Func<CancellationToken, Task>>()(CancellationToken.None);
                throw new InvalidOperationException("flush exploded");
            });

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        context.Instance.Status.ShouldBe(InstanceStatus.Faulted);
        context.Directives.Activation.ShouldBeNull();
        await _hopCommitter.Received(1).CommitFaultAsync(
            Arg.Any<Instance>(), Arg.Any<DiscardedHop>(), Arg.Any<Definitions.Workflow>(),
            Arg.Any<Func<CancellationToken, Task<Instance>>>(), Arg.Any<CancellationToken>());
        await _mockStateNotificationScheduler.DidNotReceiveWithAnyArgs().ScheduleAsync(default!, default);
    }

    /// <summary>
    /// A rejected hop (onConflict: reject) leaves the instance as it was: its change set is discarded, not
    /// flushed.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenTheHopIsRejected_NothingIsFlushed()
    {
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        SetupContextFactory(context);
        SetupStepsToSucceed();
        _mockSteps[0].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<StepOutcome>.Fail(
                Error.Conflict(WorkflowErrorCodes.ResourceLockRejected, "Resource is already locked"))));

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        await _hopCommitter.DidNotReceiveWithAnyArgs().CommitAsync(default!, default!, default, default);
        await _hopCommitter.DidNotReceiveWithAnyArgs().CommitAtRestAsync(default!, default!, default, default!, default);
    }

    #endregion

    #region Helper Methods

    private TransitionPipeline CreatePipelineWithContinuationStrategies(
        params IContinuationStrategy[] continuationStrategies)
    {
        var executor = new TransitionExecutor(
            _mockSteps,
            Substitute.For<ILogger<TransitionExecutor>>());
        var continuationDispatcher = new ContinuationDispatcher(continuationStrategies);

        return new TransitionPipeline(
            executor,
            continuationDispatcher,
            _mockBusyMarker,
            _mockContextFactory,
            _mockInstanceRepository,
            _mockInstanceJobRepository,
            _mockUowManager,
            _mockValidationService,
            new PipelineProfileResolver(),
            _mockStateNotificationScheduler,
            _mockAdmissionService,
            _mockStatusLock,
            _fileAdmission,
            _hopCommitter,
            _clock,
            _mockLogger);
    }


    private static State CreateStateWithNotification(string key)
    {
        // Uses JsonSerializerConstants.JsonOptions so the ScriptCodeJsonConverter is applied and the
        // mapping's Code is populated. The state declares a single 'state' notification entry.
        var json = $$"""
        {
            "key": "{{key}}",
            "stateType": "Intermediate",
            "subType": "None",
            "versionStrategy": "Patch",
            "notifications": [
                { "type": "state", "mapping": { "code": "Y29kZQ==", "encoding": "Base64" } }
            ]
        }
        """;

        return System.Text.Json.JsonSerializer.Deserialize<State>(json, JsonSerializerConstants.JsonOptions)!;
    }


    /// <summary>
    /// A rejection must hand the status back. Nothing upstream compensates a failure returned from
    /// inside the chain, and this path deliberately does not fault — so if the chain kept the Busy it
    /// reserved, the caller would get its 409 and the instance would rest Busy with NO owner, which has
    /// no automatic recovery on the sync path. That wedge is the whole reason this test exists.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenResourceLockIsRejected_ShouldHandBackTheBusyReservation()
    {
        var context = CreateTransitionExecutionContext();
        var workflowContext = CreateWorkflowExecutionContext(context);
        SetupContextFactory(context);
        SetupStepsToSucceed();
        _mockSteps[0].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<StepOutcome>.Fail(
                Error.Conflict(WorkflowErrorCodes.ResourceLockRejected, "Resource is already locked"))));

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        await _mockAdmissionService.Received(1).ReserveAsync(
            Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
        await _mockAdmissionService.Received(1).ReleaseReservationAsync(
            Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// updateData never reserves and never settles — it is status-neutral by design. A rejection there
    /// must not release a flip this run never took, which would free an instance somebody else owns.
    /// (A pre-reserved run is the opposite case: the accept flipped Busy ON ITS BEHALF, so it does own
    /// the status and the release above is correct for it.)
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenRejectedWithoutOwningTheStatus_ShouldNotReleaseAReservationItNeverTook()
    {
        var context = CreateTransitionExecutionContext("update-parent-data");
        var workflowContext = CreateWorkflowExecutionContext(context);
        SetupContextFactory(context);
        SetupStepsToSucceed();
        _mockAdmissionService.Classify(Arg.Any<TransitionExecutionContext>())
            .Returns(AdmissionKind.Unconditional);
        _mockSteps[0].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<StepOutcome>.Fail(
                Error.Conflict(WorkflowErrorCodes.ResourceLockRejected, "Resource is already locked"))));

        await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        await _mockAdmissionService.DidNotReceive().ReserveAsync(
            Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
        await _mockAdmissionService.DidNotReceive().ReleaseReservationAsync(
            Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// Reject on a CHAINED hop (hop > 1). The reviewer's question on #1143: "exactly as it was" only
    /// holds for hop 1 — by hop 2 the earlier hop has already moved the instance. It does, and that is
    /// fine: the instance rests at a state it legitimately reached, nothing half-done is left behind,
    /// and the Busy this run reserved is still handed back. What a caller must NOT assume is that a
    /// retry of the same request resumes from where it started.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenRejectedOnAChainedHop_StillHandsBackTheReservationAndDoesNotFault()
    {
        var first = CreateTransitionExecutionContext();
        var chained = CreateTransitionExecutionContext("auto-transition");
        var workflowContext = CreateWorkflowExecutionContext(first);

        _mockContextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<TransitionExecutionContext>.Ok(first)));
        _mockContextFactory.CreateFromPreloaded(Arg.Any<WorkflowExecutionContext>(),
                Arg.Any<Definitions.Workflow>(), Arg.Any<Instance>())
            .Returns(_ => Result<TransitionExecutionContext>.Ok(chained));

        // Hop 1 runs clean and hands over to an auto transition; hop 2 loses the lock race.
        SetupStepsToSucceed();
        var hop = 0;
        foreach (var step in _mockSteps)
        {
            if (step.Order == LifecycleOrder.Auto)
            {
                step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                    .Returns(callInfo =>
                    {
                        if (++hop == 1)
                        {
                            callInfo.ArgAt<TransitionExecutionContext>(0).Directives.RequestNextTransition(
                                new NextTransitionRequest("auto-transition", "auto"));
                            return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.SkipTo(LifecycleOrder.Finalize)));
                        }
                        return Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue()));
                    });
            }
        }
        _mockSteps[0].ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => ReferenceEquals(callInfo.ArgAt<TransitionExecutionContext>(0), chained)
                ? Task.FromResult(Result<StepOutcome>.Fail(
                    Error.Conflict(WorkflowErrorCodes.ResourceLockRejected, "Resource is already locked")))
                : Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue())));

        var result = await _pipeline.RunAsync(workflowContext, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.ResourceLockRejected);
        // Not faulted, and the reservation is handed back even though the rejection landed mid-chain.
        await _mockInstanceRepository.DidNotReceive().UpdateAsync(
            Arg.Is<Instance>(x => x.Status.Equals(InstanceStatus.Faulted)),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await _mockAdmissionService.Received(1).ReleaseReservationAsync(
            Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    private ITransitionStep CreateMockStep(int order)
    {
        var mockStep = Substitute.For<ITransitionStep>();
        mockStep.Order.Returns(order);
        return mockStep;
    }

    private static ITransitionLockScope CreateAcquiredLockScope()
    {
        var scope = Substitute.For<ITransitionLockScope>();
        scope.IsAcquired.Returns(true);
        scope.LockKey.Returns("test-lock-key");
        scope.ExtendAsync(Arg.Any<CancellationToken>()).Returns(true);
        return scope;
    }

    private static ITransitionLockScope CreateNotAcquiredLockScope()
    {
        var scope = Substitute.For<ITransitionLockScope>();
        scope.IsAcquired.Returns(false);
        scope.LockKey.Returns("test-lock-key");
        return scope;
    }

    private void SetupContextFactory(TransitionExecutionContext context)
    {
        _mockContextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Result<TransitionExecutionContext>.Ok(context)));
    }

    private void SetupStepsToSucceed()
    {
        foreach (var step in _mockSteps)
        {
            step.ExecuteAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(Result<StepOutcome>.Ok(StepOutcome.Continue())));
        }
    }

    private WorkflowExecutionContext CreateWorkflowExecutionContext(TransitionExecutionContext context)
    {
        return new WorkflowExecutionContext
        {
            Domain = context.Domain,
            InstanceId = context.InstanceId.ToString(),
            WorkflowKey = context.WorkflowKey,
            WorkflowVersion = context.Workflow.Version,
            TransitionKey = context.TransitionKey,
            TriggerType = TriggerType.Manual,
            Mode = ExecMode.Sync,
            Actor = ExecutionActor.User,
            CorrelationId = context.CorrelationId,
            RequestedAt = DateTimeOffset.UtcNow
        };
    }

    private TransitionExecutionContext CreateTransitionExecutionContext(
        string transitionKey = "test-transition", Dictionary<string, string?>? headers = null)
    {
        var instanceId = Guid.NewGuid();
        var workflowKey = "test-workflow";
        var domain = "test-domain";

        var workflow = CreateMockWorkflow(workflowKey, domain);
        var instance = Instance.Create(instanceId, workflowKey, "1.0.0");
        var state = workflow.GetState("state1").Value!;
        var transition = Transition.Create(transitionKey, null, "state1", TriggerType.Manual, "Patch");

        return new TransitionExecutionContext
        {
            InstanceId = instanceId,
            Domain = domain,
            WorkflowKey = workflowKey,
            TransitionKey = transitionKey,
            Trigger = TriggerType.Manual,
            Actor = ExecutionActor.User,
            CorrelationId = Guid.NewGuid().ToString("N"),
            ExecutionChainId = Guid.NewGuid().ToString("N"),
            RequestedAt = DateTimeOffset.UtcNow,
            Workflow = workflow,
            Current = state,
            Transition = transition,
            Instance = instance,
            Data = null,
            Headers = headers ?? new Dictionary<string, string?>(),
            TraceId = Guid.NewGuid().ToString("N"),
            SpanId = Guid.NewGuid().ToString("N")[..16]
        };
    }

    /// <summary>
    /// Builds a context whose instance is already in state1 and whose transition targets $self.
    /// <para>
    /// The default key is the reserved updateData alias ON PURPOSE: the self variant is composed for
    /// updateData alone, so a plain key here would silently resolve the base profile and any test
    /// asserting "the lifecycle was skipped" would pass while proving nothing.
    /// </para>
    /// </summary>
    private TransitionExecutionContext CreateSelfTargetExecutionContext(
        string transitionKey = WellKnownTransitionKeys.UpdateData,
        string? target = null)
    {
        var instanceId = Guid.NewGuid();
        var workflowKey = "test-workflow";
        var domain = "test-domain";

        var workflow = CreateMockWorkflow(workflowKey, domain);
        var instance = Instance.Create(instanceId, workflowKey, "1.0.0");
        var state = workflow.GetState("state1").Value!;
        instance.ChangeState(state);

        return new TransitionExecutionContext
        {
            InstanceId = instanceId,
            Domain = domain,
            WorkflowKey = workflowKey,
            TransitionKey = transitionKey,
            Trigger = TriggerType.Manual,
            Actor = ExecutionActor.User,
            CorrelationId = Guid.NewGuid().ToString("N"),
            ExecutionChainId = Guid.NewGuid().ToString("N"),
            RequestedAt = DateTimeOffset.UtcNow,
            Workflow = workflow,
            Current = state,
            Transition = Transition.Create(
                transitionKey,
                "state1",
                target ?? WellKnownStateKeys.Self,
                TriggerType.Manual,
                "Patch"),
            Instance = instance,
            Data = null,
            TraceId = Guid.NewGuid().ToString("N"),
            SpanId = Guid.NewGuid().ToString("N")[..16]
        };
    }

    /// <summary>
    /// Reproduces the start path: the instance has already been stamped into the initial state by
    /// InstanceCommandAppService, and the start transition targets that same state by its literal
    /// key. Mirrors the fixture workflow's startTransition (key "start", target "state1").
    /// </summary>
    private TransitionExecutionContext CreateStartTransitionExecutionContext()
    {
        var instanceId = Guid.NewGuid();
        var workflowKey = "test-workflow";
        var domain = "test-domain";

        var workflow = CreateMockWorkflow(workflowKey, domain);
        var instance = Instance.Create(instanceId, workflowKey, "1.0.0");
        var initialState = workflow.GetState("state1").Value!;
        instance.ChangeState(initialState);

        return new TransitionExecutionContext
        {
            InstanceId = instanceId,
            Domain = domain,
            WorkflowKey = workflowKey,
            TransitionKey = workflow.StartTransition.Key,
            Trigger = TriggerType.Manual,
            Actor = ExecutionActor.User,
            CorrelationId = Guid.NewGuid().ToString("N"),
            ExecutionChainId = Guid.NewGuid().ToString("N"),
            RequestedAt = DateTimeOffset.UtcNow,
            Workflow = workflow,
            Current = initialState,
            Transition = workflow.StartTransition,
            Instance = instance,
            Data = null,
            TraceId = Guid.NewGuid().ToString("N"),
            SpanId = Guid.NewGuid().ToString("N")[..16]
        };
    }

    /// <summary>
    /// A flow with a fan-in gate: <c>loop</c> (automatic <c>to-gate</c>), <c>gate</c> (automatic <c>go</c> → done),
    /// <c>done</c> (no automatic transitions). The instance rests in <paramref name="currentState"/>.
    /// </summary>
    private TransitionExecutionContext CreateGateContext(string transitionKey, string currentState)
    {
        var json = """
        {
            "type": "F",
            "labels": [],
            "functions": [],
            "features": [],
            "states": [
                { "key": "loop", "stateType": "Intermediate", "transitions": [
                    { "key": "to-gate", "target": "gate", "triggerType": "Automatic", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [] } ] },
                { "key": "gate", "stateType": "Intermediate", "transitions": [
                    { "key": "go", "target": "done", "triggerType": "Automatic", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [] } ] },
                { "key": "done", "stateType": "Intermediate", "transitions": [] }
            ],
            "sharedTransitions": [],
            "extensions": [],
            "startTransition": {"key": "start", "from": null, "target": "loop", "triggerType": "Manual", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [], "view": null}
        }
        """;
        var options = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };
        var workflow = System.Text.Json.JsonSerializer.Deserialize<Definitions.Workflow>(json, options)!;
        workflow.SetReference(new Reference("gate-flow", "test-domain", "sys-flows", "1.0.0"));

        var instanceId = Guid.NewGuid();
        var instance = Instance.Create(instanceId, "gate-flow", "1.0.0");
        var state = workflow.GetState(currentState).Value!;
        instance.ChangeState(state);

        return new TransitionExecutionContext
        {
            InstanceId = instanceId,
            Domain = "test-domain",
            WorkflowKey = "gate-flow",
            TransitionKey = transitionKey,
            Trigger = TriggerType.Manual,
            Actor = ExecutionActor.User,
            CorrelationId = Guid.NewGuid().ToString("N"),
            ExecutionChainId = Guid.NewGuid().ToString("N"),
            RequestedAt = DateTimeOffset.UtcNow,
            Workflow = workflow,
            Current = state,
            Transition = Transition.Create(transitionKey, currentState, WellKnownStateKeys.Self, TriggerType.Manual, "Patch"),
            Instance = instance,
            Data = null,
            Headers = new Dictionary<string, string?>(),
            TraceId = Guid.NewGuid().ToString("N"),
            SpanId = Guid.NewGuid().ToString("N")[..16]
        };
    }

    private Definitions.Workflow CreateMockWorkflow(string key, string domain)
    {
        var json = """
        {
            "type": "F",
            "timeout": null,
            "labels": [],
            "functions": [],
            "features": [],
            "states": [
                {
                    "key": "state1",
                    "type": "P",
                    "transitions": []
                }
            ],
            "sharedTransitions": [],
            "extensions": [],
            "startTransition": {"key": "start", "from": null, "target": "state1", "triggerType": "Manual", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [], "view": null}
        }
        """;

        var options = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };
        var workflow = System.Text.Json.JsonSerializer.Deserialize<Definitions.Workflow>(json, options)!;

        workflow.SetReference(new Reference(key, domain, "sys-flows", "1.0.0"));
        return workflow;
    }

    #endregion
}
