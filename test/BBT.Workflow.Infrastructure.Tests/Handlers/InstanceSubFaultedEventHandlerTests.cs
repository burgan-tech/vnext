using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Events;
using BBT.Aether.Tracing;
using BBT.Workflow.Execution.RuntimeCaller;
using BBT.Workflow.Instances.Events;
using BBT.Workflow.Runtime;
using BBT.Workflow.SubFlow;
using BBT.Workflow.Workers.Inbox.Forwarding;
using BBT.Workflow.Workers.Inbox.Handlers;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Infrastructure.Tests.Handlers;

/// <summary>
/// Pins the two routes of the Inbox sub-fault handler (vnext#1256). A parent hosted here gets the
/// fault on its <c>sub/fault</c> endpoint. A parent in another domain used to be a drop — the
/// worker reaches only its own Orchestration — which left a lost post-commit relay with no backup;
/// the event now goes to the cross-domain fault backup of the SUB item, on a route that is never
/// dropped.
/// </summary>
public sealed class InstanceSubFaultedEventHandlerTests
{
    private const int DroppedEventId = 40111;

    private readonly IRuntimeInfoProvider _runtime = Substitute.For<IRuntimeInfoProvider>();
    private readonly IOrchestrationForwarder _forwarder = Substitute.For<IOrchestrationForwarder>();
    private readonly RecordingLogger _logger = new();

    [Fact]
    public async Task HandleAsync_WhenTheParentDomainIsNotHostedHere_ForwardsToTheCrossDomainBackupOfTheSubItem()
    {
        _runtime.IsDomainMatch("parent-domain").Returns(false);
        _runtime.Domain.Returns("primary-domain");
        var evt = FaultedEvent(subDomain: "child-domain");

        await CreateHandler().HandleAsync(Envelope(evt), CancellationToken.None);

        // Addressed by the SUB item, which this runtime hosts; the body still names the parent. Sync is
        // forced off and the route is never dropped: every non-2xx is delivered again.
        await _forwarder.Received(1).ForwardAsync(
            HttpMethod.Post,
            $"api/v1/child-domain/workflows/child-flow/instances/{evt.SubInstanceId}/internal/sub-relay/fault",
            Arg.Is<SubFlowFaultedInput>(body =>
                body.InstanceId == evt.InstanceId && body.Domain == "parent-domain" &&
                body.SubInstanceId == evt.SubInstanceId && body.FaultedAt == evt.FaultedAt && !body.Sync),
            "child-domain",
            "child-flow",
            null,
            evt.SubInstanceId,
            Arg.Any<CancellationToken>(),
            null,
            true);
        _logger.Entries.ShouldNotContain(entry => entry.EventId == DroppedEventId);
    }

    [Fact]
    public async Task HandleAsync_WhenAnOlderRuntimeRaisedTheEvent_AddressesTheSubItemInThePrimaryDomain()
    {
        _runtime.IsDomainMatch("parent-domain").Returns(false);
        _runtime.Domain.Returns("primary-domain");
        var evt = FaultedEvent();
        evt.SubDomain.ShouldBeNull();

        await CreateHandler().HandleAsync(Envelope(evt), CancellationToken.None);

        await _forwarder.Received(1).ForwardAsync(
            HttpMethod.Post,
            $"api/v1/primary-domain/workflows/child-flow/instances/{evt.SubInstanceId}/internal/sub-relay/fault",
            Arg.Any<SubFlowFaultedInput>(),
            "primary-domain",
            "child-flow",
            null,
            evt.SubInstanceId,
            Arg.Any<CancellationToken>(),
            null,
            true);
    }

    [Fact]
    public async Task HandleAsync_WhenTheEventNamesNoSubFlow_FailsTheDeliveryInsteadOfDroppingIt()
    {
        // The sub item cannot be addressed. A throw is re-delivered and ends as a dead letter an
        // operator can see; a silent return would lose the fault's only backup.
        _runtime.IsDomainMatch("parent-domain").Returns(false);
        var evt = FaultedEvent(subFlowName: null);

        await Should.ThrowAsync<InvalidOperationException>(() =>
            CreateHandler().HandleAsync(Envelope(evt), CancellationToken.None));

        await _forwarder.DidNotReceiveWithAnyArgs().ForwardAsync<SubFlowFaultedInput>(
            default!, default!, default!, default!, default!, default, default, default);
    }

    [Fact]
    public async Task HandleAsync_WhenTheParentDomainIsHostedHere_ForwardsTheBackupToSubFault()
    {
        _runtime.IsDomainMatch("parent-domain").Returns(true);
        var evt = FaultedEvent();

        await CreateHandler().HandleAsync(Envelope(evt), CancellationToken.None);

        // Sync is forced off: the backup must never block the worker on an inline parent chain.
        await _forwarder.Received(1).ForwardAsync(
            HttpMethod.Post,
            $"api/v1/parent-domain/workflows/parent-flow/instances/{evt.InstanceId}/sub/fault",
            Arg.Is<SubFlowFaultedInput>(body =>
                body.InstanceId == evt.InstanceId && body.SubInstanceId == evt.SubInstanceId && !body.Sync),
            "parent-domain",
            "parent-flow",
            "1.0.0",
            evt.InstanceId,
            Arg.Any<CancellationToken>(),
            Arg.Any<RuntimeCallTarget?>());
        _logger.Entries.ShouldNotContain(entry => entry.EventId == DroppedEventId);
    }

    private InstanceSubFaultedEventHandler CreateHandler() =>
        new(_runtime, _forwarder, Substitute.For<ICorrelationIdProvider>(), _logger);

    private static InstanceSubFaultedEvent FaultedEvent(string? subDomain = null, string? subFlowName = "child-flow") => new()
    {
        InstanceId = Guid.NewGuid(),
        SubInstanceId = Guid.NewGuid(),
        Domain = "parent-domain",
        Flow = "parent-flow",
        Version = "1.0.0",
        FaultedState = "failed",
        FaultedAt = DateTime.UtcNow,
        SubFlowName = subFlowName,
        SubDomain = subDomain,
        Sync = true
    };

    private static CloudEventEnvelope<InstanceSubFaultedEvent> Envelope(InstanceSubFaultedEvent evt) =>
        new() { Id = Guid.NewGuid().ToString(), Data = evt };

    private sealed class RecordingLogger : ILogger<InstanceSubFaultedEventHandler>
    {
        public List<(LogLevel Level, int EventId, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, eventId.Id, formatter(state, exception)));
    }
}
