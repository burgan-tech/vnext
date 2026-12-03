using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Results;
using BBT.Workflow.Authorization;
using BBT.Workflow.Contracts;
using BBT.Workflow.Definitions;
using BBT.Workflow.Instances;
using BBT.Workflow.Runtime;
using BBT.Workflow.Scripting;
using BBT.Workflow.Scripting.Caller;
using BBT.Workflow.Tasks.Coordinator;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Execution.Validation;

/// <summary>
/// vnext#1237: rule-based schema selection runs over the request as sent — before the declared <c>transientInput</c>
/// fields are taken out — so a rule's failure text could quote one. For a declaring transition the logged failure text is
/// withheld; for any other transition it is kept.
/// </summary>
public sealed class TransitionSchemaResolverTransientInputTests
{
    private const string Secret = "VALUE-1234";
    private const string Rule = """{ "location": "./a.csx", "code": "cmV0dXJuIHRydWU7" }""";
    private const string Schema = """{ "key": "s1", "domain": "d", "flow": "sys-schemas", "version": "1.0.0" }""";

    private readonly ITaskConditionService _conditionService = Substitute.For<ITaskConditionService>();
    private readonly ILogger<TransitionSchemaResolver> _logger = Substitute.For<ILogger<TransitionSchemaResolver>>();
    private readonly TransitionSchemaResolver _resolver;

    public TransitionSchemaResolverTransientInputTests()
    {
        var builder = Substitute.For<IScriptContextBuilder>();
        builder.WithWorkflow(Arg.Any<Definitions.Workflow?>()).Returns(builder);
        builder.WithInstance(Arg.Any<Instance?>()).Returns(builder);
        builder.WithRuntime(Arg.Any<IRuntimeInfoProvider>()).Returns(builder);
        builder.WithTransition(Arg.Any<string?>()).Returns(builder);
        builder.WithBody(Arg.Any<object?>()).Returns(builder);
        builder.WithHeaders(Arg.Any<System.Collections.Generic.Dictionary<string, string?>?>()).Returns(builder);
        builder.WithCaller(Arg.Any<ICallerAccessor?>()).Returns(builder);
        builder.BuildAsync(Arg.Any<CancellationToken>()).Returns(_ => new ScriptContext(NullLogger<ScriptContext>.Instance));
        var factory = Substitute.For<IScriptContextFactory>();
        factory.NewBuilder(Arg.Any<IInstanceRepository>()).Returns(builder);
        _logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        _conditionService
            .ExecuteConditionAsync(Arg.Any<ScriptCode>(), Arg.Any<ScriptContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<bool>.Fail(Error.Failure("script.boom", $"The input string '{Secret}' was not a number")));

        _resolver = new TransitionSchemaResolver(
            new ContractEntrySelector(_conditionService),
            factory,
            Substitute.For<IInstanceRepository>(),
            Substitute.For<IRuntimeInfoProvider>(),
            new CallerAccessorFactory(Substitute.For<ICallerRoleResolver>(), NullLogger<CallerAccessorFactory>.Instance),
            _logger);
    }

    [Fact]
    public async Task ARuleFailure_OfADeclaringTransition_IsLoggedWithheld()
    {
        var result = await _resolver.ResolveAsync(Workflow(), NewInstance(), Transition(declares: true), null);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.TransitionSchemaNotMatched);
        var logged = RuleFailureLog();
        logged.ShouldNotContain(Secret);
        logged.ShouldContain(TransientInputDiagnostics.WithheldText);
        logged.ShouldContain("s1", Case.Sensitive, "the transition and the entry stay named");
    }

    [Fact]
    public async Task ARuleFailure_OfAnOrdinaryTransition_KeepsItsText()
    {
        await _resolver.ResolveAsync(Workflow(), NewInstance(), Transition(declares: false), null);

        RuleFailureLog().ShouldContain(Secret);
    }

    private string RuleFailureLog()
        => _logger.ReceivedCalls()
            .Where(c => c.GetMethodInfo().Name == nameof(ILogger.Log))
            .Single(c => ((EventId)c.GetArguments()[1]!).Id == 10261)
            .GetArguments()[2]!.ToString()!;

    private static Transition Transition(bool declares)
    {
        var transient = declares ? """, "transientInput": ["password"]""" : string.Empty;
        return JsonSerializer.Deserialize<Transition>(
            $$"""{ "key": "t", "target": "x", "triggerType": 0, "versionStrategy": "Patch", "labels": [], "schemas": [ { "rule": {{Rule}}, "schema": {{Schema}} } ]{{transient}} }""",
            JsonSerializerConstants.JsonOptions)!;
    }

    private static Instance NewInstance() => Instance.Create(Guid.NewGuid(), "test-flow", "1.0.0", "test-key");

    private static Definitions.Workflow Workflow()
    {
        var workflow = Definitions.Workflow.Create();
        workflow.SetReference(new Reference("test-flow", "test-domain", "sys-flows", "1.0.0"));
        return workflow;
    }
}
