using System;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.DependencyInjection;
using BBT.Workflow.Application.Tests.Execution.Cancellation;
using BBT.Workflow.BackgroundJobs;
using BBT.Workflow.Events;
using BBT.Workflow.Gateway;
using BBT.Workflow.Instances;
using BBT.Workflow.Instances.Related;
using BBT.Workflow.Orchestration.Controllers.Instances;
using BBT.Workflow.Schedule;
using BBT.Workflow.SubFlow;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.HttpApi;

/// <summary>
/// The status contract of the cross-domain fault backup endpoint (vnext#1256). The Inbox reads it:
/// 2xx ends the delivery, anything else is delivered again. So the endpoint answers 200 for every
/// outcome that ends the delivery and 503 for "not delivered yet" — and never a 4xx of its own, which
/// the Inbox would otherwise read as "cannot succeed".
/// </summary>
public sealed class InstanceControllerSubFaultRelayTests
{
    private readonly ICrossDomainFaultBackupService _backup = Substitute.For<ICrossDomainFaultBackupService>();
    private readonly ISubflowFaultService _localSettlement = Substitute.For<ISubflowFaultService>();

    [Theory]
    [InlineData(CrossDomainFaultBackupOutcome.Relayed, StatusCodes.Status200OK)]
    [InlineData(CrossDomainFaultBackupOutcome.Stale, StatusCodes.Status200OK)]
    [InlineData(CrossDomainFaultBackupOutcome.Disabled, StatusCodes.Status200OK)]
    [InlineData(CrossDomainFaultBackupOutcome.Retry, StatusCodes.Status503ServiceUnavailable)]
    public async Task RelaySubFaultAcrossDomains_MapsEveryOutcomeToAStatusTheInboxActsOn(
        CrossDomainFaultBackupOutcome outcome, int expectedStatus)
    {
        var input = Input();
        _backup.RelayAsync(input, Arg.Any<CancellationToken>()).Returns(outcome);

        var result = await CreateController().RelaySubFaultAcrossDomainsAsync(
            "child-domain", "child-flow", input.SubInstanceId, input, CancellationToken.None);

        result.ShouldBeAssignableTo<IStatusCodeActionResult>()!.StatusCode.ShouldBe(expectedStatus);
        // This endpoint never settles a parent itself: the parent is not hosted here.
        await _localSettlement.DidNotReceiveWithAnyArgs().FaultAsync(default!, default);
    }

    [Fact]
    public async Task RelaySubFaultAcrossDomains_WhenTheBodyIsAboutAnotherSubItem_RelaysNothing_AndIsDeliveredAgain()
    {
        var input = Input();

        var result = await CreateController().RelaySubFaultAcrossDomainsAsync(
            "child-domain", "child-flow", Guid.NewGuid(), input, CancellationToken.None);

        result.ShouldBeAssignableTo<IStatusCodeActionResult>()!.StatusCode
            .ShouldBe(StatusCodes.Status503ServiceUnavailable);
        await _backup.DidNotReceiveWithAnyArgs().RelayAsync(default!, default);
    }

    private static SubFlowFaultedInput Input() => new()
    {
        InstanceId = Guid.NewGuid(),
        Domain = "parent-domain",
        Flow = "parent-flow",
        Version = "1.0.0",
        SubInstanceId = Guid.NewGuid(),
        FaultedState = "failed",
        FaultedAt = DateTime.UtcNow
    };

    private InstanceController CreateController()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILazyServiceProvider, LazyServiceProvider>();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        var httpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(httpContext);

        return new InstanceController(
            commandAppService: Substitute.For<IInstanceCommandAppService>(),
            queryAppService: Substitute.For<IInstanceQueryAppService>(),
            retryAppService: Substitute.For<IInstanceRetryAppService>(),
            httpContextAccessor: accessor,
            subflowCompletionService: Substitute.For<ISubflowCompletionService>(),
            subflowStateService: Substitute.For<ISubflowStateService>(),
            subflowFaultService: _localSettlement,
            crossDomainFaultBackupService: _backup,
            subflowCancellationService: Substitute.For<ISubflowCancellationService>(),
            cancellationService: Substitute.For<IInstanceCancellationService>(),
            childSubflowCancellationService: Substitute.For<IChildSubflowCancellationService>(),
            childSubflowFaultService: Substitute.For<IChildSubflowFaultService>(),
            transitionJobEnqueuer: Substitute.For<ITransitionJobEnqueuer>(),
            instanceCommandGateway: Substitute.For<IInstanceCommandGateway>(),
            eventAppService: Substitute.For<IEventAppService>(),
            scheduleAppService: Substitute.For<IInstanceScheduleAppService>(),
            relatedInstanceQueryAppService: Substitute.For<IRelatedInstanceQueryAppService>(),
            humanTaskLeafResolver: Substitute.For<BBT.Workflow.Instances.HumanTask.IHumanTaskLeafResolver>(),
            instanceCorrelationResolver: Substitute.For<BBT.Workflow.Instances.Correlation.IInstanceCorrelationResolver>(),
            callerRoleResolver: new BBT.Workflow.Authorization.DefaultCallerRoleResolver(
                Substitute.For<BBT.Aether.Users.ICurrentUser>()),
            runCancellation: RunCancellationTestDoubles.Live())
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }
}
