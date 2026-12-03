using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.Transitions.Services;
using BBT.Workflow.Instances;
using BBT.Workflow.Runtime;
using BBT.Workflow.Scripting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.Execution.Transitions.Services;

/// <summary>
/// vnext#1237: the transition's own data mapping reads the transient values through <c>context.TransientInput</c>, and a
/// failure it produces while it can read them is withheld — the error message, the exception handed to the caller (incident
/// stack, log) — and is unchanged when there are no transient values.
/// </summary>
public sealed class TransitionDataMapperTransientInputTests
{
    private const string Secret = "VALUE-1234";

    private static readonly JsonSerializerOptions DefinitionJson =
        new() { PropertyNameCaseInsensitive = true, Converters = { new JsonStringEnumConverter() } };

    private readonly IScriptEngine _scriptEngine = Substitute.For<IScriptEngine>();
    private readonly IScriptContextFactory _scriptContextFactory = Substitute.For<IScriptContextFactory>();
    private readonly ScriptContext _scriptContext = new(Substitute.For<ILogger<ScriptContext>>());

    public TransitionDataMapperTransientInputTests()
    {
        var builder = Substitute.For<IScriptContextBuilder>();
        builder.WithRuntime(Arg.Any<IRuntimeInfoProvider>()).Returns(builder);
        builder.WithWorkflow(Arg.Any<Definitions.Workflow>()).Returns(builder);
        builder.WithInstance(Arg.Any<Instance>()).Returns(builder);
        builder.WithTransition(Arg.Any<Transition>()).Returns(builder);
        builder.WithBody(Arg.Any<object>()).Returns(builder);
        builder.WithHeaders(Arg.Any<Dictionary<string, string?>>()).Returns(builder);
        builder.BuildAsync(Arg.Any<CancellationToken>()).Returns(_scriptContext);
        _scriptContextFactory.NewBuilder(Arg.Any<IInstanceRepository>()).Returns(builder);
    }

    private TransitionDataMapper CreateMapper() =>
        new(_scriptEngine, _scriptContextFactory, Substitute.For<IInstanceRepository>(), Substitute.For<IRuntimeInfoProvider>());

    private static TransientInputValues Values() => new(new Dictionary<string, string> { ["password"] = Secret });

    [Fact]
    public async Task TheMapping_ReadsTheValues()
    {
        string? seen = null;
        var mapping = Substitute.For<ITransitionMapping>();
        mapping.Handler(Arg.Any<ScriptContext>()).ReturnsForAnyArgs(call =>
        {
            seen = call.Arg<ScriptContext>().TransientInput.GetString("password");
            return Task.FromResult<dynamic>(new { hashed = "h" });
        });
        _scriptEngine.CompileToInstanceAsync<ITransitionMapping>(Arg.Any<ScriptCode>()).ReturnsForAnyArgs(Task.FromResult(mapping));
        var (workflow, transition) = WorkflowWithMapping();

        var result = await CreateMapper().MapTransitionDataAsync(
            new { userName = "ali" }, transition, workflow, Instance.Create(Guid.NewGuid(), workflow.Key, "1.0.0"),
            transientInput: Values());

        result.IsSuccess.ShouldBeTrue();
        seen.ShouldBe(Secret);
    }

    [Fact]
    public async Task WithoutTheValues_TheMappingSeesNone()
    {
        string? seen = "unset";
        var mapping = Substitute.For<ITransitionMapping>();
        mapping.Handler(Arg.Any<ScriptContext>()).ReturnsForAnyArgs(call =>
        {
            seen = call.Arg<ScriptContext>().TransientInput.GetString("password");
            return Task.FromResult<dynamic>(new { mapped = true });
        });
        _scriptEngine.CompileToInstanceAsync<ITransitionMapping>(Arg.Any<ScriptCode>()).ReturnsForAnyArgs(Task.FromResult(mapping));
        var (workflow, transition) = WorkflowWithMapping();

        await CreateMapper().MapTransitionDataAsync(
            new { userName = "ali" }, transition, workflow, Instance.Create(Guid.NewGuid(), workflow.Key, "1.0.0"));

        seen.ShouldBeNull();
    }

    [Fact]
    public async Task AFailure_WhileTheValuesAreReadable_IsWithheld()
    {
        var thrown = new FormatException($"The input string '{Secret}' was not in a correct format.");
        var mapping = Substitute.For<ITransitionMapping>();
        mapping.Handler(Arg.Any<ScriptContext>()).ReturnsForAnyArgs<Task<dynamic>>(_ => throw thrown);
        _scriptEngine.CompileToInstanceAsync<ITransitionMapping>(Arg.Any<ScriptCode>()).ReturnsForAnyArgs(Task.FromResult(mapping));
        var (workflow, transition) = WorkflowWithMapping();
        Exception? received = null;

        var result = await CreateMapper().MapTransitionDataAsync(
            new { userName = "ali" }, transition, workflow, Instance.Create(Guid.NewGuid(), workflow.Key, "1.0.0"),
            onScriptFailure: ex => received = ex,
            transientInput: Values());

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.ExecutionStepFailed);
        result.Error.Message.ShouldNotBeNull().ShouldNotContain(Secret);
        result.Error.Message.ShouldContain(TransientInputDiagnostics.WithheldText);
        result.Error.Detail.ShouldBe(nameof(FormatException));
        var standIn = received.ShouldBeOfType<WithheldDiagnosticsException>();
        standIn.OriginalTypeName.ShouldBe(typeof(FormatException).FullName);
        standIn.ToString().ShouldNotContain(Secret);
        TransientInputDiagnostics.IsWithholding.ShouldBeFalse("the scope closes with the mapping");
    }

    [Fact]
    public async Task AFailure_WithoutTheValues_KeepsItsText()
    {
        var thrown = new FormatException($"bad {Secret}");
        var mapping = Substitute.For<ITransitionMapping>();
        mapping.Handler(Arg.Any<ScriptContext>()).ReturnsForAnyArgs<Task<dynamic>>(_ => throw thrown);
        _scriptEngine.CompileToInstanceAsync<ITransitionMapping>(Arg.Any<ScriptCode>()).ReturnsForAnyArgs(Task.FromResult(mapping));
        var (workflow, transition) = WorkflowWithMapping();
        Exception? received = null;

        var result = await CreateMapper().MapTransitionDataAsync(
            new { userName = "ali" }, transition, workflow, Instance.Create(Guid.NewGuid(), workflow.Key, "1.0.0"),
            onScriptFailure: ex => received = ex);

        result.Error.Message.ShouldNotBeNull().ShouldContain(Secret);
        received.ShouldBeSameAs(thrown);
    }

    private static (Definitions.Workflow Workflow, Transition Transition) WorkflowWithMapping()
    {
        const string json = """
        {
            "type": "F", "timeout": null, "labels": [], "functions": [], "features": [],
            "states": [
                { "key": "state1", "stateType": "Intermediate", "transitions": [
                    { "key": "tr1", "from": "state1", "target": "state2", "triggerType": "Manual", "versionStrategy": "Patch",
                      "transientInput": ["password"],
                      "mapping": { "location": "inline", "code": "dummy", "type": "L", "encoding": "NAT" } } ] },
                { "key": "state2", "stateType": "Intermediate", "transitions": [] }
            ],
            "sharedTransitions": [], "extensions": [],
            "startTransition": {"key": "start", "from": null, "target": "state1", "triggerType": "Manual", "versionStrategy": "Patch", "labels": [], "onExecutionTasks": [], "view": null}
        }
        """;
        var workflow = JsonSerializer.Deserialize<Definitions.Workflow>(json, DefinitionJson)!;
        workflow.SetReference(new Reference("mapping-flow", "test-domain", "sys-flows", "1.0.0"));
        return (workflow, workflow.GetState("state1").Value!.Transitions.First(t => t.Key == "tr1"));
    }
}
