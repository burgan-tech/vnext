using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Events;
using BBT.Aether.MultiSchema;
using BBT.Aether.Results;
using BBT.Aether.Uow;
using BBT.Aether.Users;
using BBT.Workflow.Application.Tests.Telemetry;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.Continuations;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Execution.PostCommit;
using BBT.Workflow.Execution.Services;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using BBT.Workflow.Execution.PostCommit.Relay;
using BBT.Workflow.SubFlow;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Xunit;
using WorkflowDefinition = BBT.Workflow.Definitions.Workflow;

namespace BBT.Workflow.Application.Tests.Execution.Services;

[Collection(TracingDetailLevelCollection.Name)]
public sealed class TransitionRunnerPostCommitTests
{
    [Fact]
    public async Task RunAsync_PostCommitCoordination_IsSpannedAroundTheFreshScope()
    {
        using var spans = new TraceSpanCollector("BBT.Workflow.Pipeline");
        var root = spans.Root;
        var harness = new RunnerHarness(
            new StagePlan(
                "pipeline",
                PostCommitBehavior: PostCommitContinuationBehavior.ContinueParent,
                NextTransition: "fresh-parent-next"),
            new StagePlan("fresh-next-stage"));

        var result = await harness.Runner.RunAsync(harness.CreateInput("first"));

        result.IsSuccess.ShouldBeTrue();
        var span = spans.Spans.Single(a =>
            a.TraceId == root.TraceId && a.DisplayName == "PostCommit.Coordinate");
        span.ParentId.ShouldBe(root.Id);
        span.GetTagItem(TelemetryConstants.TagNames.SpanCategory)
            .ShouldBe(TelemetryConstants.SpanCategories.Business);
        span.GetTagItem(TelemetryConstants.TagNames.TransitionKey).ShouldBe("first");
    }

    [Fact]
    public async Task RunAsync_ContinueParent_OrdersCommitAndPostCommitBeforeFreshStage()
    {
        var harness = new RunnerHarness(
            new StagePlan(
                "pipeline",
                HasDeferredEvent: true,
                PostCommitBehavior: PostCommitContinuationBehavior.ContinueParent,
                NextTransition: "fresh-parent-next"),
            new StagePlan("fresh-next-stage"));

        var result = await harness.Runner.RunAsync(harness.CreateInput("first"));

        result.IsSuccess.ShouldBeTrue();
        harness.BusinessCalls.ShouldBe([
            "pipeline",
            "stage-events",
            "commit",
            "post-commit",
            "fresh-next-stage",
            "commit"
        ]);
        harness.StageScopes.Count.ShouldBe(2);
        harness.StageScopes.Select(scope => scope.Id).Distinct().Count().ShouldBe(2);
        harness.CoreInstances.Distinct().Count().ShouldBe(2);
        harness.UowManagers.Distinct().Count().ShouldBe(2);
        harness.TransitionLockFactories.Distinct().Count().ShouldBe(2);
        harness.TransitionLocksAcquired.ShouldBe(2);
        harness.StageScopes.ShouldAllBe(scope => scope.IsDisposed && scope.UowDisposed);
        foreach (var uowManager in harness.UowManagers)
        {
            uowManager.Received(1).Begin(
                Arg.Is<UnitOfWorkOptions>(options => options.Scope == UnitOfWorkScopeOption.RequiresNew));
        }
        harness.PostCommitObservedDisposedStage.ShouldBeTrue();
        harness.PostCommitObservedReleasedTransitionLock.ShouldBeTrue();
        harness.CurrentUserScopes.Count.ShouldBe(3); // first stage, post-commit, fresh continuation
        harness.CurrentUserScopes.Select(scope => scope.UserId).ShouldBe(["42", "42", "42"]);
    }

    [Fact]
    public async Task RunAsync_WhenCommitFails_NeverRunsPostCommit()
    {
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            HasDeferredEvent: true,
            PostCommitBehavior: PostCommitContinuationBehavior.ContinueParent,
            NextTransition: "must-not-run",
            FailCommit: true));

        var exception = await Should.ThrowAsync<InvalidOperationException>(
            () => harness.Runner.RunAsync(harness.CreateInput("first")));

        exception.Message.ShouldBe("commit failed");
        harness.BusinessCalls.ShouldBe(["pipeline", "stage-events", "commit"]);
        harness.PostCommitExecutions.ShouldBe(0);
        harness.StageScopes.Single().IsDisposed.ShouldBeTrue();
        harness.StageScopes.Single().UowDisposed.ShouldBeTrue();
    }

    [Fact]
    public async Task RunAsync_HandoffToChild_AwaitsJobAndReturnsFreshAuthoritativeSettlementWithoutStaleContinuation()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var authoritative = new TransitionOutput
        {
            Id = Guid.NewGuid(),
            Status = InstanceStatus.Completed
        };
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild,
            NextTransition: "stale-parent-next"))
        {
            PostCommitGate = gate
        };
        harness.ParentMutationService.SettleAsync(
                Arg.Any<PostCommitParentSnapshot>(),
                Arg.Any<ContinuationSet>(),
                Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Ok(authoritative));

        var runTask = harness.Runner.RunAsync(harness.CreateInput("first"));
        await harness.PostCommitStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        runTask.IsCompleted.ShouldBeFalse();
        harness.CoreInstances.Count.ShouldBe(1);

        gate.SetResult();
        var result = await runTask;

        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBeSameAs(authoritative);
        harness.CoreInstances.Count.ShouldBe(1);
        harness.CoreTransitionKeys.ShouldNotContain("stale-parent-next");
        await harness.ParentMutationService.Received(1).SettleAsync(
            Arg.Is<PostCommitParentSnapshot>(snapshot => snapshot.InstanceId == harness.InstanceId),
            Arg.Is<ContinuationSet>(continuations => continuations.Next!.TransitionKey == "stale-parent-next"),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("A")]
    [InlineData("B")]
    public async Task RunAsync_IdentityOnlyForwardRelayToARunningChild_SkipsTheSettlementAndAnswersBusy(string childStatus)
    {
        // An intermediate level of a nested forward chain. Its child is still running, so its
        // blocking correlation is open and TransitionSettlement could not change anything: the
        // lock, reload and commit the settle would pay are pure cost on every level.
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild,
            PostCommitJob: PostCommitJobKind.ForwardToSubflow))
        {
            ForwardedChildStatus = InstanceStatus.FromCode(childStatus)
        };
        var input = harness.CreateInput("leaf-ping");
        input.IdentityOnlyResponse = true;

        var result = await harness.Runner.RunAsync(input);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.Id.ShouldBe(harness.InstanceId);
        result.Value.Status.ShouldBe(InstanceStatus.Busy);
        await harness.ParentMutationService.DidNotReceiveWithAnyArgs().SettleAsync(default!, default!, default);
    }

    [Theory]
    [InlineData("C")]
    [InlineData("F")]
    [InlineData("P")]
    public async Task RunAsync_IdentityOnlyForwardRelayToATerminalChild_StillSettlesFromAFreshReload(string childStatus)
    {
        // A terminal child resumed or faulted this parent in another scope; only a reload can say
        // where that left it.
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild,
            PostCommitJob: PostCommitJobKind.ForwardToSubflow))
        {
            ForwardedChildStatus = InstanceStatus.FromCode(childStatus)
        };
        harness.ParentMutationService.SettleAsync(default!, default!, default)
            .ReturnsForAnyArgs(Result<TransitionOutput>.Ok(new TransitionOutput { Status = InstanceStatus.Active }));
        var input = harness.CreateInput("leaf-finish");
        input.IdentityOnlyResponse = true;

        var result = await harness.Runner.RunAsync(input);

        result.Value!.Status.ShouldBe(InstanceStatus.Active);
        await harness.ParentMutationService.ReceivedWithAnyArgs(1).SettleAsync(default!, default!, default);
    }

    [Fact]
    public async Task RunAsync_ClientFacingForwardToARunningChild_StillSettles()
    {
        // The client's own request projects the settled aggregate into its response.
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild,
            PostCommitJob: PostCommitJobKind.ForwardToSubflow))
        {
            ForwardedChildStatus = InstanceStatus.Active
        };
        harness.ParentMutationService.SettleAsync(default!, default!, default)
            .ReturnsForAnyArgs(Result<TransitionOutput>.Ok(new TransitionOutput { Status = InstanceStatus.Busy }));

        await harness.Runner.RunAsync(harness.CreateInput("leaf-ping"));

        await harness.ParentMutationService.ReceivedWithAnyArgs(1).SettleAsync(default!, default!, default);
    }

    [Fact]
    public async Task RunAsync_IdentityOnlyStartSubflowHop_SkipsTheSettlementAndAnswersBusy()
    {
        // An intermediate level of a nested SubFlow start chain. The hop that entered the SubFlow
        // state was marked terminal, so no status was deferred: whether the child is still running
        // (correlation open) or completed inline and resumed this parent in its own scope, the
        // settle could flip nothing, publish nothing and commit nothing. The caller is the
        // SubflowStarter of the level above, which reads only the resolved version.
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild,
            PostCommitJob: PostCommitJobKind.StartSubflow));
        var input = harness.CreateInput("auto-to-subflow");
        input.IdentityOnlyResponse = true;

        var result = await harness.Runner.RunAsync(input);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.Id.ShouldBe(harness.InstanceId);
        result.Value.Status.ShouldBe(InstanceStatus.Busy);
        await harness.ParentMutationService.DidNotReceiveWithAnyArgs().SettleAsync(default!, default!, default);
    }

    [Fact]
    public async Task RunAsync_IdentityOnlyHandoffWithANonSubflowJob_StillSettles()
    {
        // The short-circuit is keyed on the job list being nothing but StartSubflowJob; any other
        // post-commit job keeps the authoritative settlement.
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild,
            PostCommitJob: PostCommitJobKind.Test));
        harness.ParentMutationService.SettleAsync(default!, default!, default)
            .ReturnsForAnyArgs(Result<TransitionOutput>.Ok(new TransitionOutput { Status = InstanceStatus.Busy }));
        var input = harness.CreateInput("auto-to-subflow");
        input.IdentityOnlyResponse = true;

        await harness.Runner.RunAsync(input);

        await harness.ParentMutationService.ReceivedWithAnyArgs(1).SettleAsync(default!, default!, default);
    }

    [Fact]
    public async Task RunAsync_ClientFacingStartSubflowHop_StillSettlesFromAFreshReload()
    {
        // The client's own request projects the settled aggregate (latest data included) into its
        // response, and only the authoritative reload can say where an inline child left it.
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild,
            PostCommitJob: PostCommitJobKind.StartSubflow));
        harness.ParentMutationService.SettleAsync(default!, default!, default)
            .ReturnsForAnyArgs(Result<TransitionOutput>.Ok(new TransitionOutput { Status = InstanceStatus.Active }));

        var result = await harness.Runner.RunAsync(harness.CreateInput("auto-to-subflow"));

        result.Value!.Status.ShouldBe(InstanceStatus.Active);
        await harness.ParentMutationService.ReceivedWithAnyArgs(1).SettleAsync(default!, default!, default);
    }

    // ── client settle skip (council 2026-11-29, item 4) ───────────────────────────────────────────

    [Theory]
    [InlineData(PostCommitJobKind.StartSubflow)]
    [InlineData(PostCommitJobKind.ForwardToSubflow)]
    public async Task RunAsync_SubflowHandoff_ClientThatRereads_SkipsTheSettlementAndDefersTheStatus(PostCommitJobKind job)
    {
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild,
            PostCommitJob: job));
        var input = harness.CreateInput("auto-to-subflow");
        input.ResponseRereadsInstance = true;

        var result = await harness.Runner.RunAsync(input);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.Id.ShouldBe(harness.InstanceId);
        result.Value.StatusFromResponseRead.ShouldBeTrue();
        await harness.ParentMutationService.DidNotReceiveWithAnyArgs().SettleAsync(default!, default!, default);
    }

    [Fact]
    public async Task RunAsync_SubflowHandoff_CallerThatDoesNotReread_StillSettles()
    {
        // Jobs and inline continuations run Sync too and read the output's status themselves: only a caller
        // that re-reads the instance for its response may defer the status.
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild,
            PostCommitJob: PostCommitJobKind.StartSubflow));
        harness.ParentMutationService.SettleAsync(default!, default!, default)
            .ReturnsForAnyArgs(Result<TransitionOutput>.Ok(new TransitionOutput { Status = InstanceStatus.Busy }));

        var result = await harness.Runner.RunAsync(harness.CreateInput("auto-to-subflow"));

        result.Value!.StatusFromResponseRead.ShouldBeFalse();
        await harness.ParentMutationService.ReceivedWithAnyArgs(1).SettleAsync(default!, default!, default);
    }

    [Fact]
    public async Task RunAsync_NonSubflowJob_ClientThatRereads_StillSettles()
    {
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild,
            PostCommitJob: PostCommitJobKind.Test));
        harness.ParentMutationService.SettleAsync(default!, default!, default)
            .ReturnsForAnyArgs(Result<TransitionOutput>.Ok(new TransitionOutput { Status = InstanceStatus.Busy }));
        var input = harness.CreateInput("auto-to-subflow");
        input.ResponseRereadsInstance = true;

        var result = await harness.Runner.RunAsync(input);

        result.Value!.StatusFromResponseRead.ShouldBeFalse();
        await harness.ParentMutationService.ReceivedWithAnyArgs(1).SettleAsync(default!, default!, default);
    }

    [Fact]
    public async Task RunAsync_PostCommitFaultRequest_UsesFreshFaultMutationAndReturnsItsAuthoritativeOutput()
    {
        var authoritative = new TransitionOutput
        {
            Id = Guid.NewGuid(),
            Status = InstanceStatus.Faulted
        };
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild))
        {
            PostCommitResult = PostCommitResult.Fail(
                Error.Failure("PostCommit:Failed", "remote child failed", detail: "stack"),
                new PostCommitFaultRequest("PostCommit:Failed", "remote child failed", "stack"))
        };
        harness.ParentMutationService.FaultAsync(
                Arg.Any<PostCommitParentSnapshot>(),
                Arg.Any<PostCommitFaultRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Ok(authoritative));

        var result = await harness.Runner.RunAsync(harness.CreateInput("first"));

        result.IsSuccess.ShouldBeTrue();
        result.Value.ShouldBeSameAs(authoritative);
        await harness.ParentMutationService.Received(1).FaultAsync(
            Arg.Any<PostCommitParentSnapshot>(),
            Arg.Is<PostCommitFaultRequest>(request => request.ErrorCode == "PostCommit:Failed"),
            Arg.Any<CancellationToken>());
        await harness.ParentMutationService.DidNotReceiveWithAnyArgs()
            .SettleAsync(default!, default!, default);
    }

    [Fact]
    public async Task RunAsync_HandoffToChild_WrapsParentSettlementInPostCommitSettleSpan()
    {
        using var spans = new TraceSpanCollector("BBT.Workflow.Pipeline");
        var root = spans.Root;
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild));
        Activity? observedDuringSettle = null;
        harness.ParentMutationService.SettleAsync(
                Arg.Any<PostCommitParentSnapshot>(),
                Arg.Any<ContinuationSet>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                observedDuringSettle = Activity.Current;
                return Result<TransitionOutput>.Ok(new TransitionOutput { Id = harness.InstanceId });
            });

        var result = await harness.Runner.RunAsync(harness.CreateInput("first"));

        result.IsSuccess.ShouldBeTrue();
        var settle = spans.Spans.Single(a =>
            a.TraceId == root.TraceId && a.DisplayName == "PostCommit.Settle");
        settle.ParentId.ShouldBe(root.Id);
        settle.GetTagItem(TelemetryConstants.TagNames.SpanCategory)
            .ShouldBe(TelemetryConstants.SpanCategories.Business);
        settle.GetTagItem(TelemetryConstants.TagNames.TransitionKey).ShouldBe("first");
        settle.GetTagItem(TelemetryConstants.TagNames.InstanceId).ShouldBe(harness.InstanceId.ToString());
        settle.Status.ShouldBe(ActivityStatusCode.Unset);
        // The mutation itself (lock, fresh reload, Transition.Settle, commit) runs INSIDE the span.
        observedDuringSettle.ShouldNotBeNull();
        observedDuringSettle!.Id.ShouldBe(settle.Id);
        // Settlement follows coordination; both are siblings under the transaction.
        var coordinate = spans.Spans.Single(a =>
            a.TraceId == root.TraceId && a.DisplayName == "PostCommit.Coordinate");
        settle.StartTimeUtc.ShouldBeGreaterThanOrEqualTo(coordinate.StartTimeUtc + coordinate.Duration);
        spans.Spans.ShouldNotContain(a => a.DisplayName == "PostCommit.Fault");
    }

    [Fact]
    public async Task RunAsync_PostCommitFaultRequest_WrapsParentFaultInPostCommitFaultSpan()
    {
        using var spans = new TraceSpanCollector("BBT.Workflow.Pipeline");
        var root = spans.Root;
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild))
        {
            PostCommitResult = PostCommitResult.Fail(
                Error.Failure("PostCommit:Failed", "remote child failed", detail: "stack"),
                new PostCommitFaultRequest("PostCommit:Failed", "remote child failed", "stack"))
        };
        Activity? observedDuringFault = null;
        harness.ParentMutationService.FaultAsync(
                Arg.Any<PostCommitParentSnapshot>(),
                Arg.Any<PostCommitFaultRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                observedDuringFault = Activity.Current;
                return Result<TransitionOutput>.Ok(new TransitionOutput { Id = harness.InstanceId });
            });

        var result = await harness.Runner.RunAsync(harness.CreateInput("first"));

        result.IsSuccess.ShouldBeTrue();
        var fault = spans.Spans.Single(a =>
            a.TraceId == root.TraceId && a.DisplayName == "PostCommit.Fault");
        fault.ParentId.ShouldBe(root.Id);
        fault.GetTagItem(TelemetryConstants.TagNames.SpanCategory)
            .ShouldBe(TelemetryConstants.SpanCategories.Business);
        fault.GetTagItem(TelemetryConstants.TagNames.TransitionKey).ShouldBe("first");
        fault.GetTagItem(TelemetryConstants.TagNames.InstanceId).ShouldBe(harness.InstanceId.ToString());
        // The fault mutation itself succeeded, so the span is not an error even though the
        // post-commit job that triggered it failed.
        fault.Status.ShouldBe(ActivityStatusCode.Unset);
        observedDuringFault.ShouldNotBeNull();
        observedDuringFault!.Id.ShouldBe(fault.Id);
        spans.Spans.ShouldNotContain(a => a.DisplayName == "PostCommit.Settle");
    }

    [Fact]
    public async Task RunAsync_ParentMutationFailure_MarksPostCommitSettleSpanAsError()
    {
        using var spans = new TraceSpanCollector("BBT.Workflow.Pipeline");
        var root = spans.Root;
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild));
        var lockConflict = WorkflowErrors.InstanceLockConflict(harness.InstanceId);
        harness.ParentMutationService.SettleAsync(
                Arg.Any<PostCommitParentSnapshot>(),
                Arg.Any<ContinuationSet>(),
                Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Fail(lockConflict));

        var result = await harness.Runner.RunAsync(harness.CreateInput("first"));

        result.IsSuccess.ShouldBeFalse();
        result.Error.ShouldBe(lockConflict);
        var settle = spans.Spans.Single(a =>
            a.TraceId == root.TraceId && a.DisplayName == "PostCommit.Settle");
        settle.Status.ShouldBe(ActivityStatusCode.Error);
        settle.StatusDescription.ShouldBe(lockConflict.Message);
    }

    [Fact]
    public async Task RunAsync_PostCommitScopes_ReuseTheCommittedDefinitionInsteadOfReloadingTheFlow()
    {
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild));
        harness.ParentMutationService.SettleAsync(
                Arg.Any<PostCommitParentSnapshot>(),
                Arg.Any<ContinuationSet>(),
                Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Ok(new TransitionOutput { Id = harness.InstanceId }));

        var result = await harness.Runner.RunAsync(harness.CreateInput("first"));

        result.IsSuccess.ShouldBeTrue();
        // Exactly one resolution: the first stage's scope (the input carries no definition). The
        // coordination scope has the committed context's definition and the settlement scope has
        // the snapshot's — neither may hit the component cache again.
        await harness.CacheStore.Received(1).GetFlowAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_PostCommitErrorWithoutFaultRequest_ReturnsOriginalErrorWithoutParentMutation()
    {
        var error = Error.Validation("PostCommit:Rejected", "child rejected the request");
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild))
        {
            PostCommitResult = PostCommitResult.Fail(error)
        };

        var result = await harness.Runner.RunAsync(harness.CreateInput("first"));

        result.IsSuccess.ShouldBeFalse();
        result.Error.ShouldBe(error);
        await harness.ParentMutationService.DidNotReceiveWithAnyArgs()
            .SettleAsync(default!, default!, default);
        await harness.ParentMutationService.DidNotReceiveWithAnyArgs()
            .FaultAsync(default!, default!, default);
    }

    [Fact]
    public async Task RunAsync_PostCommitErrorWithoutFaultRequest_ReleasesTheChainReserveAnOlderAcceptLeftBehind()
    {
        // E31, kept for the rollout (deprecation subflow-chain-reserve-claim). This runtime's accepts
        // no longer reserve the chain, but a parent job an OLDER runtime's accept enqueued still
        // carries SubflowChainReserved: that accept marked the whole subflow chain Busy down to the
        // leaf, the post-commit forward then failed with a client error, and the failure policy
        // declined to fault. That path runs neither Settle nor Fault, so without this release every
        // level stays Busy forever — Busy has no recovery API, retry requires Faulted.
        var error = Error.Conflict("Instance:100031", "leaf instance is busy");
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild,
            SubflowChainReserved: true))
        {
            PostCommitResult = PostCommitResult.Fail(error)
        };

        var result = await harness.Runner.RunAsync(harness.CreateInput("first"));

        // The caller still sees the real error; only the reservation is undone.
        result.IsSuccess.ShouldBeFalse();
        result.Error.ShouldBe(error);
        await harness.AdmissionService.Received(1).ReleaseSubflowChainAsync(
            harness.InstanceId,
            $"vnext:test-domain:test-workflow:{harness.InstanceId}",
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_PostCommitErrorWithoutChainReserve_DoesNotRelease()
    {
        // Every forward this runtime's accept admits: no chain reserve was taken, so the E31 branch
        // is a no-op. Releasing a reservation this accept never took would settle an instance that
        // is legitimately Busy for some other reason.
        var error = Error.Validation("PostCommit:Rejected", "child rejected the request");
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild))
        {
            PostCommitResult = PostCommitResult.Fail(error)
        };

        var result = await harness.Runner.RunAsync(harness.CreateInput("first"));

        result.Error.ShouldBe(error);
        await harness.AdmissionService.DidNotReceiveWithAnyArgs()
            .ReleaseSubflowChainAsync(default, default!, default);
    }

    [Fact]
    public async Task RunAsync_WhenStartSubflowCoordinationFails_ShouldFaultTheParent()
    {
        // A failed subflow START left the parent past ChangeState with a Busy nobody owns.
        // Faulting makes it visible and retryable; releasing would advertise a healthy instance
        // that never started its child.
        var harness = new RunnerHarness(new StagePlan(
            "stage-0",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild,
            PostCommitJob: PostCommitJobKind.StartSubflow))
        {
            PostCommitResult = PostCommitResult.Fail(Error.NotFound("Instance:100404", "sub flow not found"))
        };

        var result = await harness.Runner.RunAsync(harness.CreateInput("go"));

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe("Instance:100404", "the original error must surface unchanged");
        await harness.ParentMutationService.Received(1).FaultAsync(
            Arg.Any<PostCommitParentSnapshot>(), Arg.Any<PostCommitFaultRequest>(), Arg.Any<CancellationToken>());
        await harness.AdmissionService.DidNotReceive().ReleaseSubflowChainAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// vnext#1256: the start compensation names the correlation of the failed start, so the fault
    /// can step aside when the child it created has already faulted and settled this parent itself.
    /// </summary>
    [Fact]
    public async Task RunAsync_WhenStartSubflowCoordinationFails_TheFaultNamesTheStartedCorrelation()
    {
        var harness = new RunnerHarness(new StagePlan(
            "stage-0",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild,
            PostCommitJob: PostCommitJobKind.StartSubflow))
        {
            PostCommitResult = PostCommitResult.Fail(
                Error.Conflict(WorkflowErrorCodes.ResourceLockConflict, "child start refused"))
        };

        await harness.Runner.RunAsync(harness.CreateInput("go"));

        await harness.ParentMutationService.Received(1).FaultAsync(
            Arg.Any<PostCommitParentSnapshot>(),
            Arg.Is<PostCommitFaultRequest>(r => r.StartedSubflowCorrelationId == harness.StartSubflowCorrelationId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_PolicyFaultRequestAfterAStartSubflowJob_NamesTheStartedCorrelation()
    {
        var harness = new RunnerHarness(new StagePlan(
            "stage-0",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild,
            PostCommitJob: PostCommitJobKind.StartSubflow))
        {
            PostCommitResult = PostCommitResult.Fail(
                Error.Failure("PostCommit:Failed", "remote child timed out"),
                new PostCommitFaultRequest("PostCommit:Failed", "remote child timed out"))
        };
        harness.ParentMutationService.FaultAsync(
                Arg.Any<PostCommitParentSnapshot>(), Arg.Any<PostCommitFaultRequest>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Ok(new TransitionOutput { Status = InstanceStatus.Faulted }));

        await harness.Runner.RunAsync(harness.CreateInput("go"));

        await harness.ParentMutationService.Received(1).FaultAsync(
            Arg.Any<PostCommitParentSnapshot>(),
            Arg.Is<PostCommitFaultRequest>(r =>
                r.ErrorCode == "PostCommit:Failed" && r.StartedSubflowCorrelationId == harness.StartSubflowCorrelationId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_WhenASubProcessStartCoordinationFails_TheFaultNamesNoCorrelation()
    {
        // A SubProcess start (ContinueParent) runs the parent's inline continuation after a successful
        // start; a failure there is not the child's, so the fault must not step aside for it.
        var harness = new RunnerHarness(new StagePlan(
            "stage-0",
            PostCommitBehavior: PostCommitContinuationBehavior.ContinueParent,
            PostCommitJob: PostCommitJobKind.StartSubflow))
        {
            PostCommitResult = PostCommitResult.Fail(
                Error.Failure("PostCommit:Failed", "continuation failed"),
                new PostCommitFaultRequest("PostCommit:Failed", "continuation failed"))
        };
        harness.ParentMutationService.FaultAsync(
                Arg.Any<PostCommitParentSnapshot>(), Arg.Any<PostCommitFaultRequest>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Ok(new TransitionOutput { Status = InstanceStatus.Faulted }));

        await harness.Runner.RunAsync(harness.CreateInput("go"));

        await harness.ParentMutationService.Received(1).FaultAsync(
            Arg.Any<PostCommitParentSnapshot>(),
            Arg.Is<PostCommitFaultRequest>(r => r.StartedSubflowCorrelationId == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_PolicyFaultRequestWithoutAStartSubflowJob_NamesNoCorrelation()
    {
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild))
        {
            PostCommitResult = PostCommitResult.Fail(
                Error.Failure("PostCommit:Failed", "failed"),
                new PostCommitFaultRequest("PostCommit:Failed", "failed"))
        };
        harness.ParentMutationService.FaultAsync(
                Arg.Any<PostCommitParentSnapshot>(), Arg.Any<PostCommitFaultRequest>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Ok(new TransitionOutput { Status = InstanceStatus.Faulted }));

        await harness.Runner.RunAsync(harness.CreateInput("first"));

        await harness.ParentMutationService.Received(1).FaultAsync(
            Arg.Any<PostCommitParentSnapshot>(),
            Arg.Is<PostCommitFaultRequest>(r => r.StartedSubflowCorrelationId == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_WhenStartSubflowCoordinationFailsAfterTokenCancelled_StillFaultsParent()
    {
        // A client disconnect cancels the caller's token while the post-commit work runs. The
        // compensation exists because of that, so it must run on a live bounded token.
        using var cts = new CancellationTokenSource();
        var harness = new RunnerHarness(new StagePlan(
            "stage-0",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild,
            PostCommitJob: PostCommitJobKind.StartSubflow))
        {
            PostCommitResult = PostCommitResult.Fail(Error.NotFound("Instance:100404", "sub flow not found")),
            OnPostCommit = cts.Cancel
        };

        var result = await harness.Runner.RunAsync(harness.CreateInput("go"), cts.Token);

        result.Error.Code.ShouldBe("Instance:100404");
        await harness.ParentMutationService.Received(1).FaultAsync(
            Arg.Any<PostCommitParentSnapshot>(), Arg.Any<PostCommitFaultRequest>(),
            Arg.Is<CancellationToken>(t => !t.IsCancellationRequested));
    }

    [Fact]
    public async Task RunAsync_WhenStartSubflowCoordinationFails_AndContextDoesNotOwnStatus_CompensatesNothing()
    {
        // Defensive guard, not a reachable production path. A lost CAS on the start hop
        // (OwnsStatus == false) can never coincide with a queued StartSubflowJob: StartSubflowJob
        // is enqueued only by HandleSubFlowStep at order 70, and OwnsStatus is false only for
        // AdmissionKind.Unconditional (updateData — HandleSubFlowStep short-circuits to
        // ContinueNoWork for it before it can enqueue anything) and for the IsSubflowForward
        // branch in TransitionPipeline.RunAsync's Normal case (either ForwardToActiveSubflowStep
        // skips straight to Finalize before order 70, or, for a parent shared transition, the
        // SharedTransitionTargetSelfWhenInSubFlowSpecification validator forces the target to
        // $self and HandleSubFlowStep's HasActiveCorrelationForSameState idempotent check then
        // takes the early no-new-job return). No integration test can exercise this branch because
        // no reachable admission/pipeline combination produces it; this unit test pins the guard's
        // behaviour directly instead, so it is not deleted as dead code and nobody re-attempts to
        // reproduce it end to end.
        var harness = new RunnerHarness(new StagePlan(
            "stage-0",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild,
            PostCommitJob: PostCommitJobKind.StartSubflow,
            OwnsStatus: false))
        {
            PostCommitResult = PostCommitResult.Fail(Error.NotFound("Instance:100404", "sub flow not found"))
        };

        var result = await harness.Runner.RunAsync(harness.CreateInput("go"));

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe("Instance:100404", "the original error must surface unchanged");
        await harness.ParentMutationService.DidNotReceiveWithAnyArgs()
            .FaultAsync(default!, default!, default);
        await harness.AdmissionService.DidNotReceive().ReleaseSubflowChainAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunAsync_PostCommitFaultRequest_DoesNotReleaseTheChain()
    {
        // The fault path already cascades downward: Instance.Fault raises
        // ChildSubflowFaultRequestedEvent for every active SubFlow correlation, so the children
        // fault rather than strand. Releasing here would race that cascade back to Active.
        var harness = new RunnerHarness(new StagePlan(
            "pipeline",
            PostCommitBehavior: PostCommitContinuationBehavior.HandoffToChild,
            SubflowChainReserved: true))
        {
            PostCommitResult = PostCommitResult.Fail(
                Error.Failure("PostCommit:Boom", "dependency failed"),
                new PostCommitFaultRequest("PostCommit:Boom", "dependency failed"))
        };
        harness.ParentMutationService
            .FaultAsync(Arg.Any<PostCommitParentSnapshot>(), Arg.Any<PostCommitFaultRequest>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Ok(new TransitionOutput
            {
                Id = harness.InstanceId,
                Status = InstanceStatus.Faulted
            }));

        await harness.Runner.RunAsync(harness.CreateInput("first"));

        await harness.AdmissionService.DidNotReceiveWithAnyArgs()
            .ReleaseSubflowChainAsync(default, default!, default);
    }

    [Fact]
    public async Task RunAsync_AllowsDepthFiftyStageAndRejectsOnlyDepthFiftyOneContinuation()
    {
        var plans = Enumerable.Range(0, 51)
            .Select(depth => new StagePlan(
                $"pipeline-depth-{depth}",
                PostCommitBehavior: PostCommitContinuationBehavior.ContinueParent,
                NextTransition: $"next-depth-{depth + 1}"))
            .ToArray();
        var harness = new RunnerHarness(plans);

        var result = await harness.Runner.RunAsync(harness.CreateInput("first"));

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.TransitionChainDepthExceeded);
        harness.CoreInstances.Count.ShouldBe(51);
        harness.CoreChainDepths.ShouldBe(Enumerable.Range(0, 51));
        harness.CoreTransitionKeys.ShouldNotContain("next-depth-51");
        harness.StageScopes.ShouldAllBe(scope => scope.IsDisposed && scope.UowDisposed);
    }

    private sealed class RunnerHarness
    {
        private const string Domain = "test-domain";
        private const string WorkflowKey = "test-workflow";
        private const string WorkflowVersion = "1.0.0";
        private readonly IReadOnlyList<StagePlan> _plans;
        private readonly WorkflowDefinition _workflow;
        private int _nextStage;
        private int _activeTransitionLocks;

        public RunnerHarness(params StagePlan[] plans)
        {
            _plans = plans;
            _workflow = CreateWorkflow();
            ParentMutationService = Substitute.For<IPostCommitParentMutationService>();
            AdmissionService = Substitute.For<ITransitionAdmissionService>();

            var services = new ServiceCollection();
            ConfigureWorkflowScope(services);
            ConfigureStageServices(services);
            ConfigurePostCommitServices(services);

            var provider = services.BuildServiceProvider();
            Runner = new TransitionRunner(
                provider.GetRequiredService<IServiceScopeFactory>(),
                Substitute.For<ILogger<TransitionRunner>>());
        }

        public Guid InstanceId { get; } = Guid.NewGuid();
        public TransitionRunner Runner { get; }
        public IPostCommitParentMutationService ParentMutationService { get; }
        public ITransitionAdmissionService AdmissionService { get; }
        public IComponentCacheStore CacheStore { get; private set; } = null!;
        public List<string> BusinessCalls { get; } = [];
        public List<StageScopeProbe> StageScopes { get; } = [];
        public List<IWorkflowExecutionCore> CoreInstances { get; } = [];
        public List<IUnitOfWorkManager> UowManagers { get; } = [];
        public List<ITransitionLockScopeFactory> TransitionLockFactories { get; } = [];
        public List<CurrentUserScopeProbe> CurrentUserScopes { get; } = [];
        public List<string> CoreTransitionKeys { get; } = [];
        public List<int> CoreChainDepths { get; } = [];
        public int TransitionLocksAcquired { get; private set; }
        public int PostCommitExecutions { get; private set; }
        public bool PostCommitObservedDisposedStage { get; private set; }
        public bool PostCommitObservedReleasedTransitionLock { get; private set; }
        public TaskCompletionSource PostCommitStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? PostCommitGate { get; init; }

        /// <summary>The correlation id every queued <see cref="StartSubflowJob"/> carries.</summary>
        public Guid StartSubflowCorrelationId { get; } = Guid.NewGuid();
        public PostCommitResult PostCommitResult { get; init; } = PostCommitResult.Ok();

        /// <summary>Runs inside the post-commit executor, before it answers (e.g. to cancel the caller's token).</summary>
        public Action? OnPostCommit { get; init; }

        /// <summary>
        /// When set, the post-commit executor answers like <c>ForwardToSubflowJobHandler</c> after a
        /// successful forward: the child's own status on <see cref="ClientResponse.SubflowStatus"/>.
        /// </summary>
        public InstanceStatus? ForwardedChildStatus { get; init; }

        public WorkflowExecutionContext CreateInput(string transitionKey) => new()
        {
            Domain = Domain,
            WorkflowKey = WorkflowKey,
            WorkflowVersion = WorkflowVersion,
            InstanceId = InstanceId.ToString(),
            TransitionKey = transitionKey,
            Mode = ExecMode.Sync,
            CallerMode = ExecMode.Sync,
            Headers = new Dictionary<string, string?> { ["userId"] = "42" }
        };

        private void ConfigureWorkflowScope(IServiceCollection services)
        {
            var currentSchema = Substitute.For<ICurrentSchema>();
            currentSchema.Change(Arg.Any<string>()).Returns(Substitute.For<IDisposable>());
            var cacheStore = Substitute.For<IComponentCacheStore>();
            cacheStore.GetFlowAsync(
                    Domain,
                    WorkflowKey,
                    Arg.Any<string?>(),
                    Arg.Any<CancellationToken>())
                .Returns(Result<WorkflowDefinition>.Ok(_workflow));

            CacheStore = cacheStore;
            services.AddSingleton(currentSchema);
            services.AddSingleton(cacheStore);
            services.AddSingleton(Substitute.For<IPostCommitRelayDispatcher>());
            services.AddScoped(_ =>
            {
                var probe = new CurrentUserScopeProbe();
                var currentUser = Substitute.For<ICurrentUser>();

                // Both overloads are stubbed. The SDK's ChangeFromHeaders goes through
                // Change(BasicUserInfo) — the positional overload delegates to it — so a probe that
                // only intercepted the positional one would record nothing and report a null user
                // for every scope, which reads as "the user was not propagated" rather than "the
                // test double missed the call".
                currentUser.Change(Arg.Any<BasicUserInfo>())
                    .Returns(call =>
                    {
                        probe.UserId = call.ArgAt<BasicUserInfo>(0).Id;
                        return Substitute.For<IDisposable>();
                    });
                currentUser.Change(
                        Arg.Any<string?>(),
                        Arg.Any<string?>(),
                        Arg.Any<string?>(),
                        Arg.Any<string?>(),
                        Arg.Any<string[]?>(),
                        Arg.Any<string?>(),
                        Arg.Any<string?>(),
                        Arg.Any<string?>(),
                        Arg.Any<string?>())
                    .Returns(call =>
                    {
                        probe.UserId = call.ArgAt<string?>(0);
                        return Substitute.For<IDisposable>();
                    });
                CurrentUserScopes.Add(probe);
                return currentUser;
            });
        }

        private void ConfigureStageServices(IServiceCollection services)
        {
            services.AddScoped(_ =>
            {
                var stage = Interlocked.Increment(ref _nextStage);
                var probe = new StageScopeProbe(stage);
                StageScopes.Add(probe);
                return probe;
            });
            services.AddScoped<ITransitionLockScopeFactory>(sp =>
            {
                var factory = new RecordingTransitionLockScopeFactory(this);
                TransitionLockFactories.Add(factory);
                return factory;
            });
            services.AddScoped<IWorkflowExecutionCore>(sp =>
            {
                var probe = sp.GetRequiredService<StageScopeProbe>();
                var core = new RecordingCore(
                    this,
                    sp.GetRequiredService<ITransitionLockScopeFactory>(),
                    _plans[probe.Id - 1],
                    _workflow);
                CoreInstances.Add(core);
                return core;
            });
            services.AddScoped<IUnitOfWorkManager>(sp =>
            {
                var probe = sp.GetRequiredService<StageScopeProbe>();
                var uow = Substitute.For<IUnitOfWork>();
                uow.CommitAsync(Arg.Any<CancellationToken>()).Returns(_ =>
                {
                    BusinessCalls.Add("commit");
                    if (_plans[probe.Id - 1].FailCommit)
                        throw new InvalidOperationException("commit failed");
                    return Task.CompletedTask;
                });
                uow.DisposeAsync().Returns(_ =>
                {
                    probe.UowDisposed = true;
                    return ValueTask.CompletedTask;
                });

                var manager = Substitute.For<IUnitOfWorkManager>();
                manager.Begin(Arg.Any<UnitOfWorkOptions>()).Returns(uow);
                UowManagers.Add(manager);
                return manager;
            });
            services.AddSingleton(CreateEventBus());
        }

        private void ConfigurePostCommitServices(IServiceCollection services)
        {
            services.AddScoped<IContinuationStrategy, InlineContinuationStrategy>();
            services.AddScoped<ContinuationDispatcher>();
            services.AddScoped<IPostCommitTransitionCoordinator, PostCommitTransitionCoordinator>();
            services.AddSingleton<IPostCommitExecutor>(new RecordingPostCommitExecutor(this));
            services.AddSingleton(ParentMutationService);
            services.AddSingleton(AdmissionService);
        }

        private IDistributedEventBus CreateEventBus()
        {
            var eventBus = Substitute.For<IDistributedEventBus>();
            eventBus.PublishAsync(
                    Arg.Any<IDistributedEvent>(),
                    Arg.Any<EventMetadata>(),
                    Arg.Any<string?>(),
                    Arg.Any<bool>(),
                    Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    BusinessCalls.Add("stage-events");
                    return Task.CompletedTask;
                });
            return eventBus;
        }

        private async Task<PostCommitResult> ExecutePostCommitAsync(
            TransitionExecutionContext source,
            CancellationToken cancellationToken)
        {
            PostCommitExecutions++;
            PostCommitObservedDisposedStage = StageScopes.Last().IsDisposed && StageScopes.Last().UowDisposed;
            PostCommitObservedReleasedTransitionLock =
                Volatile.Read(ref _activeTransitionLocks) == 0;
            PostCommitStarted.TrySetResult();
            if (PostCommitGate is not null)
                await PostCommitGate.Task.WaitAsync(cancellationToken);
            BusinessCalls.Add("post-commit");
            OnPostCommit?.Invoke();
            if (ForwardedChildStatus is { } childStatus)
            {
                source.ClientResponse = new ClientResponse
                {
                    Id = source.InstanceId,
                    Status = childStatus,
                    SubflowStatus = childStatus
                };
            }
            return PostCommitResult;
        }

        private sealed class RecordingPostCommitExecutor(RunnerHarness owner) : IPostCommitExecutor
        {
            public Task<PostCommitResult> ExecuteAsync(
                IReadOnlyList<IPostCommitJob> jobs,
                TransitionExecutionContext context,
                CancellationToken cancellationToken) => owner.ExecutePostCommitAsync(context, cancellationToken);
        }

        private sealed class RecordingCore(
            RunnerHarness owner,
            ITransitionLockScopeFactory lockScopeFactory,
            StagePlan plan,
            WorkflowDefinition workflow) : IWorkflowExecutionCore
        {
            public async Task<Result<TransitionCoreOutput>> ExecuteTransitionCoreAsync(
                WorkflowExecutionContext context,
                CancellationToken cancellationToken = default)
            {
                owner.CoreTransitionKeys.Add(context.TransitionKey);
                owner.CoreChainDepths.Add(context.Execution?.ChainDepth ?? 0);
                context.Headers["x-transition"] = context.TransitionKey;
                owner.BusinessCalls.Add(plan.Label);

                var instance = Instance.Create(owner.InstanceId, WorkflowKey, WorkflowVersion, "instance-key");
                instance.Busy();
                var executionContext = new TransitionExecutionContext
                {
                    Domain = Domain,
                    WorkflowKey = WorkflowKey,
                    InstanceId = owner.InstanceId,
                    TransitionKey = context.TransitionKey,
                    Workflow = workflow,
                    Instance = instance,
                    CallerMode = context.CallerMode,
                    Mode = context.Mode,
                    Headers = context.Headers,
                    CorrelationId = Guid.NewGuid().ToString("N"),
                    ExecutionChainId = Guid.NewGuid().ToString("N"),
                    ChainDepth = context.Execution?.ChainDepth ?? 0,
                    TraceId = Guid.NewGuid().ToString("N"),
                    SubflowChainReserved = plan.SubflowChainReserved,
                    // Defaults to a normal, successful CAS owner — the shape every test but the
                    // dedicated non-owning-guard test in this file exercises. A plan sets this to
                    // false only to pin CompensateFailedCoordinationAsync's defensive
                    // !OwnsStatus guard for the StartSubflow job kind.
                    OwnsStatus = plan.OwnsStatus
                };

                await using (var transitionLock = await lockScopeFactory.AcquireAsync(
                                 executionContext.LockKey,
                                 cancellationToken))
                {
                    transitionLock.IsAcquired.ShouldBeTrue();
                }

                if (plan.PostCommitBehavior is { } behavior)
                {
                    IPostCommitJob job = plan.PostCommitJob switch
                    {
                        // The runner reads the type, and the correlation id it hands to the
                        // start-compensation fault (vnext#1256).
                        PostCommitJobKind.StartSubflow => new StartSubflowJob(
                            owner.StartSubflowCorrelationId, "state", behavior),
                        PostCommitJobKind.ForwardToSubflow => new ForwardToSubflowJob(
                            Guid.NewGuid(),
                            owner.InstanceId,
                            context.TransitionKey,
                            Domain,
                            WorkflowKey,
                            WorkflowVersion,
                            "instance-key",
                            null,
                            null,
                            null,
                            new Dictionary<string, string?>(),
                            new Dictionary<string, string?>()),
                        _ => new TestJob(behavior)
                    };
                    executionContext.Directives.EnqueuePostCommit(job);
                }
                if (plan.NextTransition is { } next)
                    executionContext.Directives.RequestNextTransition(new NextTransitionRequest(next, "automatic"));

                IReadOnlyList<DomainEventEnvelope> events = plan.HasDeferredEvent
                    ? [new DomainEventEnvelope(
                        new TestEvent(),
                        new EventMetadata(typeof(TestEvent), "test.event", 1, "pubsub", "topic", "source"))]
                    : Array.Empty<DomainEventEnvelope>();
                var output = new TransitionOutput
                {
                    Id = owner.InstanceId,
                    Status = InstanceStatus.Busy,
                    PipelineInstance = instance
                };

                return Result<TransitionCoreOutput>.Ok(new TransitionCoreOutput(
                    output,
                    events,
                    executionContext.Directives.ToContinuations(),
                    executionContext));
            }
        }

        private sealed class RecordingTransitionLockScopeFactory(RunnerHarness owner)
            : ITransitionLockScopeFactory
        {
            public Task<ITransitionLockScope> AcquireAsync(
                string lockKey,
                CancellationToken cancellationToken = default)
            {
                owner.TransitionLocksAcquired++;
                Interlocked.Increment(ref owner._activeTransitionLocks);
                return Task.FromResult<ITransitionLockScope>(new RecordingTransitionLockScope(owner, lockKey));
            }

            public Task<ITransitionLockScope> AcquireAsync(
                string lockKey,
                LockAcquireWait wait,
                CancellationToken cancellationToken = default)
                => AcquireAsync(lockKey, cancellationToken);
        }

        private sealed class RecordingTransitionLockScope(RunnerHarness owner, string lockKey)
            : ITransitionLockScope
        {
            private int _disposed;
            public bool IsAcquired => true;
            public string LockKey => lockKey;
            public Task<bool> ExtendAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);

            public ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    Interlocked.Decrement(ref owner._activeTransitionLocks);
                return ValueTask.CompletedTask;
            }
        }

        private static WorkflowDefinition CreateWorkflow()
        {
            var workflow = WorkflowDefinition.Create();
            workflow.SetReference(new Reference(WorkflowKey, Domain, "sys-flows", WorkflowVersion));
            return workflow;
        }
    }

    private sealed class StageScopeProbe(int id) : IDisposable
    {
        public int Id { get; } = id;
        public bool UowDisposed { get; set; }
        public bool IsDisposed { get; private set; }
        public void Dispose() => IsDisposed = true;
    }

    private sealed class CurrentUserScopeProbe
    {
        public string? UserId { get; set; }
    }

    private sealed record StagePlan(
        string Label,
        bool HasDeferredEvent = false,
        PostCommitContinuationBehavior? PostCommitBehavior = null,
        string? NextTransition = null,
        bool FailCommit = false,
        bool SubflowChainReserved = false,
        PostCommitJobKind PostCommitJob = PostCommitJobKind.Test,
        bool OwnsStatus = true);

    public enum PostCommitJobKind { Test, StartSubflow, ForwardToSubflow }

    private sealed record TestJob(PostCommitContinuationBehavior ContinuationBehavior)
        : IPostCommitContinuationJob;

    private sealed class TestEvent : IDistributedEvent;
}
