using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.Results;
using BBT.Workflow.Definitions;
using BBT.Workflow.Execution;
using BBT.Workflow.Execution.Bindings;
using BBT.Workflow.Execution.Invokers;
using BBT.Workflow.Execution.Services;
using BBT.Workflow.Instances;
using BBT.Workflow.Runtime;
using BBT.Workflow.Scripting;
using BBT.Workflow.Tasks;
using BBT.Workflow.Tasks.Executors;
using BBT.Workflow.Tasks.Invocation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.Core;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Execution.TransientInputTests;

/// <summary>
/// vnext#1237, error-text origins (decision condition C-6): inside a hop that admitted transient input, the free text a task
/// executor logs, a pipeline step's unhandled exception, and the Execution host's invoker logs, invoker span status and
/// invoker failure result are withheld where they are produced — exception types, task keys and frames stay. Outside such a
/// hop (or an unflagged invocation) the same text is kept.
/// </summary>
[Collection("TracingDetailLevel")]
public sealed class TransientInputErrorOriginTests
{
    private const string Secret = "VALUE-1234";

    // ── orchestrator: a task executor's own failure log ─────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExecutorsFailureLog_IsWithheld_OnlyInsideTheHop(bool insideTheHop)
    {
        var logger = CapturingLogger<HttpTaskExecutor>();
        var executor = HttpExecutorFailingWith($"the partner refused {Secret}", logger);

        using (TransientInputDiagnostics.BeginIf(insideTheHop))
            await RunAsync(executor);

        var logged = string.Join("\n", Rendered(logger));
        logged.ShouldContain("call-partner", Case.Sensitive, "the task stays named");
        if (insideTheHop)
        {
            logged.ShouldNotContain(Secret);
            logged.ShouldContain(TransientInputDiagnostics.WithheldText);
        }
        else
        {
            logged.ShouldContain(Secret);
        }
    }

    // ── Execution host: invoker log, span status, failure result ────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheHttpInvokersFailureLog_WithholdsTheUrlAndTheError_ForAFlaggedInvocation(bool flagged)
    {
        var logger = CapturingLogger<HttpTaskInvoker>();
        var invoker = new HttpTaskInvoker(
            new ThrowingClientFactory(new HttpRequestException($"connection to h.local refused for {Secret}")), logger);
        var descriptor = new TaskDescriptor<HttpTaskBinding>
        {
            TaskType = TaskTypes.Http,
            TaskKey = $"verify-{Guid.NewGuid():N}",
            Binding = new HttpTaskBinding { Url = $"https://h.local/verify?otp={Secret}", Method = "POST" }
        };

        TaskInvocationResult result;
        using (TaskInvocationWithholding.BeginIf(flagged))
            result = await invoker.InvokeAsync(descriptor, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        var logged = string.Join("\n", Rendered(logger));
        if (flagged)
        {
            logged.ShouldNotContain(Secret);
            logged.ShouldContain("https://h.local/", Case.Sensitive, "the host stays, the path and query do not");
        }
        else
        {
            logged.ShouldContain(Secret);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheRegistrysSpanStatus_ForAFailedResult_IsWithheld_ForAFlaggedInvocation(bool flagged)
    {
        var key = $"failing-{Guid.NewGuid():N}";
        var invoker = Substitute.For<BBT.Workflow.Execution.Invokers.ITaskInvoker>();
        invoker.TaskType.Returns("Fake");
        invoker.InvokeAsync(Arg.Any<string?>(), Arg.Any<JsonElement>(), Arg.Any<CancellationToken>())
            .Returns(TaskInvocationResult.Failure($"downstream said {Secret}"));
        var registry = new TaskInvokerRegistry([invoker], NullLogger<TaskInvokerRegistry>.Instance);
        using var spans = new SpanCapture(InvokerActivityHelper.ActivitySource.Name);

        using (TaskInvocationWithholding.BeginIf(flagged))
            (await registry.InvokeAsync(Envelope(key), CancellationToken.None)).IsSuccess.ShouldBeFalse();

        var span = spans.Single(key);
        span.Status.ShouldBe(ActivityStatusCode.Error);
        if (flagged)
            span.StatusDescription.ShouldBe(TaskInvocationWithholding.WithheldText);
        else
            span.StatusDescription.ShouldNotBeNull().ShouldContain(Secret);
    }

    [Fact]
    public async Task TheRegistrysCatch_ForAFlaggedInvocation_ReturnsAndLogsNoMessage()
    {
        var key = $"throwing-{Guid.NewGuid():N}";
        var invoker = Substitute.For<BBT.Workflow.Execution.Invokers.ITaskInvoker>();
        invoker.TaskType.Returns("Fake");
        invoker.InvokeAsync(Arg.Any<string?>(), Arg.Any<JsonElement>(), Arg.Any<CancellationToken>())
            .Returns<Task<TaskInvocationResult>>(_ => throw new FormatException($"'{Secret}' is not a number"));
        var logger = CapturingLogger<TaskInvokerRegistry>();
        var registry = new TaskInvokerRegistry([invoker], logger);

        TaskInvocationResult result;
        using (TaskInvocationWithholding.BeginIf(true))
            result = await registry.InvokeAsync(Envelope(key), CancellationToken.None);

        result.ErrorMessage.ShouldBe(TaskInvocationWithholding.WithheldText);
        string.Join("\n", Rendered(logger)).ShouldNotContain(Secret);
        var logged = Exceptions(logger).OfType<WithheldInvocationException>().ShouldHaveSingleItem();
        logged.OriginalTypeName.ShouldBe(typeof(FormatException).FullName);
        logged.ToString().ShouldNotContain(Secret);
    }

    // ── one representative per remaining origin family ──────────────────────────────────────────

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, "ExternalHttp")]
    [InlineData(false, "ExternalHttp")]
    public async Task ALocalHttpInvokersFailureLog_WithholdsTheUrlAndTheError_InsideTheHop(bool insideTheHop, string? label)
    {
        var logger = CapturingLogger<BBT.Workflow.Tasks.Invocation.Local.LocalHttpTaskInvoker>();
        var invoker = new BBT.Workflow.Tasks.Invocation.Local.LocalHttpTaskInvoker(
            new ThrowingClientFactory(new HttpRequestException($"connection refused for {Secret}")), logger);
        var binding = new HttpTaskBinding
        {
            Url = $"https://h.local/verify/{Secret}?otp={Secret}", Method = "POST", TimeoutSeconds = 5, ValidateSSL = false
        };

        BBT.Workflow.Tasks.TaskInvocationResult result;
        using (TransientInputDiagnostics.BeginIf(insideTheHop))
            result = label is null
                ? await invoker.InvokeAsync("verify", JsonSerializer.SerializeToElement(binding), traceContext: null)
                : await invoker.InvokeAsync("verify", binding, traceContext: null, label);

        result.IsSuccess.ShouldBeFalse();
        var logged = string.Join("\n", Rendered(logger));
        logged.ShouldContain("verify", Case.Sensitive, "the task stays named");
        if (insideTheHop)
        {
            logged.ShouldNotContain(Secret, Case.Sensitive, "neither the URL path/query nor the error text");
            logged.ShouldContain("https://h.local/", Case.Sensitive, "scheme and authority stay");
        }
        else
        {
            logged.ShouldContain(Secret);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AScriptEvaluatorsFailure_IsWithheld_InsideTheHop(bool insideTheHop)
    {
        var logger = CapturingLogger<BBT.Workflow.Tasks.Evaluators.DynamicExpressoConditionEvaluator>();
        var evaluator = new BBT.Workflow.Tasks.Evaluators.DynamicExpressoConditionEvaluator(logger);
        var script = ScriptCode.FromNative(
            "double.Parse(context.Body[\"pin\"].ToString()) > 0", BBT.Workflow.Scripting.Rules.ConditionScriptLocations.DynamicExpresso);
        var context = new ScriptContext.Builder(NullLogger<ScriptContext>.Instance)
            .SetBody(new Dictionary<string, object> { ["pin"] = Secret })
            .Build();

        Result<bool> result;
        using (TransientInputDiagnostics.BeginIf(insideTheHop))
            result = await evaluator.EvaluateAsync(script, context, CancellationToken.None);

        result.IsSuccess.ShouldBeFalse();
        var text = string.Join("\n", Rendered(logger)) + "\n" + result.Error.Message;
        if (insideTheHop)
            text.ShouldNotContain(Secret);
        else
            text.ShouldContain(Secret, Case.Sensitive, "positive control: the failure quotes the value");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATriggerExecutorsLocalFailureLog_IsWithheld_InsideTheHop(bool insideTheHop)
    {
        var logger = CapturingLogger<GetInstancesTaskExecutor>();
        var gateway = Substitute.For<BBT.Workflow.Gateway.IInstanceQueryGateway>();
        gateway.GetInstanceListAsync(Arg.Any<GetInstanceListInput>(), Arg.Any<CancellationToken>())
            .ReturnsForAnyArgs<Task<Result<InstanceListWithGroupsResponse<GetInstanceOutput>>>>(_ => throw new InvalidOperationException($"no index for {Secret}"));
        var runtime = Substitute.For<IRuntimeInfoProvider>();
        runtime.Domain.Returns("test-domain");
        var executor = new GetInstancesTaskExecutor(
            Substitute.For<IScriptEngine>(), runtime, Substitute.For<IRemoteInvokerService>(), gateway,
            Substitute.For<BBT.Workflow.Discovery.IDomainDiscoveryResolver>(), Substitute.For<BBT.Aether.Users.ICurrentUser>(),
            logger);
        var task = WorkflowTaskFactory.CreateGetInstancesTask(domain: "test-domain", flow: "test-flow");
        var scriptContext = new ScriptContext.Builder(NullLogger<ScriptContext>.Instance)
            .SetRuntime(runtime)
            .SetInstance(Instance.Create(Guid.NewGuid(), "test-flow", "1.0", "ctx-key"))
            .Build();
        var context = new TaskExecutorContext(
            task, OnExecuteTask.Create(1, task, ScriptCode.FromNative(string.Empty)), scriptContext, null,
            TaskTrigger.OnExecute, TaskExecutionOrigin.Flow);

        using (TransientInputDiagnostics.BeginIf(insideTheHop))
            await executor.ExecuteAsync(context, CancellationToken.None);

        var logged = string.Join("\n", Rendered(logger));
        if (insideTheHop)
            logged.ShouldNotContain(Secret);
        else
            logged.ShouldContain(Secret, Case.Sensitive, "positive control: the local failure is logged with its text");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExecutionHostRemoteInvokersFailure_IsWithheld_ForAFlaggedInvocation(bool flagged)
    {
        var logger = CapturingLogger<SubProcessRemoteInvoker>();
        var failing = new ThrowingClientFactory(new HttpRequestException($"connection refused for {Secret}"));
        var invoker = new SubProcessRemoteInvoker(
            new DaprServiceInvocationClient(failing.CreateClient("dapr")),
            failing,
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [VNextAppIds.ConfigKeys.AppDomain] = "core" })
                .Build(),
            logger);

        TaskInvocationResult result;
        using (TaskInvocationWithholding.BeginIf(flagged))
            result = await invoker.InvokeAsync(new TaskDescriptor<SubProcessBinding>
            {
                TaskType = TaskTypes.SubProcess,
                TaskKey = "sub",
                Binding = new SubProcessBinding
                {
                    Domain = "partner", Workflow = "flow", Version = "1", InstanceId = Guid.NewGuid(),
                    BaseUrl = "https://partner.local", UseDapr = false
                }
            });

        result.IsSuccess.ShouldBeFalse();
        var logged = string.Join("\n", Rendered(logger)) + "\n" + string.Join("\n", Exceptions(logger).Select(e => e?.ToString()));
        if (flagged)
        {
            result.ErrorMessage.ShouldBe(TaskInvocationWithholding.WithheldText);
            logged.ShouldNotContain(Secret);
        }
        else
        {
            result.ErrorMessage.ShouldNotBeNull().ShouldContain(Secret);
            logged.ShouldContain(Secret);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheDaprHttpEndpointInvoker_WithholdsThePathInItsLogAndMetricLabel_ForAFlaggedInvocation(bool flagged)
    {
        var logger = CapturingLogger<DaprHttpEndpointTaskInvoker>();
        var metrics = Substitute.For<BBT.Workflow.Execution.Metrics.ITaskMetrics>();
        var failing = new ThrowingClientFactory(new HttpRequestException($"endpoint refused {Secret}"));
        var invoker = new DaprHttpEndpointTaskInvoker(
            new DaprServiceInvocationClient(failing.CreateClient("dapr")), logger, metrics);

        TaskInvocationResult result;
        using (TaskInvocationWithholding.BeginIf(flagged))
            result = await invoker.InvokeAsync(new TaskDescriptor<DaprHttpEndpointBinding>
            {
                TaskType = TaskTypes.DaprHttpEndpoint,
                TaskKey = "endpoint",
                Binding = new DaprHttpEndpointBinding { EndpointName = "partner-api", Path = $"verify/{Secret}", Method = "POST" }
            });

        result.IsSuccess.ShouldBeFalse();
        var label = metrics.ReceivedCalls().Single(c => c.GetMethodInfo().Name == "RecordDaprServiceInvocation").GetArguments()[1]!.ToString()!;
        var logged = string.Join("\n", Rendered(logger)) + "\n" + string.Join("\n", Exceptions(logger).Select(e => e?.ToString()));
        if (flagged)
        {
            label.ShouldNotContain(Secret, Case.Sensitive, "a metric label is stored by the metrics backend");
            logged.ShouldNotContain(Secret);
            result.ErrorMessage.ShouldBe(TaskInvocationWithholding.WithheldText);
        }
        else
        {
            label.ShouldContain(Secret);
            logged.ShouldContain(Secret);
        }
    }

    [Fact]
    public void BothHostsWithholdWithTheSameText_AndTheSameUrlReduction()
    {
        // The orchestrator (Domain) and the Execution host (Execution.Abstractions) cannot share a type; the rendering must
        // not drift between them, or an alert keyed to the text matches only one host.
        TaskInvocationWithholding.WithheldText.ShouldBe(TransientInputDiagnostics.WithheldText);
        const string url = "https://h.local:8443/a/b?c=d";
        string? remote;
        using (TaskInvocationWithholding.BeginIf(true))
            remote = TaskInvocationWithholding.Url(url);
        remote.ShouldBe(TransientInputDiagnostics.WithholdUrl(url));
        using (TaskInvocationWithholding.BeginIf(true))
            TaskInvocationWithholding.Url("not a url").ShouldBe(TransientInputDiagnostics.WithholdUrl("not a url"));
    }

    [Fact]
    public void TheExecutionStandIn_KeepsTypesAndFrames_AndNoMessage()
    {
        Exception thrown;
        try
        {
            throw new InvalidOperationException($"outer {Secret}", new FormatException($"inner {Secret}"));
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        Exception? standIn;
        using (TaskInvocationWithholding.BeginIf(true))
            standIn = TaskInvocationWithholding.Exception(thrown);

        var withheld = standIn.ShouldBeOfType<WithheldInvocationException>();
        withheld.OriginalTypeName.ShouldBe(typeof(InvalidOperationException).FullName);
        withheld.Message.ShouldNotContain(Secret);
        var rendered = withheld.ToString();
        rendered.ShouldNotContain(Secret);
        rendered.ShouldContain(typeof(FormatException).FullName!, Case.Sensitive, "inner types stay");
        rendered.ShouldContain(nameof(TheExecutionStandIn_KeepsTypesAndFrames_AndNoMessage), Case.Sensitive, "frames stay");
        withheld.StackTrace.ShouldBe(thrown.StackTrace);
        using (TaskInvocationWithholding.BeginIf(true))
            TaskInvocationWithholding.Exception(withheld).ShouldBeSameAs(withheld, "never wrapped twice");
        TaskInvocationWithholding.Exception(thrown).ShouldBeSameAs(thrown, "unchanged outside a flagged invocation");
        TaskInvocationWithholding.Exception(null).ShouldBeNull();
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────────

    private static ILogger<T> CapturingLogger<T>()
    {
        var logger = Substitute.For<ILogger<T>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        return logger;
    }

    private static IEnumerable<ICall> LogCalls(object logger)
        => ((ILogger)logger).ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(ILogger.Log));

    private static IEnumerable<string> Rendered(object logger)
        => LogCalls(logger).Select(c => c.GetArguments()[2]?.ToString() ?? string.Empty);

    private static IEnumerable<Exception?> Exceptions(object logger)
        => LogCalls(logger).Select(c => c.GetArguments()[3] as Exception);

    private static TaskEnvelope Envelope(string key) => new()
    {
        TaskType = "Fake",
        TaskKey = key,
        Binding = JsonSerializer.SerializeToElement(new { })
    };

    private static HttpTaskExecutor HttpExecutorFailingWith(string message, ILogger<HttpTaskExecutor> logger)
    {
        var remote = Substitute.For<IRemoteInvokerService>();
        remote.CreateTraceContext(Arg.Any<ScriptContext>()).Returns(new BBT.Workflow.Tasks.TaskTraceContext());
        remote.InvokeAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<BBT.Workflow.Tasks.TaskEnvelope>(),
                Arg.Any<BBT.Workflow.Tasks.TaskTraceContext>(), Arg.Any<CancellationToken>())
            .Returns(Result<BBT.Workflow.Tasks.TaskInvocationResult>.Fail(Error.Failure("Task:Remote", message)));
        var router = Substitute.For<ITaskInvocationRouter>();
        router.Resolve(Arg.Any<WorkflowTask>(), TaskTypes.Http).Returns(new TaskInvocationDecision(ExecutionMode.Remote, "test"));
        var dispatcher = new TaskInvocationDispatcher(
            router, Substitute.For<ILocalTaskInvokerRegistry>(), remote,
            Options.Create(new TaskInvocationOptions()), NullLogger<TaskInvocationDispatcher>.Instance);
        return new HttpTaskExecutor(remote, Substitute.For<IScriptEngine>(), dispatcher, logger);
    }

    private static Task<Result<StandardTaskResponse>> RunAsync(HttpTaskExecutor executor)
    {
        var task = WorkflowTaskFactory.CreateHttpTask("call-partner");
        var scriptContext = new ScriptContext.Builder(NullLogger<ScriptContext>.Instance)
            .SetRuntime(Substitute.For<IRuntimeInfoProvider>())
            .SetInstance(Instance.Create(Guid.NewGuid(), "test-flow", "1.0", "ctx-key"))
            .Build();
        var onExecute = OnExecuteTask.Create(1, task, ScriptCode.FromNative(string.Empty));
        return executor.ExecuteAsync(
            new TaskExecutorContext(task, onExecute, scriptContext, null, TaskTrigger.OnExecute, TaskExecutionOrigin.Flow),
            CancellationToken.None);
    }

    private sealed class ThrowingClientFactory(Exception exception) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new ThrowingHandler(exception));

        private sealed class ThrowingHandler(Exception exception) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromException<HttpResponseMessage>(exception);
        }
    }

    private sealed class SpanCapture : IDisposable
    {
        private readonly ActivityListener _listener;
        private readonly List<Activity> _stopped = [];

        public SpanCapture(string sourceName)
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = s => s.Name == sourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = a => { lock (_stopped) _stopped.Add(a); }
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public Activity Single(string taskKey)
        {
            lock (_stopped)
                return _stopped.Single(a => Equals(a.GetTagItem("vnext.task.key"), taskKey));
        }

        public void Dispose() => _listener.Dispose();
    }
}
