using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Guids;
using BBT.Aether.Results;
using BBT.Workflow.Definitions;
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
/// A task's data output is merged into the instance data, a JSON object. Before the write funnel refused non-objects, a
/// task (or its output mapping) that returned an array or a scalar replaced the whole document; with only the funnel's
/// refusal the throw escaped the engine, skipped the task's error boundary and left its journal row unfinished. The
/// engine now turns such an output into the task's own failure — journal row faulted, no append, error boundary in
/// charge — and treats a JSON null output as no output.
/// </summary>
public sealed class TaskExecutionEngineNonObjectOutputTests
{
    private readonly ITaskExecutorRegistry _executorRegistry = Substitute.For<ITaskExecutorRegistry>();
    private readonly ITaskFactory _taskFactory = Substitute.For<ITaskFactory>();
    private readonly ITaskPersistenceStrategyFactory _strategyFactory = Substitute.For<ITaskPersistenceStrategyFactory>();
    private readonly IGuidGenerator _guidGenerator = Substitute.For<IGuidGenerator>();
    private readonly IInstanceDataWriteService _writeService = Substitute.For<IInstanceDataWriteService>();
    private readonly ITaskPersistenceStrategy _strategy = Substitute.For<ITaskPersistenceStrategy>();
    private readonly List<InstanceTask> _completed = [];

    public TaskExecutionEngineNonObjectOutputTests()
    {
        _guidGenerator.Create().Returns(_ => Guid.NewGuid());
        _strategy.HandleCreationAsync(Arg.Any<InstanceTask>(), Arg.Any<TaskTrigger>(), Arg.Any<int>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<InstanceTask>());
        _strategy.HandleCompletionAsync(Arg.Any<InstanceTask>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _completed.Add(call.Arg<InstanceTask>());
                return Task.CompletedTask;
            });
        _strategyFactory.GetStrategy(Arg.Any<TaskExecutionOrigin>())
            .Returns(Result<ITaskPersistenceStrategy>.Ok(_strategy));
    }

    [Theory]
    [InlineData("[1, 2, 3]", "array")]
    [InlineData("\"text\"", "string")]
    [InlineData("12", "number")]
    [InlineData("true", "boolean")]
    public async Task ANonObjectOutput_FailsTheTask_WritesNothing_AndFaultsItsJournalRow(string output, string kind)
    {
        ArrangeExecutorReturning(JsonSerializer.Deserialize<JsonElement>(output));

        var result = await RunAsync();

        result.IsSuccess.ShouldBeTrue(); // a task failure is a value, not an engine error
        result.Value!.IsSuccess.ShouldBeFalse();
        result.Value.FailedTaskKeys.ShouldBe(["mock-api"]);
        result.Value.TaskError.ShouldNotBeNull();
        result.Value.TaskError.ErrorMessage.ShouldNotBeNull();
        result.Value.TaskError.ErrorMessage.ShouldContain($"returned a JSON {kind}");
        result.Value.TaskError.ErrorMessage.ShouldNotContain("text"); // the kind is named, never the value
        await _writeService.DidNotReceiveWithAnyArgs().AppendAsync(default!, default!, default, default, default, default);
        _completed.ShouldHaveSingleItem().Status.ShouldBe(BBT.Workflow.Definitions.TaskStatus.Faulted);
    }

    [Fact]
    public async Task ANullOutput_WritesNothing_AndTheTaskSucceeds()
    {
        ArrangeExecutorReturning(JsonSerializer.Deserialize<JsonElement>("null"));

        var result = await RunAsync();

        result.Value!.IsSuccess.ShouldBeTrue();
        await _writeService.DidNotReceiveWithAnyArgs().AppendAsync(default!, default!, default, default, default, default);
    }

    [Fact]
    public async Task AnObjectOutput_IsStillAppended()
    {
        ArrangeExecutorReturning(JsonSerializer.Deserialize<JsonElement>("""{ "score": 7 }"""));

        var result = await RunAsync();

        result.Value!.IsSuccess.ShouldBeTrue();
        await _writeService.ReceivedWithAnyArgs(1).AppendAsync(default!, default!, default, default, default, default);
    }

    [Fact]
    public async Task AFailedResponseWithANonObjectBody_KeepsItsOwnFailure_AndWritesNothing()
    {
        // An error body (e.g. a 503 answering a JSON array) is not this task's data: its status and category are what
        // error boundaries key on, so the failure stays the response's own, not "not an object".
        ArrangeExecutorReturning(JsonSerializer.Deserialize<JsonElement>("[\"upstream\", \"down\"]"), success: false, statusCode: 503);

        var result = await RunAsync();

        result.Value!.IsSuccess.ShouldBeFalse();
        result.Value.TaskError.ShouldNotBeNull();
        result.Value.TaskError.StatusCode.ShouldBe(503);
        (result.Value.TaskError.ErrorMessage ?? string.Empty).ShouldNotContain("returned a JSON");
        await _writeService.DidNotReceiveWithAnyArgs().AppendAsync(default!, default!, default, default, default, default);
    }

    [Theory]
    [InlineData("""{ "a": 1 }""", true, true, false)]
    [InlineData("""{ "a": 1 }""", false, true, false)]
    [InlineData("null", true, false, false)]
    [InlineData("[1]", true, false, true)]
    [InlineData("[1]", false, false, false)]
    [InlineData("\"x\"", true, false, true)]
    public void WritableOutput_WritesObjects_DropsNullAndFailedBodies_RefusesTheRest(
        string json, bool responseSucceeded, bool written, bool refused)
    {
        var delta = TaskExecutionEngine.WritableOutput(new BBT.Workflow.JsonData(json), responseSucceeded, "t", out var refusal);

        (delta is not null).ShouldBe(written);
        (refusal is not null).ShouldBe(refused);
    }

    [Fact]
    public void WritableOutput_NoOutput_IsNoOutput()
    {
        TaskExecutionEngine.WritableOutput(null, true, "t", out var refusal).ShouldBeNull();
        refusal.ShouldBeNull();
    }

    private void ArrangeExecutorReturning(object data, bool success = true, int statusCode = 200)
    {
        var task = WorkflowTaskFactory.CreateHttpTask("mock-api");
        _taskFactory.CreateExecutionTaskAsync(Arg.Any<IReference>(), Arg.Any<CancellationToken>())
            .Returns(Result<WorkflowTask>.Ok(task));

        var executor = Substitute.For<ITaskExecutor>();
        executor.ExecuteAsync(Arg.Any<TaskExecutorContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<StandardTaskResponse>.Ok(new StandardTaskResponse
            {
                IsSuccess = success,
                StatusCode = statusCode,
                Data = data,
                Headers = new Dictionary<string, string>(),
                Metadata = new Dictionary<string, object>(),
                TaskType = "Http"
            }));
        _executorRegistry.GetExecutor(Arg.Any<TaskType>()).Returns(Result<ITaskExecutor>.Ok(executor));
    }

    private Task<Result<TasksExecutionResult>> RunAsync()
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

        return engine.ExecuteAsync(
            OnExecuteTask.Create(1, task, ScriptCode.FromNative(string.Empty)),
            Guid.NewGuid(),
            TaskTrigger.OnExecute,
            TaskExecutionOrigin.Flow,
            scriptContext,
            CancellationToken.None);
    }
}
