using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using BBT.Workflow.Definitions;
using BBT.Workflow.Definitions.Validators;
using Shouldly;
using Xunit;
using WorkflowDefinition = BBT.Workflow.Definitions.Workflow;

namespace BBT.Workflow.Domain.Tests.Definitions.Validators;

/// <summary>
/// vnext#1237: <c>transientInput</c> is honoured only where the runtime can keep its promise — a manual (or start) transition
/// with a schema and <c>executionType: "S"</c>, declaring valid, distinct, non-nested object paths. Each test mutates a valid
/// flow and asserts the rule's error and member path.
/// </summary>
public class WorkflowValidatorTransientInputTests : DomainTestBase<DomainEntryPoint>
{
    private const string Marker = "transientInput";
    private readonly WorkflowValidator _validator = new();

    [Fact]
    public void ManualTransitionWithSchemaAndSync_IsValid()
    {
        Errors(Build()).ShouldBeEmpty();
    }

    [Fact]
    public void TheDeclarationIsReadFromTheDefinition()
    {
        var transition = Build().States.Single(s => s.Key == "form").Transitions.Single();
        transition.HasTransientInput.ShouldBeTrue();
        transition.TransientInput.ShouldBe(new[] { "password", "card.cvv" });
    }

    [Fact]
    public void WithoutTheDeclaration_NothingIsChecked()
    {
        Errors(Build(root =>
        {
            Login(root).Remove("transientInput");
            Login(root).Remove("executionType");
            Login(root).Remove("schema");
        })).ShouldBeEmpty();
    }

    [Fact]
    public void AnEmptyList_DeclaresNothing()
    {
        Errors(Build(root =>
        {
            Login(root)["transientInput"] = new JsonArray();
            Login(root).Remove("executionType");
        })).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("automatic")]
    [InlineData("scheduled")]
    [InlineData("event")]
    public void NonManualTransition_IsRefused(string triggerType)
    {
        var error = SingleError(Build(root => Login(root)["triggerType"] = triggerType));
        error.ErrorMessage.ShouldNotBeNull().ShouldContain("manual transition");
        error.MemberNames.ShouldContain("Workflow.States[form].Transitions[login].TransientInput");
    }

    [Fact]
    public void MissingExecutionType_IsRefused_EvenWhenTheFlowIsSync()
    {
        var error = SingleError(Build(root =>
        {
            Login(root).Remove("executionType");
            root["executionType"] = "S";
        }));
        error.ErrorMessage.ShouldNotBeNull().ShouldContain("executionType \"S\"");
        error.MemberNames.ShouldContain("Workflow.States[form].Transitions[login].ExecutionType");
    }

    [Fact]
    public void AsyncExecutionType_IsRefused()
    {
        var error = SingleError(Build(root => Login(root)["executionType"] = "A"));
        error.ErrorMessage.ShouldNotBeNull().ShouldContain("a queued request is stored with its body");
    }

    [Fact]
    public void MissingSchema_IsRefused()
    {
        var error = SingleError(Build(root => Login(root).Remove("schema")));
        error.ErrorMessage.ShouldNotBeNull().ShouldContain("requires a schema");
    }

    [Fact]
    public void RuleBasedSchemas_CountAsASchema()
    {
        Errors(Build(root =>
        {
            Login(root).Remove("schema");
            Login(root)["schemas"] = JsonNode.Parse("""
                [ { "schema": { "key": "login-input", "domain": "test-domain", "flow": "sys-schemas", "version": "1.0.0" } } ]
                """);
        })).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("a..b")]
    [InlineData("items[].pin")]
    [InlineData("card.*")]
    [InlineData(" password")]
    public void InvalidPath_IsRefused(string path)
    {
        var errors = Errors(Build(root => Login(root)["transientInput"] = new JsonArray(path)));
        errors.ShouldHaveSingleItem().MemberNames.ShouldContain("Workflow.States[form].Transitions[login].TransientInput");
    }

    [Theory]
    [InlineData("password", "password")]
    [InlineData("password", "Password")]
    public void RepeatedPath_IsRefused_IgnoringCase(string first, string second)
    {
        var error = SingleError(Build(root => Login(root)["transientInput"] = new JsonArray(first, second)));
        error.ErrorMessage.ShouldNotBeNull().ShouldContain("more than once");
    }

    [Theory]
    [InlineData("card", "card.cvv")]
    [InlineData("card.cvv", "card")]
    public void NestedPaths_AreRefused(string first, string second)
    {
        var error = SingleError(Build(root => Login(root)["transientInput"] = new JsonArray(first, second)));
        error.ErrorMessage.ShouldNotBeNull().ShouldContain("one path cannot be inside another");
    }

    [Fact]
    public void SiblingPathsWithACommonPrefixName_AreAccepted()
    {
        Errors(Build(root => Login(root)["transientInput"] = new JsonArray("card", "cards.cvv"))).ShouldBeEmpty();
    }

    [Fact]
    public void StartTransition_MayDeclareIt()
    {
        Errors(Build(root =>
        {
            var start = root["startTransition"]!.AsObject();
            start["transientInput"] = new JsonArray("otp");
            start["executionType"] = "S";
            start["schema"] = SchemaRef();
        })).ShouldBeEmpty();
    }

    [Fact]
    public void StartTransition_StillNeedsSyncAndASchema()
    {
        var errors = Errors(Build(root => root["startTransition"]!.AsObject()["transientInput"] = new JsonArray("otp")));
        errors.Count.ShouldBe(2);
        errors.ShouldContain(e => e.MemberNames.Contains("Workflow.StartTransition.ExecutionType"));
        errors.ShouldContain(e => e.MemberNames.Contains("Workflow.StartTransition.TransientInput"));
    }

    [Fact]
    public void SharedTransition_MayDeclareIt()
    {
        Errors(Build(root => root["sharedTransitions"] = JsonNode.Parse($$"""
            [ { "key": "relogin", "target": "done", "triggerType": "manual", "versionStrategy": "Minor",
                "availableIn": ["form"], "executionType": "S", "schema": {{SchemaRef().ToJsonString()}},
                "transientInput": ["password"], "labels": [{"label": "Relogin", "language": "en"}] } ]
            """))).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("cancel", "Cancel")]
    [InlineData("exit", "Exit")]
    [InlineData("updateData", "UpdateData")]
    public void ReservedTransitions_AreRefused(string name, string member)
    {
        var target = name == "updateData" ? "$self" : "done";
        var error = SingleError(Build(root => root[name] = JsonNode.Parse($$"""
            { "key": "{{name}}", "target": "{{target}}", "triggerType": "manual", "versionStrategy": "Minor",
              "executionType": "S", "schema": {{SchemaRef().ToJsonString()}}, "transientInput": ["password"],
              "labels": [{"label": "X", "language": "en"}] }
            """)));
        error.ErrorMessage.ShouldNotBeNull().ShouldContain("reserved");
        error.MemberNames.ShouldContain($"Workflow.{member}.TransientInput");
    }

    [Fact]
    public void SeveralViolations_AreAllReported()
    {
        var errors = Errors(Build(root =>
        {
            Login(root).Remove("executionType");
            Login(root).Remove("schema");
            Login(root)["transientInput"] = new JsonArray("a..b", "pin", "PIN");
        }));
        errors.Count.ShouldBe(4);
    }

    // ── helpers ─────────────────────────────────────────────────────────────

    private List<ValidationResult> Errors(WorkflowDefinition workflow)
        => _validator.Validate(workflow).ValidationErrors.Where(e => e.ErrorMessage!.Contains(Marker)).ToList();

    private ValidationResult SingleError(WorkflowDefinition workflow) => Errors(workflow).ShouldHaveSingleItem();

    private static JsonObject SchemaRef() => JsonNode.Parse("""
        { "key": "login-input", "domain": "test-domain", "flow": "sys-schemas", "version": "1.0.0" }
        """)!.AsObject();

    private static JsonObject Login(JsonObject root)
        => ((JsonArray)((JsonArray)root["states"]!).Select(s => s!.AsObject()).Single(s => (string?)s["key"] == "form")["transitions"]!)
            [0]!.AsObject();

    private static WorkflowDefinition Build(Action<JsonObject>? mutate = null)
    {
        var root = JsonNode.Parse($$"""
        {
            "type": "F",
            "labels": [{"label": "Test", "language": "en"}],
            "startTransition": {
                "key": "start", "target": "form", "triggerType": "manual", "versionStrategy": "Minor",
                "labels": [{"label": "Start", "language": "en"}]
            },
            "states": [
                { "key": "form", "stateType": "initial", "labels": [{"label": "Form", "language": "en"}],
                  "transitions": [ { "key": "login", "target": "done", "triggerType": "manual", "versionStrategy": "Minor",
                                     "executionType": "S", "schema": {{SchemaRef().ToJsonString()}},
                                     "transientInput": ["password", "card.cvv"],
                                     "labels": [{"label": "Login", "language": "en"}] } ] },
                { "key": "done", "stateType": "finish", "labels": [{"label": "Done", "language": "en"}] }
            ],
            "sharedTransitions": []
        }
        """)!.AsObject();
        mutate?.Invoke(root);
        var workflow = JsonSerializer.Deserialize<WorkflowDefinition>(root.ToJsonString(), JsonSerializerConstants.JsonOptions)!;
        workflow.SetReference(new Reference("test-flow", "test-domain", "sys-flows", "1.0.0"));
        return workflow;
    }
}
