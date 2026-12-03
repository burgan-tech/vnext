using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using BBT.Workflow.Execution;
using BBT.Workflow.Instances;
using BBT.Workflow.Logging;
using BBT.Workflow.Scripting;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Domain.Tests.Execution.TransientInput;

/// <summary>
/// vnext#1237: inside the hop that admitted transient input, free error text is withheld where it is produced — messages
/// replaced, stack traces reduced to types and frames — and nothing is withheld outside it.
/// </summary>
public class TransientInputDiagnosticsTests
{
    private const string Secret = "VALUE-1234";

    private static Exception Thrown()
    {
        try
        {
            try
            {
                _ = int.Parse("x" + Secret);
            }
            catch (FormatException inner)
            {
                throw new InvalidOperationException($"mapping failed for {Secret}", inner);
            }
        }
        catch (Exception ex)
        {
            return ex;
        }

        throw new InvalidOperationException("unreachable");
    }

    [Fact]
    public void OutsideTheScope_NothingIsWithheld()
    {
        TransientInputDiagnostics.IsWithholding.ShouldBeFalse();
        TransientInputDiagnostics.Text($"bad {Secret}").ShouldBe($"bad {Secret}");
        TransientInputDiagnostics.StackTrace($"System.X: {Secret}").ShouldBe($"System.X: {Secret}");
        var ex = Thrown();
        TransientInputDiagnostics.Exception(ex).ShouldBeSameAs(ex);
        TransientInputDiagnostics.Url($"https://h/x?otp={Secret}").ShouldBe($"https://h/x?otp={Secret}");
    }

    [Fact]
    public void InsideTheScope_TextIsWithheld()
    {
        using var scope = TransientInputDiagnostics.Begin();
        TransientInputDiagnostics.IsWithholding.ShouldBeTrue();
        TransientInputDiagnostics.Text($"bad {Secret}").ShouldBe(TransientInputDiagnostics.WithheldText);
        TransientInputDiagnostics.Text(null).ShouldBeNull();
        TransientInputDiagnostics.Text(string.Empty).ShouldBe(string.Empty);
    }

    [Fact]
    public void InsideTheScope_AUrlKeepsSchemeAndAuthorityOnly()
    {
        using var scope = TransientInputDiagnostics.Begin();
        var url = TransientInputDiagnostics.Url($"https://api.example.com:8443/verify/{Secret}?otp={Secret}");
        url.ShouldBe($"https://api.example.com:8443/{TransientInputDiagnostics.WithheldText}");
        TransientInputDiagnostics.Url($"not a url {Secret}").ShouldBe(TransientInputDiagnostics.WithheldText);
        TransientInputDiagnostics.Url(null).ShouldBeNull();
    }

    [Fact]
    public void InsideTheScope_AStackTraceKeepsTypesAndFrames()
    {
        var rendered = Thrown().ToString();
        rendered.ShouldContain(Secret);

        using var scope = TransientInputDiagnostics.Begin();
        var sanitized = TransientInputDiagnostics.StackTrace(rendered)!;

        sanitized.ShouldNotContain(Secret);
        sanitized.ShouldContain("System.InvalidOperationException: " + TransientInputDiagnostics.WithheldText);
        sanitized.ShouldContain("System.FormatException: " + TransientInputDiagnostics.WithheldText);
        sanitized.ShouldContain(" at ");
        sanitized.ShouldContain(nameof(TransientInputDiagnosticsTests));
    }

    [Fact]
    public void InsideTheScope_AnExceptionBecomesAStandIn()
    {
        var original = Thrown();
        using var scope = TransientInputDiagnostics.Begin();

        var standIn = TransientInputDiagnostics.Exception(original).ShouldBeOfType<WithheldDiagnosticsException>();

        standIn.OriginalTypeName.ShouldBe(typeof(InvalidOperationException).FullName);
        standIn.Message.ShouldNotContain(Secret);
        standIn.ToString().ShouldNotContain(Secret);
        standIn.ToString().ShouldContain("System.FormatException");
        standIn.StackTrace.ShouldBe(original.StackTrace);
        TransientInputDiagnostics.Exception(standIn).ShouldBeSameAs(standIn);
        TransientInputDiagnostics.Exception(null).ShouldBeNull();
    }

    [Fact]
    public void BeginIf_False_IsANoOp_AndScopesRestoreOnDispose()
    {
        using (TransientInputDiagnostics.BeginIf(false))
            TransientInputDiagnostics.IsWithholding.ShouldBeFalse();

        using (TransientInputDiagnostics.Begin())
        {
            using (TransientInputDiagnostics.BeginIf(false))
                TransientInputDiagnostics.IsWithholding.ShouldBeTrue("a no-op scope leaves an open one open");
            TransientInputDiagnostics.IsWithholding.ShouldBeTrue();
        }

        TransientInputDiagnostics.IsWithholding.ShouldBeFalse();
    }

    [Fact]
    public void DisposingTwice_IsHarmless()
    {
        var scope = TransientInputDiagnostics.Begin();
        scope.Dispose();
        using (TransientInputDiagnostics.Begin())
        {
            scope.Dispose();
            TransientInputDiagnostics.IsWithholding.ShouldBeTrue();
        }
    }

    [Fact]
    public async Task TheScopeFlowsIntoAwaitedWork_ButNotBackToTheCaller()
    {
        async Task<bool> OpenInside()
        {
            TransientInputDiagnostics.Begin();
            await Task.Yield();
            return TransientInputDiagnostics.IsWithholding;
        }

        (await OpenInside()).ShouldBeTrue();
        TransientInputDiagnostics.IsWithholding.ShouldBeFalse();

        using (TransientInputDiagnostics.Begin())
            (await Task.Run(() => TransientInputDiagnostics.IsWithholding)).ShouldBeTrue();
    }

    [Fact]
    public void EnterHop_WithholdsWhileOpen_AndDropsTheValuesOnDispose()
    {
        var values = new TransientInputValues(new Dictionary<string, string> { ["password"] = Secret });

        using (TransientInputDiagnostics.EnterHop(values))
            TransientInputDiagnostics.IsWithholding.ShouldBeTrue();

        TransientInputDiagnostics.IsWithholding.ShouldBeFalse();
        values.Count.ShouldBe(0);
    }

    [Fact]
    public void EnterHop_WithoutValues_IsANoOp()
    {
        using (TransientInputDiagnostics.EnterHop(null))
            TransientInputDiagnostics.IsWithholding.ShouldBeFalse();
    }

    [Fact]
    public void IncidentFactory_WithholdsMessageAndStackTrace_InsideTheScope()
    {
        var rendered = Thrown().ToString();
        InstanceIncident incident;
        using (TransientInputDiagnostics.Begin())
        {
            incident = InstanceIncidentFactory.Create(
                "s", "login", "verify", $"mapping failed for {Secret}", "Task:Script:verify", "Task",
                statusCode: 500, stackTrace: rendered);
        }

        incident.Message.ShouldBe(TransientInputDiagnostics.WithheldText);
        incident.StackTrace.ShouldNotBeNull();
        incident.StackTrace!.ShouldNotContain(Secret);
        incident.StackTrace.ShouldContain("System.InvalidOperationException");
        incident.ErrorCode.ShouldBe("Task:Script:verify");
        incident.Task.ShouldBe("verify");
        incident.StatusCode.ShouldBe(500);
    }

    [Fact]
    public void IncidentFactory_KeepsTheText_OutsideTheScope()
    {
        var incident = InstanceIncidentFactory.Create("s", "t", null, $"failed {Secret}", "X", "Pipeline", stackTrace: Secret);
        incident.Message.ShouldBe($"failed {Secret}");
        incident.StackTrace.ShouldBe(Secret);
    }

    [Fact]
    public void SpanHelpers_WithholdStatusAndExceptionText_InsideTheScope()
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = _ => true,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        using var source = new ActivitySource("transient-input-tests");

        using var a = source.StartActivity("a")!;
        using var b = source.StartActivity("b")!;
        using var c = source.StartActivity("c")!;
        using (TransientInputDiagnostics.Begin())
        {
            a.SetError(Thrown(), $"desc {Secret}");
            b.SetError($"message {Secret}", "Type", "Code");
            c.SetResultError("Code", $"result {Secret}");
        }

        foreach (var activity in new[] { a, b, c })
            activity.StatusDescription.ShouldBe(TransientInputDiagnostics.WithheldText);
        var exceptionEvent = a.Events.Single(e => e.Name == "exception");
        string.Join(" ", exceptionEvent.Tags.Select(t => t.Value?.ToString())).ShouldNotContain(Secret);
        a.GetTagItem(TelemetryConstants.TagNames.ErrorType).ShouldBe(typeof(InvalidOperationException).FullName);
    }

    [Fact]
    public void ScriptContext_SeesEmptyTransientInput_UntilBound_AndBranchesCopyTheBinding()
    {
        var values = new TransientInputValues(new Dictionary<string, string> { ["password"] = Secret });
        using var context = new ScriptContext(NullLogger<ScriptContext>.Instance);

        context.TransientInput.ShouldBeSameAs(TransientInputValues.Empty);
        context.BindTransientInput(values);
        context.TransientInput.GetString("password").ShouldBe(Secret);

        using (var branch = context.CreateParallelBranch())
            branch.TransientInput.GetString("password").ShouldBe(Secret);

        context.BindTransientInput(null);
        context.TransientInput.ShouldBeSameAs(TransientInputValues.Empty);

        context.BindTransientInput(values);
        context.Dispose();
        context.TransientInput.ShouldBeSameAs(TransientInputValues.Empty);
    }
}
