using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Uow;
using BBT.Workflow.BackgroundJobs.Options;
using BBT.Workflow.BackgroundJobs.Payloads;
using BBT.Workflow.BackgroundJobs.Recovery;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.BackgroundJobs.Recovery;

public class JobTimeoutRecoveryServiceTests
{
    private readonly Mock<IUnitOfWorkManager> _uowManager = new();
    private readonly Mock<IUnitOfWork> _uow = new();
    private readonly Mock<IInstanceRepository> _instanceRepo = new();
    private readonly Mock<IInstanceTransitionRepository> _transitionRepo = new();
    private readonly Mock<ILogger<JobTimeoutRecoveryService>> _logger = new();

    public JobTimeoutRecoveryServiceTests()
    {
        _uow.Setup(u => u.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _uow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _uow.Setup(u => u.DisposeAsync()).Returns(ValueTask.CompletedTask);

        // The service calls the SYNCHRONOUS Begin. Only BeginAsync was mocked, so Begin returned
        // null, the body threw a NullReferenceException on the first await and the service's own
        // catch swallowed it — every test in this class exercised the catch block instead of the
        // recovery path. That is how a triplicated activation emit survived here with all
        // behavioural assertions green.
        _uowManager
            .Setup(m => m.Begin(It.IsAny<UnitOfWorkOptions>()))
            .Returns(_uow.Object);
        _uowManager
            .Setup(m => m.BeginAsync(It.IsAny<UnitOfWorkOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_uow.Object);
    }

    private JobTimeoutRecoveryService CreateService(int timeoutSeconds = 300) =>
        new(_uowManager.Object, _instanceRepo.Object, _transitionRepo.Object,
            Options.Create(new WorkflowExecutionOptions { TransitionJobTimeoutSeconds = timeoutSeconds }),
            _logger.Object);

    private static TransitionJobPayload CreatePayload(Guid? instanceId = null) => new()
    {
        JobName = "trans-abc-go",
        InstanceId = instanceId ?? Guid.NewGuid(),
        TransitionKey = "go",
        Domain = "test",
        Workflow = "test-flow",
        Version = "1.0.0"
    };

    /// <summary>
    /// Instance not found → early return, no fault or persistence.
    /// </summary>
    [Fact]
    public async Task FaultInstanceAsync_WhenInstanceNotFound_DoesNothing()
    {
        var payload = CreatePayload();

        _instanceRepo
            .Setup(r => r.FindAsync(payload.InstanceId, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Instance?)null);

        await CreateService().FaultInstanceAsync(payload, CancellationToken.None);

        _instanceRepo.Verify(
            r => r.UpdateAsync(It.IsAny<Instance>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _uow.Verify(u => u.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Instance found but not Busy (e.g. already Completed by a race) → skip, no fault.
    /// </summary>
    [Fact]
    public async Task FaultInstanceAsync_WhenInstanceNotBusy_DoesNothing()
    {
        var instanceId = Guid.NewGuid();
        var payload = CreatePayload(instanceId);
        var instance = Instance.Create(instanceId, "test_flow", "1.0.0", "key");
        // Instance.Create starts as Active — not Busy

        _instanceRepo
            .Setup(r => r.FindAsync(instanceId, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(instance);

        await CreateService().FaultInstanceAsync(payload, CancellationToken.None);

        _instanceRepo.Verify(
            r => r.UpdateAsync(It.IsAny<Instance>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _uow.Verify(u => u.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Instance is Busy and has an open TransitionRecord → fault + incident + close transition + commit.
    /// </summary>
    /// <summary>
    /// One activation episode, one <c>Instance.Activation</c> span. The emit block stood here three
    /// times — identical outcome, instance and episode — so a recovered timeout produced three
    /// spans, two detached from the commit that made the rest point durable, and three samples in
    /// the activation histogram for one activation.
    /// <para>
    /// The defect compiled cleanly and every behavioural assertion in this class still passed, so
    /// only a cardinality invariant catches it. That is why this test counts rather than checks.
    /// </para>
    /// </summary>
    [Fact]
    public async Task FaultInstanceAsync_EmitsExactlyOneActivationSpan()
    {
        var instanceId = Guid.NewGuid();
        var collected = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "BBT.Workflow.Pipeline",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            // The listener is process-wide and the activation span parents to its lane anchor, not
            // the ambient span: keep only this instance's spans, added under a lock.
            ActivityStopped = a =>
            {
                if (a.GetTagItem(TelemetryConstants.TagNames.InstanceId)?.ToString() != instanceId.ToString()) return;
                lock (collected) collected.Add(a);
            }
        };
        ActivitySource.AddActivityListener(listener);

        var payload = CreatePayload(instanceId);
        var instance = Instance.Create(instanceId, "test_flow", "1.0.0", "key");
        instance.Busy();

        _instanceRepo
            .Setup(r => r.FindAsync(instanceId, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(instance);
        _instanceRepo
            .Setup(r => r.UpdateAsync(instance, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(instance);
        _transitionRepo
            .Setup(r => r.GetLatestIncompleteAsync(instanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((InstanceTransition?)null);

        await CreateService().FaultInstanceAsync(payload, CancellationToken.None);

        lock (collected)
        {
            collected.Count(a => a.DisplayName.StartsWith("Instance.Activation", StringComparison.Ordinal))
                .ShouldBe(1);
        }
    }

    [Fact]
    public async Task FaultInstanceAsync_WhenBusyWithOpenTransition_FaultsAndClosesTransition()
    {
        var instanceId = Guid.NewGuid();
        var payload = CreatePayload(instanceId);
        var instance = Instance.Create(instanceId, "test_flow", "1.0.0", "key");
        instance.Busy();

        var openTransition = InstanceTransition.Create(
            Guid.NewGuid(), instanceId, "go", "state-a",
            TriggerType.Manual,
            JsonData.CreateFrom("{}"),
            JsonData.CreateFrom("{}"));

        _instanceRepo
            .Setup(r => r.FindAsync(instanceId, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(instance);
        _instanceRepo
            .Setup(r => r.UpdateAsync(instance, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(instance);
        _transitionRepo
            .Setup(r => r.GetLatestIncompleteAsync(instanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(openTransition);
        _transitionRepo
            .Setup(r => r.UpdateCompletedAsync(openTransition, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await CreateService().FaultInstanceAsync(payload, CancellationToken.None);

        // Instance faulted with an incident
        instance.Status.ShouldBe(InstanceStatus.Faulted);
        instance.HasActiveIncident.ShouldBeTrue();

        // Open TransitionRecord was closed
        openTransition.FinishedAt.ShouldNotBeNull();
        _transitionRepo.Verify(
            r => r.UpdateCompletedAsync(openTransition, CancellationToken.None),
            Times.Once);

        // Persistence committed
        _instanceRepo.Verify(
            r => r.UpdateAsync(instance, true, CancellationToken.None),
            Times.Once);
        _uow.Verify(u => u.CommitAsync(CancellationToken.None), Times.Once);
    }

    /// <summary>
    /// Instance is Busy but no open TransitionRecord → fault + incident, no transition update.
    /// </summary>
    [Fact]
    public async Task FaultInstanceAsync_WhenBusyWithNoOpenTransition_FaultsWithoutClosingTransition()
    {
        var instanceId = Guid.NewGuid();
        var payload = CreatePayload(instanceId);
        var instance = Instance.Create(instanceId, "test_flow", "1.0.0", "key");
        instance.Busy();

        _instanceRepo
            .Setup(r => r.FindAsync(instanceId, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(instance);
        _instanceRepo
            .Setup(r => r.UpdateAsync(instance, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(instance);
        _transitionRepo
            .Setup(r => r.GetLatestIncompleteAsync(instanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((InstanceTransition?)null);

        await CreateService().FaultInstanceAsync(payload, CancellationToken.None);

        instance.Status.ShouldBe(InstanceStatus.Faulted);
        _transitionRepo.Verify(
            r => r.UpdateCompletedAsync(It.IsAny<InstanceTransition>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _uow.Verify(u => u.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Stranded Busy under the single-commit hop (decision 2026-12-03, R2): the stranded hop committed nothing, so the
    /// recovery faults the instance at its last committed state with one incident and writes no record of the hop.
    /// Retry therefore finds no unfinished record (<c>Instance:100028</c>) and the reserved cancel is the way out — as
    /// before, when the recovery closed the hop's mid-hop-committed record as failed.
    /// </summary>
    [Fact]
    public async Task FaultInstanceAsync_RestsTheInstanceAtItsLastCommittedState_AndLeavesNoRecordForRetry()
    {
        var instanceId = Guid.NewGuid();
        var payload = CreatePayload(instanceId);
        var instance = Instance.Create(instanceId, "test_flow", "1.0.0", "key");
        instance.ChangeState(State.Create("draft", StateType.Intermediate, StateSubType.None, VersionStrategy.IncreaseMinor.Code));
        instance.Busy();

        _instanceRepo
            .Setup(r => r.FindAsync(instanceId, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(instance);
        _instanceRepo
            .Setup(r => r.UpdateAsync(instance, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(instance);
        _transitionRepo
            .Setup(r => r.GetLatestIncompleteAsync(instanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((InstanceTransition?)null);

        await CreateService().FaultInstanceAsync(payload, CancellationToken.None);

        instance.Status.ShouldBe(InstanceStatus.Faulted);
        instance.GetCurrentState.ShouldBe("draft");
        instance.GetPendingIncidents().ShouldHaveSingleItem().ErrorLayer.ShouldBe("Job");
        _transitionRepo.Verify(
            r => r.InsertAsync(It.IsAny<InstanceTransition>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
