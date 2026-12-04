using System;
using System.Text.Json;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances;
using BBT.Workflow.Shared;
using Shouldly;
using Xunit;
using WorkflowDefinition = BBT.Workflow.Definitions.Workflow;

namespace BBT.Workflow.Instances;

/// <summary>
/// A retry carries a body that is merged into the instance data like any other hop's. The pipeline would refuse a
/// non-object body for an unmapped transition (Instance:100058) — but only AFTER the retry has unfaulted the instance and
/// resolved its incidents, leaving it Active with nothing run and a second retry refused as "not faulted". The retry
/// service therefore refuses such a body BEFORE the unfault, and the instance stays Faulted and retryable.
/// </summary>
public class InstanceRetryNonObjectBodyTests
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private static (Instance, WorkflowDefinition, InstanceTransition) Failed(bool mapped = false)
    {
        var mapping = mapped ? """, "mapping": { "location": "./src/Map.csx", "code": "Y2xhc3MgTWFwIHt9" }""" : "";
        var workflow = JsonSerializer.Deserialize<WorkflowDefinition>($$"""
            { "type": "F", "labels": [], "functions": [], "features": [], "sharedTransitions": [], "extensions": [],
              "states": [
                { "key": "ready", "type": "P", "transitions": [
                    { "key": "edit", "target": "done", "triggerType": "Manual", "versionStrategy": "Minor", "labels": [] {{mapping}} } ] },
                { "key": "done", "type": "P", "transitions": [] } ],
              "startTransition": {"key": "start", "from": null, "target": "ready", "triggerType": "Manual", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [], "view": null} }
            """, Options)!;
        var instance = Instance.Create(Guid.NewGuid(), "retry-flow", "1.0.0", "retry-flow");
        var record = InstanceTransition.Create(
            Guid.NewGuid(), instance.Id, "edit", "ready", TriggerType.Manual, JsonData.Empty, JsonData.Empty);
        return (instance, workflow, record);
    }

    private static RetryInstanceInput Input(string? attributes) => new()
    {
        Domain = "core",
        Workflow = "retry-flow",
        Instance = Guid.NewGuid().ToString(),
        Data = attributes is null
            ? null
            : new TransitionDataInput(JsonSerializer.Deserialize<JsonElement>(attributes))
    };

    [Theory]
    [InlineData("[1, 2, 3]")]
    [InlineData("\"text\"")]
    [InlineData("7")]
    [InlineData("false")]
    public void ANonObjectBody_ForAnUnmappedTransition_IsRefusedBeforeTheUnfault(string attributes)
    {
        var result = InstanceRetryAppService.RefuseNonObjectRetryBody(Failed(), Input(attributes));

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.InstanceDataNotAnObject);
    }

    [Theory]
    [InlineData("""{ "name": "Ali" }""")]
    [InlineData("null")]
    [InlineData(null)]
    public void AnObjectNullOrMissingBody_Passes(string? attributes)
        => InstanceRetryAppService.RefuseNonObjectRetryBody(Failed(), Input(attributes)).IsSuccess.ShouldBeTrue();

    [Fact]
    public void AMappedTransition_TakesANonObjectBody()
        => InstanceRetryAppService.RefuseNonObjectRetryBody(Failed(mapped: true), Input("[1, 2, 3]")).IsSuccess.ShouldBeTrue();

    private static (Instance, WorkflowDefinition, InstanceTransition) FailedOn(string transitionKey, string fromState, bool mapped)
    {
        var mapping = mapped ? """, "mapping": { "location": "./src/Map.csx", "code": "Y2xhc3MgTWFwIHt9" }""" : "";
        var workflow = JsonSerializer.Deserialize<WorkflowDefinition>($$"""
            { "type": "F", "labels": [], "functions": [], "features": [], "extensions": [],
              "sharedTransitions": [
                { "key": "shared-edit", "target": "done", "triggerType": "Manual", "versionStrategy": "Minor", "labels": [],
                  "availableIn": [ "ready" ] {{mapping}} } ],
              "updateData": { "key": "update", "target": "$self", "triggerType": "Manual", "versionStrategy": "Minor", "labels": [] {{mapping}} },
              "states": [
                { "key": "ready", "type": "P", "transitions": [] },
                { "key": "done", "type": "P", "transitions": [] } ],
              "startTransition": {"key": "start", "from": null, "target": "ready", "triggerType": "Manual", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [], "view": null} }
            """, Options)!;
        var instance = Instance.Create(Guid.NewGuid(), "retry-flow", "1.0.0", "retry-flow");
        var record = InstanceTransition.Create(
            Guid.NewGuid(), instance.Id, transitionKey, fromState, TriggerType.Manual, JsonData.Empty, JsonData.Empty);
        return (instance, workflow, record);
    }

    [Theory]
    [InlineData("shared-edit", true, true)]
    [InlineData("shared-edit", false, false)]
    [InlineData("update", true, true)]
    [InlineData("update", false, false)]
    public void SharedAndUpdateDataTransitions_AreResolved_AndOnlyTheUnmappedOneRefuses(string key, bool mapped, bool passes)
        => InstanceRetryAppService.RefuseNonObjectRetryBody(FailedOn(key, "ready", mapped), Input("[1, 2, 3]"))
            .IsSuccess.ShouldBe(passes);

    [Fact]
    public void ATransitionTheDefinitionNoLongerResolves_IsLeftToThePipeline()
        => InstanceRetryAppService.RefuseNonObjectRetryBody(FailedOn("gone", "ready", mapped: false), Input("[1, 2, 3]"))
            .IsSuccess.ShouldBeTrue();

    // ── vnext#1233: a JSON Patch updateData is retried without a body ───────

    private static (Instance, WorkflowDefinition, InstanceTransition) FailedJsonPatchUpdate()
    {
        var (instance, workflow, record) = FailedOn("update", "ready", mapped: false);
        workflow.UpdateData!.SetInputFormat(new TransitionInputFormat(TransitionInputFormat.JsonPatchType));
        return (instance, workflow, record);
    }

    [Theory]
    [InlineData("""[ { "op": "remove", "path": "/caseRef" } ]""")] // the patch again: it was already applied
    [InlineData("""{ "caseRef": "x" }""")] // an object would be merged as data
    [InlineData("\"text\"")]
    [InlineData("[]")] // an empty patch is still a patch body, not "no data"
    public void AnyBody_OnAJsonPatchRetry_IsRefusedBeforeTheUnfault(string attributes)
    {
        var result = InstanceRetryAppService.RefuseNonObjectRetryBody(FailedJsonPatchUpdate(), Input(attributes));

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.JsonPatchBodyRequired);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("{}")] // the client SDK's retry always sends the envelope, with empty attributes when it has no data
    public void AJsonPatchRetry_WithoutABody_Passes(string? attributes)
        => InstanceRetryAppService.RefuseNonObjectRetryBody(FailedJsonPatchUpdate(), Input(attributes)).IsSuccess.ShouldBeTrue();
}
