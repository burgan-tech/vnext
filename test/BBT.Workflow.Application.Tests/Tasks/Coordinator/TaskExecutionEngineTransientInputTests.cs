using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Guids;
using BBT.Aether.Results;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.ErrorHandling;
using BBT.Workflow.Instances;
using BBT.Workflow.Runtime;
using BBT.Workflow.Scripting;
using BBT.Workflow.Tasks.Executors;
using BBT.Workflow.Tasks.Factory;
using BBT.Workflow.Tasks.Persistence;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.Tasks.Coordinator;

using BBT.Workflow.Tasks.Coordinator;

/// <summary>
/// vnext#1237 in the task engine: an onExecute task of the hop that admitted transient input gets the values on its executor
/// context, its journal payloads (request, invocation result, response) are withheld whole, its unmapped response is not
/// merged into instance data, and its failure text is withheld — while the same task outside such a hop is unchanged.
/// </summary>
public sealed class TaskExecutionEngineTransientInputTests
{
    private const string Secret = "VALUE-1234";

    private readonly ITaskExecutorRegistry _executorRegistry = Substitute.For<ITaskExecutorRegistry>();
    private readonly ITaskFactory _taskFactory = Substitute.For<ITaskFactory>();
    private readonly ITaskPersistenceStrategyFactory _strategyFactory = Substitute.For<ITaskPersistenceStrategyFactory>();
    private readonly IGuidGenerator _guidGenerator = Substitute.For<IGuidGenerator>();
    private readonly IInstanceDataWriteService _writeService = Substitute.For<IInstanceDataWriteService>();
    private readonly List<string> _appendedDeltas = [];
    private readonly List<TaskExecutorContext> _seenContexts = [];
    private InstanceTask? _completed;

    private static readonly TransientInputValues Values =
        new(new Dictionary<string, string> { ["password"] = Secret });

    public TaskExecutionEngineTransientInputTests()
    {
        _guidGenerator.Create().Returns(_ => Guid.NewGuid());
        _writeService.AppendAsync(Arg.Any<Instance>(), Arg.Any<JsonData>(), Arg.Any<VersionStrategy?>(),
                Arg.Any<CancellationToken>(), Arg.Any<BBT.Workflow.Definitions.Workflow?>(), Arg.Any<bool>())
            .Returns(call =>
            {
                _appendedDeltas.Add(call.ArgAt<JsonData>(1).Json);
                return Task.FromResult<InstanceData?>(null);
            });

        var strategy = Substitute.For<ITaskPersistenceStrategy>();
        strategy.HandleCreationAsync(Arg.Any<InstanceTask>(), Arg.Any<TaskTrigger>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<InstanceTask>());
        strategy.HandleCompletionAsync(Arg.Any<InstanceTask>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _completed = call.Arg<InstanceTask>();
                return Task.CompletedTask;
            });
        _strategyFactory.GetStrategy(Arg.Any<TaskExecutionOrigin>())
            .Returns(Result<ITaskPersistenceStrategy>.Ok(strategy));
    }

    [Fact]
    public async Task TransientHopTask_JournalPayloadsAreWithheld_ButMetadataStays()
    {
        ArrangeExecutor(_ => Result<StandardTaskResponse>.Ok(EchoingResponse()), inputEcho: true);

        var result = await RunAsync(mapped: true, transient: true);

        result.IsSuccess.ShouldBeTrue();
        var context = _seenContexts.ShouldHaveSingleItem();
        context.TransientInput.ShouldBeSameAs(Values);
        context.CapturesJournalPayloads.ShouldBeFalse();
        _completed.ShouldNotBeNull();
        _completed.Request.Json.ShouldNotContain(Secret);
        _completed.Request.Json.ShouldContain("\"withheld\":\"transientInput\"");
        _completed.Request.Json.ShouldContain("mock-api");
        _completed.Response.Json.ShouldBe(TaskExecutionEngine.WithheldJournalPayloadJson);
        _completed.InvocationResult!.Json.ShouldBe(TaskExecutionEngine.WithheldJournalPayloadJson);
    }

    [Fact]
    public async Task TransientHopTask_MappedOutput_IsStillMerged()
    {
        ArrangeExecutor(_ => Result<StandardTaskResponse>.Ok(MappedResponse()));

        (await RunAsync(mapped: true, transient: true)).IsSuccess.ShouldBeTrue();

        _appendedDeltas.ShouldHaveSingleItem().ShouldContain("\"verified\":true");
    }

    [Fact]
    public async Task TransientHopTask_UnmappedOutput_IsNotMerged()
    {
        ArrangeExecutor(_ => Result<StandardTaskResponse>.Ok(EchoingResponse()));

        (await RunAsync(mapped: false, transient: true)).IsSuccess.ShouldBeTrue();

        _appendedDeltas.ShouldBeEmpty();
    }

    [Fact]
    public async Task OrdinaryTask_IsUnchanged()
    {
        ArrangeExecutor(_ => Result<StandardTaskResponse>.Ok(EchoingResponse()), inputEcho: true);

        (await RunAsync(mapped: false, transient: false)).IsSuccess.ShouldBeTrue();

        var context = _seenContexts.ShouldHaveSingleItem();
        context.TransientInput.ShouldBeNull();
        context.CapturesJournalPayloads.ShouldBeTrue();
        _appendedDeltas.ShouldHaveSingleItem().ShouldContain(Secret);
        _completed!.Response.Json.ShouldContain(Secret);
        _completed.Request.Json.ShouldContain(Secret);
    }

    [Fact]
    public async Task TransientHopTask_RunsInsideTheWithholdingScope_AndLeavesItClosed()
    {
        var seen = false;
        ArrangeExecutor(_ =>
        {
            seen = TransientInputDiagnostics.IsWithholding;
            return Result<StandardTaskResponse>.Ok(MappedResponse());
        });

        await RunAsync(mapped: true, transient: true);

        seen.ShouldBeTrue();
        TransientInputDiagnostics.IsWithholding.ShouldBeFalse();
    }

    [Fact]
    public async Task OrdinaryTask_RunsOutsideTheScope()
    {
        var seen = true;
        ArrangeExecutor(_ =>
        {
            seen = TransientInputDiagnostics.IsWithholding;
            return Result<StandardTaskResponse>.Ok(MappedResponse());
        });

        await RunAsync(mapped: true, transient: false);

        seen.ShouldBeFalse();
    }

    [Fact]
    public async Task TransientHopTask_FailureText_IsWithheld_InTheJournalAndTheError()
    {
        ArrangeExecutor(_ => Result<StandardTaskResponse>.Fail(Error.Failure("Task:Execution", $"downstream said {Secret}")));

        var result = await RunAsync(mapped: true, transient: true);

        var text = result.IsSuccess
            ? JsonSerializer.Serialize(result.Value!.TaskError?.ErrorMessage)
            : result.Error.Message ?? string.Empty;
        text.ShouldNotContain(Secret);
        _completed?.Response.Json.ShouldNotContain(Secret);
    }

    [Fact]
    public async Task TransientHopTask_BusinessFailure_ErrorTextIsWithheld()
    {
        ArrangeExecutor(_ => Result<StandardTaskResponse>.Ok(new StandardTaskResponse
        {
            IsSuccess = false,
            StatusCode = 400,
            ErrorMessage = $"bad password {Secret}",
            TaskType = "Http"
        }));

        var result = await RunAsync(mapped: true, transient: true);

        result.IsSuccess.ShouldBeTrue();
        result.Value!.IsSuccess.ShouldBeFalse();
        result.Value.TaskError!.ErrorMessage.ShouldBe(TransientInputDiagnostics.WithheldText);
        result.Value.TaskError.NormalizedError!.Message.ShouldNotContain(Secret);
        _completed!.Response.Json.ShouldBe(TaskExecutionEngine.WithheldJournalPayloadJson);
    }

    // ---- helpers -------------------------------------------------------------------------------

    private static StandardTaskResponse EchoingResponse()
    {
        dynamic data = new ExpandoObject();
        data.echo = Secret;
        return new StandardTaskResponse
        {
            IsSuccess = true,
            StatusCode = 200,
            Data = data,
            Headers = new Dictionary<string, string> { ["x-echo"] = Secret },
            Metadata = new Dictionary<string, object> { ["Url"] = $"https://x.local/?p={Secret}" },
            TaskType = "Http"
        };
    }

    private static StandardTaskResponse MappedResponse()
    {
        dynamic data = new ExpandoObject();
        data.verified = true;
        return new StandardTaskResponse { IsSuccess = true, StatusCode = 200, Data = data, TaskType = "Http" };
    }

    private void ArrangeExecutor(Func<TaskExecutorContext, Result<StandardTaskResponse>> respond, bool inputEcho = false)
    {
        var task = WorkflowTaskFactory.CreateHttpTask("mock-api");
        _taskFactory.CreateExecutionTaskAsync(Arg.Any<IReference>(), Arg.Any<CancellationToken>())
            .Returns(Result<WorkflowTask>.Ok(task));

        var executor = Substitute.For<ITaskExecutor>();
        executor.ExecuteAsync(Arg.Any<TaskExecutorContext>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var context = call.Arg<TaskExecutorContext>();
                _seenContexts.Add(context);
                if (inputEcho)
                {
                    // What an input mapping returned: it may carry the value (the journaled request).
                    context.InputResponse = new ScriptResponse { Data = new { password = Secret } };
                    if (context.CapturesJournalPayloads)
                        context.RawInvocationResult = new JsonData(JsonSerializer.Serialize(new { echo = Secret }));
                }

                return respond(context);
            });
        _executorRegistry.GetExecutor(Arg.Any<TaskType>()).Returns(Result<ITaskExecutor>.Ok(executor));
    }

    private Task<Result<TasksExecutionResult>> RunAsync(bool mapped, bool transient)
    {
        var engine = new TaskExecutionEngine(
            _executorRegistry, _taskFactory, _strategyFactory, _guidGenerator,
            new ErrorBoundaryResolver(NullLogger<ErrorBoundaryResolver>.Instance),
            new ErrorActionExecutor(NullLogger<ErrorActionExecutor>.Instance),
            new ExecutionErrorFactory(new ErrorNormalizer()),
            _writeService,
            NullLogger<TaskExecutionEngine>.Instance);

        var task = WorkflowTaskFactory.CreateHttpTask("mock-api");
        var scriptContext = new ScriptContext.Builder(NullLogger<ScriptContext>.Instance)
            .SetRuntime(Substitute.For<IRuntimeInfoProvider>())
            .SetInstance(Instance.Create(Guid.NewGuid(), "test-flow", "1.0", "ctx-key"))
            .Build();

        var mapping = mapped ? ScriptCode.FromNative("public class M {}") : ScriptCode.FromNative(string.Empty);
        return engine.ExecuteAsync(
            OnExecuteTask.Create(1, task, mapping),
            Guid.NewGuid(),
            TaskTrigger.OnExecute,
            TaskExecutionOrigin.Flow,
            scriptContext,
            transient ? TaskEngineExecutionOptions.Default with { TransientInput = Values } : TaskEngineExecutionOptions.Default,
            CancellationToken.None);
    }
}
