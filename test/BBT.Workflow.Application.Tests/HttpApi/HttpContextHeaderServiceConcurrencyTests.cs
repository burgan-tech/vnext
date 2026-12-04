using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BBT.Workflow.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.HttpApi;

/// <summary>
/// Pins the response-header store that in-process instance calls share with the request that started them.
/// Same-order trigger-family tasks (Start, DirectTrigger, SubProcess) run in parallel and each in-process
/// <c>StartAsync</c> / <c>TransitionAsync</c> writes its workflow header into the outer request's store; the
/// <see cref="ResponseHeaderFilter"/> then copies the store onto the response. A torn concurrent write left an
/// entry with a null key, which Kestrel rejects with "Header name cannot be a null or empty string" (HTTP 500).
/// </summary>
public sealed class HttpContextHeaderServiceConcurrencyTests
{
    private const string WorkflowHeader = "X-Workflow";
    private const int Writers = 16;
    private const int Iterations = 2_000;

    [Fact]
    public async Task ParallelWriters_NeverLeaveATornEntry_AndTheFilterCopiesEveryHeader()
    {
        for (var iteration = 0; iteration < Iterations; iteration++)
        {
            var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
            using var start = new Barrier(Writers);

            // One service per writer, as separate DI scopes resolve it; they all share the request's HttpContext.
            var writers = Enumerable.Range(0, Writers).Select(i => Task.Run(() =>
            {
                var service = new HttpContextHeaderService(accessor);
                start.SignalAndWait();
                service.AddHeader(WorkflowHeader, $"child-{i}");
                service.AddHeader($"X-Child-{i}", $"child-{i}");
            }));
            await Task.WhenAll(writers);

            var stored = new HttpContextHeaderService(accessor).GetAllHeaders();
            stored.ShouldNotBeNull();
            stored.Keys.ShouldAllBe(key => !string.IsNullOrEmpty(key), $"iteration {iteration}");
            stored.Keys.OrderBy(k => k, StringComparer.Ordinal).ShouldBe(
                Enumerable.Range(0, Writers).Select(i => $"X-Child-{i}").Append(WorkflowHeader)
                    .OrderBy(k => k, StringComparer.Ordinal),
                $"iteration {iteration}");

            var response = RunFilter(accessor);
            response.Headers[WorkflowHeader].ToString().ShouldStartWith("child-");
        }
    }

    [Fact]
    public void SameName_LastWriterWins()
    {
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var child = new HttpContextHeaderService(accessor);
        var outer = new HttpContextHeaderService(accessor);

        // The outer start/transition writes its own header in OnSuccess, after its pipeline — and therefore
        // after every in-process child call — so the client always sees the outer request's value.
        child.AddHeader(WorkflowHeader, "child");
        outer.AddHeader(WorkflowHeader, "outer");

        RunFilter(accessor).Headers[WorkflowHeader].ToString().ShouldBe("outer");
    }

    [Fact]
    public async Task ParallelChildrenThenOuterWrite_OuterValueWins()
    {
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        await Task.WhenAll(Enumerable.Range(0, Writers).Select(i => Task.Run(
            () => new HttpContextHeaderService(accessor).AddHeader(WorkflowHeader, $"child-{i}"))));

        new HttpContextHeaderService(accessor).AddHeader(WorkflowHeader, "outer");

        RunFilter(accessor).Headers[WorkflowHeader].ToString().ShouldBe("outer");
    }

    private static HttpResponse RunFilter(HttpContextAccessor accessor)
    {
        var httpContext = accessor.HttpContext!;
        var actionContext = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());
        var executed = new ActionExecutedContext(actionContext, new List<IFilterMetadata>(), controller: new object());
        new ResponseHeaderFilter(new HttpContextHeaderService(accessor)).OnActionExecuted(executed);
        return httpContext.Response;
    }
}
