using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.AspNetCore.ExceptionHandling;
using BBT.Aether.ExceptionHandling;
using BBT.Aether.Results;
using BBT.Aether.Users;
using BBT.Workflow.Authorization;
using BBT.Workflow.Controllers.Instances;
using BBT.Workflow.Files;
using BBT.Workflow.Headers;
using BBT.Workflow.Instances;
using BBT.Workflow.Instances.DTOs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Functions;

/// <summary>
/// vnext#1264, through the real MVC routes of <see cref="FunctionController"/>: a system function is a read, so a write
/// verb answers 405 with an <c>Allow</c> header and never reaches its handler (a <c>DELETE functions/file</c> used to
/// answer 200 with the bytes); the <c>file</c> function has its own GET|HEAD route, listed in the API description as a
/// binary download.
/// </summary>
public sealed class FunctionControllerSystemVerbTests
{
    private const string Instance = "/api/v1/core/workflows/kyc/instances/i1/functions/";
    private const string FileUrl = Instance + "file?file=11111111-1111-1111-1111-111111111111";

    private readonly IFunctionAppService _functions = Substitute.For<IFunctionAppService>();
    private readonly IInstanceFileAppService _files = Substitute.For<IInstanceFileAppService>();
    private readonly IInstanceQueryAppService _queries = Substitute.For<IInstanceQueryAppService>();
    private readonly ProbeStateHandler _state = new();
    private readonly ProbeVerbHandler _readWrite = new("probe-write", ["GET", "POST"]);
    private readonly ProbeVerbHandler _postOnly = new("probe-post", ["POST"]);
    private readonly ProbeDomainVerbHandler _domainPostOnly = new("probe-domain", ["POST"]);

    public FunctionControllerSystemVerbTests()
    {
        var handle = new FileHandle("vnext-blob-local", "11111111-1111-1111-1111-111111111111", "p.pdf",
            "application/pdf", 3, "abc123", new FileOwner("core", "kyc", "i1"));
        _files.OpenAsync(Arg.Any<InstanceFileRequest>(), Arg.Any<CancellationToken>()).Returns(_ =>
            Result<InstanceFileStream>.Ok(new InstanceFileStream(handle, "passport", new MemoryStream([1, 2, 3]), false)));
        _files.StatAsync(Arg.Any<InstanceFileRequest>(), Arg.Any<CancellationToken>()).Returns(_ =>
            Result<InstanceFileStream>.Ok(new InstanceFileStream(handle, "passport", null, false)));

        var custom = Result<FunctionResponseOutput>.Ok(new FunctionResponseOutput { Data = "custom" });
        _functions.GetFunctionByInstanceAsync(default!, default!, default!, default!, default!, default!, default, default!, default)
            .ReturnsForAnyArgs(custom);
        _functions.GetFunctionByKeyAsync(default!, default!, default, default!, default!, default, default!, default)
            .ReturnsForAnyArgs(custom);
    }

    private async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAetherApiVersioning(apiTitle: "vNext API");
        builder.Services.AddControllers().AddApplicationPart(typeof(FunctionController).Assembly);
        builder.Services.AddFormUrlEncodedJsonElementInput();
        builder.Services.AddTransient<IHttpExceptionStatusCodeFinder, DefaultHttpExceptionStatusCodeFinder>();
        builder.Services.AddSingleton<IProblemDetailsFactory, ProblemDetailsFactory>();
        builder.Services.Configure<AetherExceptionHandlingOptions>(_ => { });

        builder.Services.AddSingleton(_functions);
        builder.Services.AddSingleton(Substitute.For<IFunctionInfoAppService>());
        builder.Services.AddSingleton(Substitute.For<IFunctionMetricsAppService>());
        builder.Services.AddSingleton(Substitute.For<ICurrentUser>());
        builder.Services.AddSingleton(Substitute.For<IAuthorizeAppService>());
        builder.Services.AddSingleton(Substitute.For<IHeaderService>());
        builder.Services.AddScoped<ResponseHeaderFilter>();
        // The real factories over the real file and human-task handlers, plus a probe for a second system function.
        builder.Services.AddScoped<IInstanceFunctionHandler>(_ => new FileFunctionHandler(_files));
        builder.Services.AddScoped<IInstanceFunctionHandler>(_ => _state);
        builder.Services.AddScoped<IInstanceFunctionHandler>(_ => _readWrite);
        builder.Services.AddScoped<IInstanceFunctionHandler>(_ => _postOnly);
        builder.Services.AddScoped<IDomainFunctionHandler>(_ => _domainPostOnly);
        builder.Services.AddScoped<IInstanceFunctionHandlerFactory, InstanceFunctionHandlerFactory>();
        builder.Services.AddScoped<IDomainFunctionHandler>(_ => new HumanTaskFunctionHandler(_queries));
        builder.Services.AddScoped<IDomainFunctionHandler>(_ => new DefaultDomainFunctionHandler(_functions));
        builder.Services.AddScoped<IDomainFunctionHandlerFactory, DomainFunctionHandlerFactory>();

        var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    public static TheoryData<string> WriteVerbs => ["POST", "PATCH", "DELETE"];

    [Theory]
    [MemberData(nameof(WriteVerbs))]
    public async Task WriteVerbOnTheFileFunction_Is405_AndNeverReadsTheFile(string verb)
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().SendAsync(new HttpRequestMessage(new HttpMethod(verb), FileUrl));

        response.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
        response.Content.Headers.Allow.ShouldBe(["GET", "HEAD"]);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        problem.GetProperty("status").GetInt32().ShouldBe(405);
        problem.GetProperty("type").GetString().ShouldBe(WorkflowErrorCodes.FunctionVerbNotAllowed);
        await _files.DidNotReceiveWithAnyArgs().OpenAsync(default!, default);
        await _files.DidNotReceiveWithAnyArgs().StatAsync(default!, default);
    }

    [Theory]
    [MemberData(nameof(WriteVerbs))]
    public async Task WriteVerbOnAnyOtherSystemFunction_Is405_AndNeverReachesItsHandler(string verb)
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().SendAsync(new HttpRequestMessage(new HttpMethod(verb), Instance + "state"));

        response.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
        response.Content.Headers.Allow.ShouldBe(["GET"]);
        _state.Calls.ShouldBe(0);
    }

    [Theory]
    [MemberData(nameof(WriteVerbs))]
    public async Task WriteVerbOnACustomFunction_StillReachesTheFunction_WithItsVerb(string verb)
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().SendAsync(new HttpRequestMessage(new HttpMethod(verb), Instance + "my-function"));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        await _functions.Received(1).GetFunctionByInstanceAsync(
            "my-function", "kyc", "core", "i1",
            Arg.Any<Dictionary<string, string?>>(), Arg.Any<Dictionary<string, string?>>(),
            Arg.Any<JsonElement?>(), verb, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("file")]
    [InlineData("FILE")]
    public async Task Get_OnTheFileRoute_ServesTheBytes(string segment)
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().GetAsync(
            Instance + segment + "?file=11111111-1111-1111-1111-111111111111");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsByteArrayAsync()).ShouldBe([1, 2, 3]);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/pdf");
        await _files.Received(1).OpenAsync(
            Arg.Is<InstanceFileRequest>(r => r.Domain == "core" && r.Flow == "kyc" && r.Instance == "i1"
                && r.File == "11111111-1111-1111-1111-111111111111"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Head_OnTheFileRoute_AnswersFromTheHandle_AndNeverOpensTheStore()
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().SendAsync(new HttpRequestMessage(HttpMethod.Head, FileUrl));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentLength.ShouldBe(3);
        await _files.Received(1).StatAsync(Arg.Any<InstanceFileRequest>(), Arg.Any<CancellationToken>());
        await _files.DidNotReceiveWithAnyArgs().OpenAsync(default!, default);
    }

    [Fact]
    public async Task Get_OnAnotherSystemFunction_StillReachesItsHandler()
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().GetAsync(Instance + "state");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        _state.Calls.ShouldBe(1);
    }

    [Theory]
    [MemberData(nameof(WriteVerbs))]
    public async Task WriteVerbOnTheDomainHumanTaskFunction_Is405(string verb)
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().SendAsync(
            new HttpRequestMessage(new HttpMethod(verb), "/api/v1/core/functions/human-task"));

        response.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
        response.Content.Headers.Allow.ShouldBe(["GET"]);
        await _queries.DidNotReceiveWithAnyArgs().GetHumanTaskInstancesAsync(default!, default!, default, default);
    }

    [Fact]
    public async Task WriteVerbOnACustomDomainFunction_StillReachesTheFunction()
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().SendAsync(
            new HttpRequestMessage(HttpMethod.Post, "/api/v1/core/functions/my-function"));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        await _functions.ReceivedWithAnyArgs(1)
            .GetFunctionByKeyAsync(default!, default!, default, default!, default!, default, default!, default);
    }

    [Fact]
    public async Task DeclaredWriteVerb_ReachesTheSystemHandler_WithItsBody()
    {
        // The declared verbs are compared with the request, not just reported: a handler that lists POST gets it.
        await using var app = await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Post, Instance + "probe-write")
        {
            Content = new StringContent("""{"a":1}""", System.Text.Encoding.UTF8, "application/json"),
        };

        var response = await app.GetTestClient().SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        _readWrite.Calls.ShouldBe(1);
        _readWrite.LastBody!.Value.GetProperty("a").GetInt32().ShouldBe(1);
    }

    [Theory]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task UndeclaredVerb_OnAHandlerThatDeclaresAWriteVerb_Is405_WithTheDeclaredVerbs(string verb)
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().SendAsync(
            new HttpRequestMessage(new HttpMethod(verb), Instance + "probe-write"));

        response.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
        response.Content.Headers.Allow.ShouldBe(["GET", "POST"]);
        _readWrite.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task Get_OnASystemFunctionThatDoesNotDeclareIt_Is405()
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().GetAsync(Instance + "probe-post");

        response.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
        response.Content.Headers.Allow.ShouldBe(["POST"]);
        _postOnly.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task DeclaredWriteVerb_ReachesTheBuiltInDomainHandler()
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().SendAsync(
            new HttpRequestMessage(HttpMethod.Post, "/api/v1/core/functions/probe-domain"));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        _domainPostOnly.Calls.ShouldBe(1);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("DELETE")]
    public async Task UndeclaredVerb_OnABuiltInDomainHandler_Is405_WithTheDeclaredVerbs(string verb)
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().SendAsync(
            new HttpRequestMessage(new HttpMethod(verb), "/api/v1/core/functions/probe-domain"));

        response.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
        response.Content.Headers.Allow.ShouldBe(["POST"]);
        _domainPostOnly.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task ApiDescription_ListsTheFileFunction_ForGetAndHead_AsABinaryResponse()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddAetherApiVersioning(apiTitle: "vNext API");
        builder.Services.AddControllers().AddApplicationPart(typeof(FunctionController).Assembly);
        await using var app = builder.Build();

        var descriptions = app.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items.SelectMany(group => group.Items)
            .Where(d => d.ActionDescriptor is ControllerActionDescriptor { ControllerName: "Function", ActionName: "FileFunction" })
            .ToArray();

        descriptions.Select(d => d.HttpMethod).Order().ShouldBe(["GET", "HEAD"]);
        foreach (var description in descriptions)
        {
            description.RelativePath!.ShouldEndWith("/functions/file");
            description.ParameterDescriptions.Select(p => p.Name).ShouldContain("file");
            var ok = description.SupportedResponseTypes.Single(r => r.StatusCode == StatusCodes.Status200OK);
            ok.ApiResponseFormats.Select(f => f.MediaType).ShouldBe(["application/octet-stream"]);
            description.SupportedResponseTypes.Select(r => r.StatusCode)
                .ShouldBe([200, 206, 304, 400, 403, 404, 412, 416, 503], ignoreOrder: true);
        }
    }

    /// <summary>Stands in for any read-only system function other than <c>file</c>.</summary>
    private sealed class ProbeStateHandler : IInstanceFunctionHandler
    {
        public int Calls { get; private set; }
        public string FunctionType => "state";

        public Task<IActionResult> HandleAsync(InstanceFunctionRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<IActionResult>(new OkResult());
        }
    }

    /// <summary>A system function that declares its own verbs (no built-in one declares a write verb today).</summary>
    private sealed class ProbeVerbHandler(string functionType, IReadOnlyList<string> verbs) : IInstanceFunctionHandler
    {
        public int Calls { get; private set; }
        public JsonElement? LastBody { get; private set; }
        public string FunctionType => functionType;
        public IReadOnlyList<string> AllowedVerbs => verbs;

        public Task<IActionResult> HandleAsync(InstanceFunctionRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            LastBody = request.Body;
            return Task.FromResult<IActionResult>(new OkResult());
        }
    }

    /// <summary>A built-in domain function that declares its own verbs.</summary>
    private sealed class ProbeDomainVerbHandler(string functionType, IReadOnlyList<string> verbs) : IDomainFunctionHandler
    {
        public int Calls { get; private set; }
        public string FunctionType => functionType;
        public IReadOnlyList<string>? AllowedVerbs => verbs;

        public Task<IActionResult> HandleAsync(DomainFunctionRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<IActionResult>(new OkResult());
        }
    }
}
