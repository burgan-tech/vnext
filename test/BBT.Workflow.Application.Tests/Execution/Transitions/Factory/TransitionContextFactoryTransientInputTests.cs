using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Workflow.Caching;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.Continuations;
using BBT.Workflow.Execution.Transitions.Factory;
using BBT.Workflow.Instances;
using BBT.Workflow.Runtime;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.Execution.Transitions.Factory;

/// <summary>
/// vnext#1237: the request's hop context gets the start path's transient values and the request's trust flag (a
/// runtime-produced payload leaves the outer raw body alone); an inline automatic continuation gets neither — the values
/// belong to the declaring hop and trust is never inherited.
/// </summary>
public sealed class TransitionContextFactoryTransientInputTests
{
    private readonly TransitionContextFactory _factory = new(
        Substitute.For<IInstanceRepository>(), Substitute.For<IComponentCacheStore>(), Substitute.For<IRuntimeInfoProvider>());

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheRequestHop_CarriesTheValuesAndTheTrustFlag(bool trusted)
    {
        var (workflow, instance) = Fixture();
        var values = new TransientInputValues(new Dictionary<string, string> { ["password"] = "VALUE-1234" });

        var context = _factory.CreateFromPreloaded(Request(workflow, instance, values, trusted), workflow, instance).Value!;

        context.TransientInput.ShouldBeSameAs(values);
        context.TrustedPayload.ShouldBe(trusted);
    }

    [Fact]
    public void ARequestWithoutValues_GetsNoHolder()
    {
        var (workflow, instance) = Fixture();

        var context = _factory.CreateFromPreloaded(Request(workflow, instance, values: null, trusted: false), workflow, instance).Value!;

        context.TransientInput.ShouldBeNull("only the start path hands values over; every other hop admits its own");
    }

    [Fact]
    public async Task TheInlineContinuation_GetsNeitherTheValuesNorTheTrust()
    {
        var (workflow, instance) = Fixture();
        var values = new TransientInputValues(new Dictionary<string, string> { ["password"] = "VALUE-1234" });
        var first = _factory.CreateFromPreloaded(Request(workflow, instance, values, trusted: true), workflow, instance).Value!;
        first.Directives.RequestNextTransition(new NextTransitionRequest("start"));

        var nextInput = (await new InlineContinuationStrategy().DispatchAsync(first, CancellationToken.None)).Value!;
        var next = _factory.CreateFromPreloaded(nextInput, workflow, instance).Value!;

        nextInput.TransientInput.ShouldBeNull();
        nextInput.TrustedPayload.ShouldBeFalse();
        next.TransientInput.ShouldBeNull();
        next.TrustedPayload.ShouldBeFalse();
    }

    private static WorkflowExecutionContext Request(
        Definitions.Workflow workflow, Instance instance, TransientInputValues? values, bool trusted) => new()
    {
        Domain = workflow.Domain,
        WorkflowKey = workflow.Key,
        WorkflowVersion = workflow.Version,
        InstanceId = instance.Id.ToString(),
        TransitionKey = "start",
        Mode = ExecMode.Sync,
        TriggerType = TriggerType.Manual,
        Data = new TransitionDataInfo(JsonDocument.Parse("""{"userName":"ali"}""").RootElement),
        TransientInput = values,
        TrustedPayload = trusted
    };

    private static (Definitions.Workflow Workflow, Instance Instance) Fixture()
    {
        const string json = """
        {
            "type": "F", "timeout": null, "labels": [], "functions": [], "features": [],
            "states": [ { "key": "state1", "stateType": "Intermediate", "transitions": [] } ],
            "sharedTransitions": [], "extensions": [],
            "startTransition": {"key": "start", "from": null, "target": "state1", "triggerType": "Manual", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [], "view": null}
        }
        """;
        var workflow = JsonSerializer.Deserialize<Definitions.Workflow>(json, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        })!;
        workflow.SetReference(new Reference("test-workflow", "test-domain", "sys-flows", "1.0.0"));
        var instance = Instance.Create(Guid.NewGuid(), workflow.Key, workflow.Version);
        instance.ChangeState(workflow.GetState("state1").Value!);
        return (workflow, instance);
    }
}
