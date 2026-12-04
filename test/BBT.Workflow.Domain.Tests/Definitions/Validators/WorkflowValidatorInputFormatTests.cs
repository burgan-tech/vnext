using System;
using System.Linq;
using System.Text.Json;
using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.Validators;
using Shouldly;
using Xunit;
using WorkflowDefinition = BBT.Workflow.Definitions.Workflow;

namespace BBT.Workflow.Domain.Tests.Definitions.Validators;

/// <summary>
/// vnext#1233: a transition's <c>inputFormat</c>. <c>json-patch</c> is published only on <c>updateData</c>, never beside a
/// mapping, with an optional <c>scope</c> in the stored key form.
/// </summary>
public sealed class WorkflowValidatorInputFormatTests
{
    private readonly WorkflowValidator validator = new();

    private const string JsonPatch = """{ "type": "json-patch" }""";

    [Fact]
    public void JsonPatch_OnUpdateData_IsPublished_AndRoundTrips()
    {
        var workflow = Workflow(updateDataExtra: """, "inputFormat": { "type": "json-patch", "scope": "/documents" }""");

        InputFormatErrors(workflow).ShouldBeEmpty();
        workflow.UpdateData!.TakesJsonPatch.ShouldBeTrue();
        workflow.UpdateData.InputFormat!.Scope.ShouldBe("/documents");

        var again = JsonSerializer.Deserialize<WorkflowDefinition>(
            JsonSerializer.Serialize(workflow, JsonSerializerConstants.JsonOptions), JsonSerializerConstants.JsonOptions)!;
        again.UpdateData!.TakesJsonPatch.ShouldBeTrue();
        again.UpdateData.InputFormat!.Scope.ShouldBe("/documents");
    }

    [Fact]
    public void NoInputFormat_IsTheMergeDefault()
    {
        var workflow = Workflow();

        InputFormatErrors(workflow).ShouldBeEmpty();
        workflow.UpdateData!.InputFormat.ShouldBeNull();
        workflow.UpdateData.TakesJsonPatch.ShouldBeFalse();
    }

    [Theory]
    [InlineData("start")]
    [InlineData("cancel")]
    [InlineData("exit")]
    [InlineData("shared")]
    [InlineData("state")]
    public void Merge_IsAllowedOnEveryTransition(string where)
    {
        var workflow = WorkflowWith(where, """{ "type": "merge" }""");

        InputFormatErrors(workflow).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("start", "Workflow.StartTransition.inputFormat.type")]
    [InlineData("cancel", "Workflow.Cancel.inputFormat.type")]
    [InlineData("exit", "Workflow.Exit.inputFormat.type")]
    [InlineData("shared", "Workflow.SharedTransitions[approve].inputFormat.type")]
    [InlineData("state", "Workflow.States[initial].Transitions[submit].inputFormat.type")]
    public void JsonPatch_OnAnyOtherTransition_IsRefused(string where, string member)
    {
        var error = InputFormatErrors(WorkflowWith(where, JsonPatch)).ShouldHaveSingleItem();

        error.ErrorMessage!.ShouldContain("only allowed on the updateData transition");
        error.MemberNames.ShouldBe([member]);
    }

    [Theory]
    [InlineData("JSON-PATCH")]
    [InlineData("json_patch")]
    [InlineData("merge-patch")]
    [InlineData("")]
    public void AnUnknownType_IsRefused(string type)
    {
        var workflow = Workflow(updateDataExtra: $$""", "inputFormat": { "type": "{{type}}" }""");

        var error = InputFormatErrors(workflow).ShouldHaveSingleItem();
        error.ErrorMessage!.ShouldContain("it must be 'merge' or 'json-patch'");
        error.MemberNames.ShouldBe(["Workflow.UpdateData.inputFormat.type"]);
    }

    [Fact]
    public void AScope_OnMerge_IsRefused()
    {
        var workflow = Workflow(updateDataExtra: """, "inputFormat": { "type": "merge", "scope": "/documents" }""");

        InputFormatErrors(workflow).ShouldHaveSingleItem().MemberNames.ShouldBe(["Workflow.UpdateData.inputFormat.scope"]);
    }

    [Fact]
    public void JsonPatch_BesideAMapping_IsRefused()
    {
        var workflow = Workflow(updateDataExtra:
            """, "inputFormat": { "type": "json-patch" }, "mapping": { "location": "./src/M.csx", "code": "cmV0dXJuIHRydWU7" }""");

        var error = InputFormatErrors(workflow).ShouldHaveSingleItem();
        error.ErrorMessage!.ShouldContain("cannot be mapped");
        error.MemberNames.ShouldBe(["Workflow.UpdateData.Mapping"]);
    }

    [Fact]
    public void JsonPatch_BesideAnOutputBlock_IsRefused()
    {
        var workflow = Workflow(updateDataExtra:
            """, "inputFormat": { "type": "json-patch" }, "output": { "select": "$.body", "into": "$.data" }""");

        InputFormatErrors(workflow).ShouldContain(e => e.MemberNames.Contains("Workflow.UpdateData.output"));
    }

    [Fact]
    public void JsonPatch_BesideATransitionSchema_IsPublished()
    {
        var workflow = Workflow(updateDataExtra:
            """, "inputFormat": { "type": "json-patch" }, "schema": { "key": "s", "domain": "d", "flow": "sys-schemas", "version": "1.0.0" }""");

        InputFormatErrors(workflow).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("documents")]
    [InlineData("")]
    [InlineData("/a~2")]
    [InlineData("/documents/-")]
    [InlineData("/Documents")]
    [InlineData("/profile/FirstName")]
    public void AnInvalidScope_IsRefused(string scope)
    {
        var workflow = Workflow(updateDataExtra: $$""", "inputFormat": { "type": "json-patch", "scope": "{{scope}}" }""");

        InputFormatErrors(workflow).ShouldHaveSingleItem().MemberNames.ShouldBe(["Workflow.UpdateData.inputFormat.scope"]);
    }

    [Theory]
    [InlineData("/documents")]
    [InlineData("/profile/addresses")]
    [InlineData("/a~1b")]
    [InlineData("/items/0")]
    public void AValidScope_IsPublished(string scope)
    {
        var workflow = Workflow(updateDataExtra: $$""", "inputFormat": { "type": "json-patch", "scope": "{{scope}}" }""");

        InputFormatErrors(workflow).ShouldBeEmpty();
    }

    private System.Collections.Generic.List<System.ComponentModel.DataAnnotations.ValidationResult> InputFormatErrors(
        WorkflowDefinition workflow)
        => validator.Validate(workflow).ValidationErrors
            .Where(e => e.MemberNames.Any(m => m.Contains("inputFormat", StringComparison.Ordinal)
                                               || m.EndsWith(".Mapping", StringComparison.Ordinal)
                                               || m.EndsWith(".output", StringComparison.Ordinal)))
            .ToList();

    private static WorkflowDefinition WorkflowWith(string where, string inputFormat)
    {
        var extra = $$""", "inputFormat": {{inputFormat}}""";
        return where switch
        {
            "start" => Workflow(startExtra: extra),
            "cancel" => Workflow(cancelExtra: extra),
            "exit" => Workflow(exitExtra: extra),
            "shared" => Workflow(sharedExtra: extra),
            "state" => Workflow(stateExtra: extra),
            _ => throw new ArgumentOutOfRangeException(nameof(where))
        };
    }

    private static WorkflowDefinition Workflow(
        string startExtra = "",
        string cancelExtra = "",
        string exitExtra = "",
        string updateDataExtra = "",
        string sharedExtra = "",
        string stateExtra = "")
    {
        var json = $$"""
        {
            "type": "F",
            "labels": [{"label": "Test", "language": "en"}],
            "states": [
                {
                    "key": "initial",
                    "stateType": "initial",
                    "labels": [{"label": "Initial", "language": "en"}],
                    "transitions": [
                        { "key": "submit", "target": "done", "triggerType": "manual",
                          "labels": [{"label": "Submit", "language": "en"}] {{stateExtra}} }
                    ]
                },
                {
                    "key": "done",
                    "stateType": "finish",
                    "labels": [{"label": "Done", "language": "en"}],
                    "transitions": []
                }
            ],
            "sharedTransitions": [
                { "key": "approve", "target": "done", "triggerType": "manual", "availableIn": ["initial"],
                  "labels": [{"label": "Approve", "language": "en"}] {{sharedExtra}} }
            ],
            "startTransition": {
                "key": "start", "target": "initial", "triggerType": "manual",
                "labels": [{"label": "Start", "language": "en"}] {{startExtra}}
            },
            "cancel": {
                "key": "cancel", "target": "done", "triggerType": "manual",
                "labels": [{"label": "Cancel", "language": "en"}] {{cancelExtra}}
            },
            "exit": {
                "key": "exit", "target": "done", "triggerType": "manual",
                "labels": [{"label": "Exit", "language": "en"}] {{exitExtra}}
            },
            "updateData": {
                "key": "update-data", "target": "$self", "triggerType": "manual",
                "labels": [{"label": "Update Data", "language": "en"}] {{updateDataExtra}}
            }
        }
        """;

        return JsonSerializer.Deserialize<WorkflowDefinition>(json, JsonSerializerConstants.JsonOptions)!;
    }
}
