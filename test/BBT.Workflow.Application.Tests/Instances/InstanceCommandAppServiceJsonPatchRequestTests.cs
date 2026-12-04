using System;
using System.Text.Json;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances.DTOs;
using Shouldly;
using Xunit;
using WorkflowDefinition = BBT.Workflow.Definitions.Workflow;

namespace BBT.Workflow.Instances;

/// <summary>
/// vnext#1233: the transition endpoint lets a top-level array through only marked as a JSON Patch body, and only the
/// definition can tell whether the transition takes one. Any other transition answers as before the feature — the array
/// would replace the data (400, <c>Instance:100058</c>) — and the JSON Patch media type is refused as such (415).
/// </summary>
public class InstanceCommandAppServiceJsonPatchRequestTests
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private static WorkflowDefinition Workflow(bool jsonPatch = true)
    {
        var inputFormat = jsonPatch ? """, "inputFormat": { "type": "json-patch" }""" : "";
        return JsonSerializer.Deserialize<WorkflowDefinition>($$"""
            { "type": "F", "labels": [], "functions": [], "features": [], "extensions": [], "sharedTransitions": [],
              "updateData": { "key": "update", "target": "$self", "triggerType": "Manual", "versionStrategy": "Minor", "labels": [] {{inputFormat}} },
              "states": [
                { "key": "ready", "type": "P", "transitions": [
                    { "key": "edit", "target": "done", "triggerType": "Manual", "versionStrategy": "Minor", "labels": [] } ] },
                { "key": "done", "type": "P", "transitions": [] } ],
              "startTransition": {"key": "start", "from": null, "target": "ready", "triggerType": "Manual", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [], "view": null} }
            """, Options)!;
    }

    private static TransitionInput Input(bool patchBody, bool patchMedia)
        => new("core", "flow") { JsonPatchBody = patchBody, JsonPatchMedia = patchMedia };

    [Theory]
    [InlineData("update", true, false)]
    [InlineData("update", true, true)]
    [InlineData("UPDATE", true, true)] // keys resolve OrdinalIgnoreCase, as every well-known key
    [InlineData("update-parent-data", true, false)] // the reserved alias
    [InlineData("edit", false, false)] // an ordinary envelope request
    public void ARequestTheTransitionTakes_Passes(string key, bool patchBody, bool patchMedia)
        => InstanceCommandAppService.RefuseJsonPatchRequest(Workflow(), key, Input(patchBody, patchMedia)).ShouldBeNull();

    [Fact]
    public void AnArrayBody_ForAMergeTransition_IsTheNonObjectRefusal()
    {
        var refused = InstanceCommandAppService.RefuseJsonPatchRequest(Workflow(), "edit", Input(patchBody: true, patchMedia: false));

        refused.ShouldNotBeNull();
        refused.Value.Code.ShouldBe(WorkflowErrorCodes.InstanceDataNotAnObject);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // an envelope object declared as json-patch+json
    public void TheJsonPatchMediaType_ForAMergeTransition_IsUnsupportedMedia(bool patchBody)
    {
        var refused = InstanceCommandAppService.RefuseJsonPatchRequest(Workflow(), "edit", Input(patchBody, patchMedia: true));

        refused.ShouldNotBeNull();
        refused.Value.Code.ShouldBe(WorkflowErrorCodes.JsonPatchMediaNotSupported);
    }

    [Fact]
    public void AMergeUpdateData_RefusesAPatch_LikeAnyMergeTransition()
    {
        var refused = InstanceCommandAppService.RefuseJsonPatchRequest(
            Workflow(jsonPatch: false), "update", Input(patchBody: true, patchMedia: false));

        refused.ShouldNotBeNull();
        refused.Value.Code.ShouldBe(WorkflowErrorCodes.InstanceDataNotAnObject);
    }
}
