using System;
using System.Linq;
using System.Text.Json;
using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.Validators;
using BBT.Workflow.Execution.Pipeline;
using Shouldly;
using Xunit;
using WorkflowDefinition = BBT.Workflow.Definitions.Workflow;

namespace BBT.Workflow.Domain.Tests.Definitions.SubProcessWake;

/// <summary>
/// vnext#1259 — <c>wakeOnSubProcessEnd</c>: a waiting state names the SubProcess child flows whose ends re-evaluate its
/// automatic transitions. Off unless declared; validated at publish.
/// </summary>
public class SubProcessWakeDefinitionTests
{
    private const string Member = "Workflow.States[waiting].WakeOnSubProcessEnd";

    [Fact]
    public void TheField_IsReadFromTheDefinition_AndScopesTheWakeToTheStateAndTheChildFlow()
    {
        var workflow = Parse("""["doc-upload", "kyc-flow"]""");

        var waiting = workflow.FindState("waiting")!;
        waiting.WakeOnSubProcessEnd.ShouldBe(["doc-upload", "kyc-flow"]);
        waiting.WakesOnSubProcessEnd("doc-upload").ShouldBeTrue();
        waiting.WakesOnSubProcessEnd("other-flow").ShouldBeFalse();
        waiting.WakesOnSubProcessEnd(null).ShouldBeFalse();
        workflow.FindState("start")!.WakeOnSubProcessEnd.ShouldBeEmpty();
        workflow.WakesOnSubProcessEnd("kyc-flow").ShouldBeTrue();
        workflow.WakesOnSubProcessEnd("other-flow").ShouldBeFalse();
        workflow.HasSubProcessWakeStates.ShouldBeTrue();
    }

    [Fact]
    public void Absent_IsTheDefault_NoStateWaits()
    {
        var workflow = Parse(keys: null);

        workflow.HasSubProcessWakeStates.ShouldBeFalse();
        workflow.WakesOnSubProcessEnd("doc-upload").ShouldBeFalse();
        Validate(workflow).ShouldNotContain(e => e.MemberNames.Contains(Member));
    }

    [Fact]
    public void AValidDeclaration_Passes()
    {
        Validate(Parse("""["doc-upload"]""")).ShouldNotContain(e => e.MemberNames.Contains(Member));
    }

    [Theory]
    [InlineData("""["doc-upload", " "]""", "blank key")]
    [InlineData("""["doc-upload", "doc-upload"]""", "more than once")]
    public void MalformedKeys_AreRefused(string keys, string message)
    {
        Validate(Parse(keys)).ShouldContain(e => e.MemberNames.Contains(Member) && e.ErrorMessage!.Contains(message));
    }

    [Fact]
    public void AStateWithoutAnAutomaticTransition_IsRefused_ItWouldWaitForNothing()
    {
        Validate(Parse("""["doc-upload"]""", withAutomaticTransition: false))
            .ShouldContain(e => e.MemberNames.Contains(Member) && e.ErrorMessage!.Contains("no automatic transition"));
    }

    [Fact]
    public void TheWakeProfile_ReRunsTheAutomaticStep_WithoutReArmingTimers()
    {
        var profile = PipelineExecutionProfile.ForSubProcessWake();

        profile.Name.ShouldBe("SubProcessWake");
        profile.ExcludedStepOrders.ShouldContain(LifecycleOrder.Schedule);
        profile.ExcludedStepOrders.ShouldNotContain(LifecycleOrder.ClearBusyOnResumeStep);
        profile.ExcludedStepOrders.ShouldNotContain(LifecycleOrder.Auto);
        profile.ExcludedStepOrders.ShouldNotContain(LifecycleOrder.Finalize);
    }

    private static System.Collections.Generic.IReadOnlyList<System.ComponentModel.DataAnnotations.ValidationResult> Validate(
        WorkflowDefinition workflow) => new WorkflowValidator().Validate(workflow).ValidationErrors.ToList();

    private static WorkflowDefinition Parse(string? keys, bool withAutomaticTransition = true)
    {
        var wake = keys is null ? string.Empty : $""" "wakeOnSubProcessEnd": {keys}, """;
        var transitions = withAutomaticTransition
            ? """
              [{ "key": "all-done", "target": "done", "triggerType": "automatic", "versionStrategy": "Minor",
                 "labels": [{"label": "All done", "language": "en"}],
                 "rule": { "location": "./src/AllDone.csx", "code": "cmV0dXJuIHRydWU7" } }]
              """
            : """
              [{ "key": "abort", "target": "done", "triggerType": "manual", "versionStrategy": "Minor",
                 "labels": [{"label": "Abort", "language": "en"}] }]
              """;
        var json = $$"""
        {
            "type": "F",
            "labels": [{"label": "Test", "language": "en"}],
            "startTransition": {
                "key": "start", "target": "start", "triggerType": "manual", "versionStrategy": "Minor",
                "labels": [{"label": "Start", "language": "en"}], "onExecutionTasks": []
            },
            "states": [
                { "key": "start", "stateType": "initial", "labels": [{"label": "Start", "language": "en"}] },
                { "key": "waiting", "stateType": "intermediate", {{wake}}
                  "labels": [{"label": "Waiting", "language": "en"}],
                  "transitions": {{transitions}} },
                { "key": "done", "stateType": "finish", "labels": [{"label": "Done", "language": "en"}] }
            ]
        }
        """;

        return JsonSerializer.Deserialize<WorkflowDefinition>(json, JsonSerializerConstants.JsonOptions)!;
    }
}
