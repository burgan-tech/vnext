using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Results;
using BBT.Aether.Users;
using BBT.Workflow.BackgroundJobs;
using BBT.Workflow.Events;
using BBT.Workflow.Schedule;
using BBT.Workflow.Gateway;
using BBT.Workflow.Instances;
using BBT.Workflow.Instances.Events;
using BBT.Workflow.Instances.Related;
using BBT.Workflow.Logging;
using BBT.Workflow.Orchestration.Controllers.Instances;
using BBT.Workflow.Scripting.Related;
using BBT.Workflow.SubFlow;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Shouldly;
using Xunit;
using BBT.Workflow.Authorization;

namespace BBT.Workflow.Infrastructure.Tests.Remote;

public sealed class InstanceControllerChildCancelTests
{
    private const string RemovedEnvelopeHeader = "X-Vnext-Internal-Transition-Envelope";

    [Fact]
    public async Task StartSubAsync_AdoptsCarriedEpisodeWithoutLeakingScope()
    {
        var startedAt = new DateTimeOffset(2026, 9, 2, 12, 34, 56, TimeSpan.Zero);
        const string requestAnchor = "00-11111111111111111111111111111111-2222222222222222-01";
        const string episodeTraceRoot = "00-11111111111111111111111111111111-3333333333333333-01";
        var requestEpisode = new ActivationEpisode(
            startedAt.AddSeconds(1),
            TelemetryConstants.ActivationTriggers.Http,
            null,
            Partial: false);
        ActivationEpisode? observedEpisode = null;
        string? observedAnchor = null;
        var commandService = Substitute.For<IInstanceCommandAppService>();
        commandService.StartAsync(
                Arg.Do<StartInstanceInput>(_ =>
                {
                    observedEpisode = WorkflowTraceLane.Episode;
                    observedAnchor = WorkflowTraceLane.Current;
                }),
                Arg.Any<CancellationToken>())
            .Returns(Result<StartInstanceOutput>.Ok(new StartInstanceOutput()));
        var httpContext = new DefaultHttpContext();
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(httpContext);
        var sut = CreateController(commandService, accessor, Substitute.For<IChildSubflowCancellationService>());
        sut.ControllerContext = new ControllerContext { HttpContext = httpContext };
        var request = new CreateSubInstanceDto
        {
            ExtraProperties = new Dictionary<string, object?>(),
            EpisodeStartedAt = startedAt,
            EpisodeTrigger = TelemetryConstants.ActivationTriggers.Manual,
            EpisodeTransitionKey = "approve",
            EpisodeTraceRoot = episodeTraceRoot
        };

        using (WorkflowTraceLane.Use(requestAnchor, episode: requestEpisode))
        {
            await sut.StartSubAsync(
                "child-domain",
                "child-flow",
                request,
                cancellationToken: CancellationToken.None);

            WorkflowTraceLane.Current.ShouldBe(requestAnchor);
            WorkflowTraceLane.Episode.ShouldBe(requestEpisode);
        }

        observedAnchor.ShouldBe(requestAnchor);
        observedEpisode.ShouldBe(new ActivationEpisode(
            startedAt,
            TelemetryConstants.ActivationTriggers.Manual,
            "approve",
            Partial: false,
            TraceRoot: episodeTraceRoot));
        WorkflowTraceLane.Episode.ShouldBeNull();
    }

    [Fact]
    public async Task TransitionAsync_WithRemovedInternalMarker_TreatsBodyAsNormalRawPayload()
    {
        var commandService = Substitute.For<IInstanceCommandAppService>();
        TransitionInput? captured = null;
        commandService.TransitionAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Do<TransitionInput>(value => captured = value),
                Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Ok(new TransitionOutput()));
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers[RemovedEnvelopeHeader] = "1";
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(httpContext);
        var sut = CreateController(commandService, accessor, Substitute.For<IChildSubflowCancellationService>());
        sut.ControllerContext = new ControllerContext { HttpContext = httpContext };
        using var body = JsonDocument.Parse("""
        {
          "data": { "key": "cancel-key" },
          "termination": {
            "origin": "ParentCascade",
            "initiatorInstanceId": "11111111-1111-1111-1111-111111111111",
            "cascadeId": "22222222-2222-2222-2222-222222222222"
          }
        }
        """);

        await sut.TransitionAsync(
            "child-domain", "child-flow", Guid.NewGuid().ToString(), "cancel",
            body.RootElement.Clone(), cancellationToken: CancellationToken.None);

        captured.ShouldNotBeNull();
        captured.Termination.ShouldBeNull();
        captured.Data.ShouldNotBeNull();
        captured.Data.Attributes!.Value.GetProperty("termination")
            .GetProperty("origin").GetString().ShouldBe("ParentCascade");
    }

    [Fact]
    public async Task ChildCancelAsync_DeserializesTypedBodyAndPreservesCascadeIdentity()
    {
        var initiator = Guid.NewGuid();
        var cascade = Guid.NewGuid();
        var childService = Substitute.For<IChildSubflowCancellationService>();
        childService.CancelChildSubflowAsync(
                Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<TerminationContext>(), Arg.Any<CancellationToken>())
            .Returns(Result.Ok());
        using var json = JsonDocument.Parse($$"""
        {
          "version": "1.2.3",
          "termination": {
            "origin": "parentCascade",
            "initiatorInstanceId": "{{initiator}}",
            "cascadeId": "{{cascade}}"
          }
        }
        """);
        var request = JsonSerializer.Deserialize<ChildSubflowCancelInput>(
            json.RootElement,
            JsonSerializerConstants.JsonOptions)!;
        var httpContext = new DefaultHttpContext();
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(httpContext);
        var sut = CreateController(Substitute.For<IInstanceCommandAppService>(), accessor, childService);
        sut.ControllerContext = new ControllerContext { HttpContext = httpContext };
        var instanceId = Guid.NewGuid();

        await sut.ChildCancelAsync(
            "child-domain", "child-flow", instanceId, request, CancellationToken.None);

        await childService.Received(1).CancelChildSubflowAsync(
            instanceId,
            "child-domain",
            "child-flow",
            "1.2.3",
            Arg.Is<TerminationContext>(value =>
                value.Origin == TerminationOrigin.ParentCascade &&
                value.InitiatorInstanceId == initiator &&
                value.CascadeId == cascade),
            // vnext#1258: child-cancel runs on the run token, not the request token.
            Arg.Is<CancellationToken>(t => !t.IsCancellationRequested));
    }

    [Fact]
    public async Task StartSubAsync_SuppressesResponseEnrichment()
    {
        // The sub-start endpoint is only ever called by a parent runtime, which reads IsSuccess and
        // nothing else from the response — so this surface never projects attributes/extensions.
        StartInstanceInput? captured = null;
        var commandService = Substitute.For<IInstanceCommandAppService>();
        commandService.StartAsync(Arg.Do<StartInstanceInput>(i => captured = i), Arg.Any<CancellationToken>())
            .Returns(Result<StartInstanceOutput>.Ok(new StartInstanceOutput()));
        var httpContext = new DefaultHttpContext();
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(httpContext);
        var sut = CreateController(commandService, accessor, Substitute.For<IChildSubflowCancellationService>());
        sut.ControllerContext = new ControllerContext { HttpContext = httpContext };

        await sut.StartSubAsync(
            "child-domain",
            "child-flow",
            new CreateSubInstanceDto { ExtraProperties = new Dictionary<string, object?>() },
            sync: true,
            cancellationToken: CancellationToken.None);

        captured.ShouldNotBeNull();
        captured!.Sync.ShouldBeTrue();
        captured.StrictIdempotency.ShouldBeTrue();
        captured.SuppressResponseEnrichment.ShouldBeTrue();
        captured.TrustedPayload.ShouldBeTrue(); // cross-domain child start from a parent runtime
    }

    [Fact]
    public async Task SubflowForwardAsync_SuppressesResponseEnrichment()
    {
        // Same posture for the internal relay: the forwarding parent reads only Status.
        TransitionInput? captured = null;
        var commandService = Substitute.For<IInstanceCommandAppService>();
        commandService.TransitionAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Do<TransitionInput>(i => captured = i), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionOutput>.Ok(new TransitionOutput()));
        var httpContext = new DefaultHttpContext();
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(httpContext);
        var sut = CreateController(commandService, accessor, Substitute.For<IChildSubflowCancellationService>());
        sut.ControllerContext = new ControllerContext { HttpContext = httpContext };

        await sut.SubflowForwardAsync(
            "child-domain",
            "child-flow",
            Guid.NewGuid(),
            "approve",
            new SubflowForwardInput { Sync = true, ChainReserved = true },
            CancellationToken.None);

        captured.ShouldNotBeNull();
        captured!.Sync.ShouldBeTrue();
        captured.ChainReserved.ShouldBeTrue();
        captured.SuppressResponseEnrichment.ShouldBeTrue();
        captured.TrustedPayload.ShouldBeFalse(); // the forward relays a client body: EXTERNAL
    }

    [Fact]
    public async Task CancelCleanup_WithTheFaultsStamp_RunsTheFaultCleanup()
    {
        // vnext#1252: the faulted-cleanup handler forwards FaultedAt so a cleanup that arrives after a retry or the
        // reserved cancel took the instance over leaves it alone.
        var instanceId = Guid.NewGuid();
        var faultedAt = new DateTime(2026, 11, 24, 9, 22, 15, DateTimeKind.Utc);
        var cancellation = Substitute.For<IInstanceCancellationService>();
        cancellation.ProcessFaultCleanupAsync(instanceId, faultedAt, Arg.Any<CancellationToken>()).Returns(Result.Ok());
        var sut = CreateController(Substitute.For<IInstanceCommandAppService>(), Substitute.For<IHttpContextAccessor>(),
            Substitute.For<IChildSubflowCancellationService>(), cancellationService: cancellation);

        await sut.CancelCleanupAsync("core", "flow", instanceId, new InstanceCleanupInput { FaultedAt = faultedAt });

        await cancellation.Received(1).ProcessFaultCleanupAsync(instanceId, faultedAt, Arg.Any<CancellationToken>());
        await cancellation.DidNotReceiveWithAnyArgs().ProcessCancellationAsync(default, default);
    }

    [Fact]
    public async Task CancelCleanup_WithoutAStamp_SweepsAsBefore()
    {
        // Completed and canceled cleanups send `{}`; an older Inbox sends `{}` for a fault too; no body at all binds null.
        var instanceId = Guid.NewGuid();
        var cancellation = Substitute.For<IInstanceCancellationService>();
        cancellation.ProcessCancellationAsync(instanceId, Arg.Any<CancellationToken>()).Returns(Result.Ok());
        var sut = CreateController(Substitute.For<IInstanceCommandAppService>(), Substitute.For<IHttpContextAccessor>(),
            Substitute.For<IChildSubflowCancellationService>(), cancellationService: cancellation);

        await sut.CancelCleanupAsync("core", "flow", instanceId, new InstanceCleanupInput());
        await sut.CancelCleanupAsync("core", "flow", instanceId, input: null);

        await cancellation.Received(2).ProcessCancellationAsync(instanceId, Arg.Any<CancellationToken>());
        await cancellation.DidNotReceiveWithAnyArgs().ProcessFaultCleanupAsync(default, default, default);
    }

    private static InstanceController CreateController(
        IInstanceCommandAppService commandService,
        IHttpContextAccessor accessor,
        IChildSubflowCancellationService childService,
        IRelatedInstanceQueryAppService? relatedInstanceQueryAppService = null,
        IInstanceCancellationService? cancellationService = null) => new(
        commandService,
        Substitute.For<IInstanceQueryAppService>(),
        Substitute.For<IInstanceRetryAppService>(),
        accessor,
        Substitute.For<ISubflowCompletionService>(),
        Substitute.For<ISubflowStateService>(),
        Substitute.For<ISubflowFaultService>(),
        Substitute.For<ICrossDomainFaultBackupService>(),
        Substitute.For<ISubflowCancellationService>(),
        cancellationService ?? Substitute.For<IInstanceCancellationService>(),
        childService,
        Substitute.For<IChildSubflowFaultService>(),
        Substitute.For<ITransitionJobEnqueuer>(),
        Substitute.For<IInstanceCommandGateway>(),
        Substitute.For<IEventAppService>(),
            Substitute.For<IInstanceScheduleAppService>(),
        relatedInstanceQueryAppService ?? Substitute.For<IRelatedInstanceQueryAppService>(), Substitute.For<BBT.Workflow.Instances.HumanTask.IHumanTaskLeafResolver>(),
            Substitute.For<BBT.Workflow.Instances.Correlation.IInstanceCorrelationResolver>(),
        new DefaultCallerRoleResolver(Substitute.For<ICurrentUser>()),
        BBT.Workflow.Application.Tests.Execution.Cancellation.RunCancellationTestDoubles.Live());
}
