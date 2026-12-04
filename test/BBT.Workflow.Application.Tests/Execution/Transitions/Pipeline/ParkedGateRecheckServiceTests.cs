using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Clock;
using BBT.Aether.Results;
using BBT.Aether.Uow;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.Pipeline;
using BBT.Workflow.Instances;
using BBT.Workflow.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.Execution.Transitions.Pipeline;

/// <summary>
/// The recheck of a parked automatic-transition gate after a run committed: one read when nothing moved; when the
/// data the gate waited for landed meanwhile, the committed instance's gate is evaluated, claimed and taken over, and
/// the winner is handed back holding the claim.
/// </summary>
public class ParkedGateRecheckServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 3, 7, 14, 31, DateTimeKind.Utc);

    private readonly IInstanceRepository _instances = Substitute.For<IInstanceRepository>();
    private readonly IInstanceJobRepository _jobs = Substitute.For<IInstanceJobRepository>();
    private readonly ITransitionContextFactory _contextFactory = Substitute.For<ITransitionContextFactory>();
    private readonly IAutoConditionEvaluator _evaluator = Substitute.For<IAutoConditionEvaluator>();
    private readonly ITransitionAdmissionService _admission = Substitute.For<ITransitionAdmissionService>();
    private readonly IUnitOfWorkManager _uowManager = Substitute.For<IUnitOfWorkManager>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly TransitionExecutionContext _origin;

    public ParkedGateRecheckServiceTests()
    {
        _uowManager.Begin(Arg.Any<UnitOfWorkOptions>()).Returns(Substitute.For<IUnitOfWork>());
        _clock.UtcNow.Returns(Now);
        _jobs.GetListActiveAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(new List<InstanceJob>());
        _admission.TakeOverAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>()).Returns(Result.Ok());

        _origin = CreateGateContext();
        _contextFactory.CreateAsync(Arg.Any<WorkflowExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransitionExecutionContext>.Ok(_origin));
        _instances.GetExecutionSnapshotAsync(_origin.InstanceId.ToString(), Arg.Any<CancellationToken>())
            .Returns(new InstanceExecutionSnapshot(
                _origin.InstanceId, null, InstanceStatus.Busy, "gate", "gate-flow", "1.0.0", HasActiveSubFlow: false));
        _instances.TryClaimContinuationAsync(_origin.InstanceId, "gate", Now, InstanceContinuationClaim.DefaultTtl,
                Arg.Any<CancellationToken>())
            .Returns(true);
        _evaluator.EvaluateAsync(Arg.Any<Transition>(), Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call => Result<AutoConditionEvaluation>.Ok(
                AutoConditionEvaluation.Satisfied(call.Arg<Transition>().Key)));
    }

    private ParkedGateRecheckService CreateService() => new(
        _instances, _jobs, _contextFactory, _evaluator, _admission, _uowManager, _clock,
        NullLogger<ParkedGateRecheckService>.Instance);

    [Fact]
    public async Task TheParkingChainsRecheck_WhenTheHeadIsWhatItsGateSaw_StopsAfterOneRead()
    {
        _instances.GetDataFingerprintAsync(_origin.InstanceId.ToString(), Arg.Any<CancellationToken>())
            .Returns(new InstanceDataFingerprint(_origin.InstanceId, null, "etag-seen", "1.0.0", "gate", false));

        var winner = await CreateService().RecheckAsync(
            _origin, new ParkedGateRecheck("gate", "etag-seen", false, null), CancellationToken.None);

        winner.ShouldBeNull();
        await _instances.DidNotReceive().GetExecutionSnapshotAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _instances.DidNotReceive().TryClaimContinuationAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheParkingChainsRecheck_WhenAnUpdateDataLandedAfterItsGate_ClaimsTakesOverAndHandsTheWinnerOver()
    {
        _instances.GetDataFingerprintAsync(_origin.InstanceId.ToString(), Arg.Any<CancellationToken>())
            .Returns(new InstanceDataFingerprint(_origin.InstanceId, null, "etag-after-updateData", "1.0.0", "gate", false));

        var winner = await CreateService().RecheckAsync(
            _origin, new ParkedGateRecheck("gate", "etag-seen", false, null), CancellationToken.None);

        winner.ShouldNotBeNull();
        winner.TransitionKey.ShouldBe("go");
        winner.TriggerType.ShouldBe(TriggerType.Automatic);
        winner.IsPreReserved.ShouldBeTrue();
        winner.OwnsStatus.ShouldBeTrue();
        winner.HoldsContinuationClaim.ShouldBeTrue();
        await _admission.Received(1).TakeOverAsync(_origin, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheUpdateDataRecheck_EvaluatesTheStateTheInstanceIsIn_AndTakesItsGateOver()
    {
        // The ContractSigning order: the chain committed the gate state before the updateData wrote its data.
        var winner = await CreateService().RecheckAsync(
            _origin, new ParkedGateRecheck("gate", null, true, "contract-progress"), CancellationToken.None);

        winner.ShouldNotBeNull();
        winner.TransitionKey.ShouldBe("go");
        await _instances.DidNotReceive().GetDataFingerprintAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _instances.Received(1).TryClaimContinuationAsync(
            _origin.InstanceId, "gate", Now, InstanceContinuationClaim.DefaultTtl, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WhenTheOtherSideAlreadyClaimedTheGate_NothingIsTakenOver()
    {
        // The parking chain's recheck and the updateData's recheck can both find the gate satisfied; the claim lets
        // exactly one of them run the winner.
        _instances.TryClaimContinuationAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTime>(),
                Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var winner = await CreateService().RecheckAsync(
            _origin, new ParkedGateRecheck("gate", null, true, "contract-progress"), CancellationToken.None);

        winner.ShouldBeNull();
        await _admission.DidNotReceive().TakeOverAsync(Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("A", "gate", false)] // released
    [InlineData("B", "done", false)] // moved on
    [InlineData("B", "gate", true)]  // waiting on a SubFlow
    public async Task WhenTheInstanceIsNoLongerParkedInTheGate_NothingIsEvaluated(string status, string state, bool subFlow)
    {
        _instances.GetExecutionSnapshotAsync(_origin.InstanceId.ToString(), Arg.Any<CancellationToken>())
            .Returns(new InstanceExecutionSnapshot(
                _origin.InstanceId, null, InstanceStatus.FromCode(status), state, "gate-flow", "1.0.0", subFlow));

        var winner = await CreateService().RecheckAsync(
            _origin, new ParkedGateRecheck("gate", null, true, "contract-progress"), CancellationToken.None);

        winner.ShouldBeNull();
        await _evaluator.DidNotReceive().EvaluateAsync(
            Arg.Any<Transition>(), Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheUpdateDataRecheck_LeavesAGateThatAChainStillOwnsToThatChain()
    {
        var jobId = Guid.NewGuid();
        _jobs.GetListActiveAsync(_origin.InstanceId, Arg.Any<CancellationToken>())
            .Returns(new List<InstanceJob>
            {
                InstanceJob.Create(jobId, JobName.ForAsyncTransition(_origin.InstanceId, "loop", "start", jobId),
                    jobId, "test-domain", "gate-flow", _origin.InstanceId)
            });

        var winner = await CreateService().RecheckAsync(
            _origin, new ParkedGateRecheck("gate", null, true, "contract-progress"), CancellationToken.None);

        winner.ShouldBeNull();
        await _instances.DidNotReceive().TryClaimContinuationAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WhenNoRuleIsSatisfied_NothingIsClaimed()
    {
        _evaluator.EvaluateAsync(Arg.Any<Transition>(), Arg.Any<TransitionExecutionContext>(), Arg.Any<CancellationToken>())
            .Returns(call => Result<AutoConditionEvaluation>.Ok(
                AutoConditionEvaluation.NotSatisfied(call.Arg<Transition>().Key)));

        var winner = await CreateService().RecheckAsync(
            _origin, new ParkedGateRecheck("gate", null, true, "contract-progress"), CancellationToken.None);

        winner.ShouldBeNull();
        await _instances.DidNotReceive().TryClaimContinuationAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    private static TransitionExecutionContext CreateGateContext()
    {
        var json = """
        {
            "type": "F",
            "labels": [],
            "functions": [],
            "features": [],
            "states": [
                { "key": "gate", "stateType": "Intermediate", "transitions": [
                    { "key": "go", "target": "done", "triggerType": "Automatic", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [] } ] },
                { "key": "done", "stateType": "Intermediate", "transitions": [] }
            ],
            "sharedTransitions": [],
            "extensions": [],
            "startTransition": {"key": "start", "from": null, "target": "gate", "triggerType": "Manual", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [], "view": null}
        }
        """;
        var options = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };
        var workflow = System.Text.Json.JsonSerializer.Deserialize<Definitions.Workflow>(json, options)!;
        workflow.SetReference(new Reference("gate-flow", "test-domain", "sys-flows", "1.0.0"));

        var instance = Instance.Create(Guid.NewGuid(), "gate-flow", "1.0.0");
        var gate = workflow.GetState("gate").Value!;
        instance.ChangeState(gate);

        return new TransitionExecutionContext
        {
            InstanceId = instance.Id,
            Domain = "test-domain",
            WorkflowKey = "gate-flow",
            TransitionKey = "contract-progress",
            Trigger = TriggerType.Manual,
            Actor = ExecutionActor.User,
            CorrelationId = Guid.NewGuid().ToString("N"),
            ExecutionChainId = Guid.NewGuid().ToString("N"),
            RequestedAt = DateTimeOffset.UtcNow,
            Workflow = workflow,
            Current = gate,
            Transition = null,
            Instance = instance,
            Data = null,
            Headers = new Dictionary<string, string?>(),
            TraceId = Guid.NewGuid().ToString("N"),
            SpanId = Guid.NewGuid().ToString("N")[..16]
        };
    }
}
