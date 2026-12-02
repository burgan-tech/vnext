using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using BBT.Aether.AspNetCore.ExceptionHandling;
using BBT.Aether.ExceptionHandling;
using BBT.Aether.Results;
using BBT.Aether.Users;
using BBT.Workflow.Controllers.Instances;
using BBT.Workflow.Instances.DTOs;
using BBT.Workflow.Logging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Files;

/// <summary>
/// Covers <see cref="FileFunctionHandler"/> through a real (TestServer) HTTP pipeline so Range, ETag and HEAD are
/// executed by the framework's file executor rather than asserted on a result object.
/// </summary>
public sealed class FileFunctionHandlerTests
{
    private static readonly byte[] Bytes = [1, 2, 3];
    private readonly IInstanceFileAppService _files = Substitute.For<IInstanceFileAppService>();

    private static FileHandle Handle(string? name = "kimlik-ön.pdf", string? mime = "application/pdf") =>
        new("vnext-blob-local", "11111111-1111-1111-1111-111111111111", name, mime, 3, "abc123",
            new FileOwner("core", "kyc", "i1"));

    private void Returns(Result<InstanceFileStream> r) =>
        _files.OpenAsync(Arg.Any<InstanceFileRequest>(), Arg.Any<CancellationToken>()).Returns(r);

    private static readonly DateTimeOffset Written = new(2026, 11, 20, 9, 30, 15, TimeSpan.Zero);

    private void ReturnsContent(bool notModified = false, FileHandle? handle = null) =>
        _files.OpenAsync(Arg.Any<InstanceFileRequest>(), Arg.Any<CancellationToken>()).Returns(_ =>
            Result<InstanceFileStream>.Ok(new InstanceFileStream(
                handle ?? Handle(), "passport", notModified ? null : new System.IO.MemoryStream(Bytes), notModified)
            { LastModified = Written }));

    /// <summary>What the store-free read answers for a HEAD: the handle, never any content.</summary>
    private void ReturnsStat(bool notModified = false, FileHandle? handle = null) =>
        _files.StatAsync(Arg.Any<InstanceFileRequest>(), Arg.Any<CancellationToken>()).Returns(_ =>
            Result<InstanceFileStream>.Ok(new InstanceFileStream(handle ?? Handle(), "passport", null, notModified)
            { LastModified = Written }));

    private async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddControllers();
        builder.Services.AddTransient<IHttpExceptionStatusCodeFinder, DefaultHttpExceptionStatusCodeFinder>();
        builder.Services.AddSingleton<IProblemDetailsFactory, ProblemDetailsFactory>();
        builder.Services.Configure<AetherExceptionHandlingOptions>(_ => { });
        var app = builder.Build();
        var handler = new FileFunctionHandler(_files);
        app.Run(async ctx =>
        {
            var headers = ctx.Request.Headers.ToDictionary(h => h.Key, h => (string?)h.Value.ToString());
            var query = ctx.Request.Query.ToDictionary(q => q.Key, q => (string?)q.Value.ToString());
            var request = new InstanceFunctionRequest(
                "core", "kyc", "i1", new FunctionQueryParameters(),
                ctx.Request.Headers.IfNoneMatch.FirstOrDefault(), headers, query,
                Substitute.For<ICurrentUser>(), ctx);
            var result = await handler.HandleAsync(request, ctx.RequestAborted);
            await result.ExecuteResultAsync(new ActionContext(ctx, new RouteData(), new ActionDescriptor()));
        });
        await app.StartAsync();
        return app;
    }

    private const string Url = "/f?file=11111111-1111-1111-1111-111111111111";

    [Fact]
    public async Task Get_ReturnsBytesWithSafeHeaders()
    {
        ReturnsContent();
        await using var app = await StartAsync();

        var response = await app.GetTestClient().GetAsync(Url);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsByteArrayAsync()).ShouldBe(Bytes);
        response.Headers.ETag!.Tag.ShouldBe("\"abc123\"");
        response.Headers.AcceptRanges.ShouldContain("bytes");
        // vnext#1264: a stored copy is revalidated on every use (the revalidation re-runs the authorization);
        // no lifetime, no "immutable".
        var cache = response.Headers.CacheControl!;
        cache.Private.ShouldBeTrue();
        cache.NoCache.ShouldBeTrue();
        cache.MaxAge.ShouldBeNull();
        cache.ToString().ShouldBe("no-cache, private");
        response.Content.Headers.LastModified.ShouldBe(Written);
        response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/pdf");
        var disposition = response.Content.Headers.ContentDisposition!.ToString();
        disposition.ShouldStartWith("inline");
        disposition.ShouldContain("filename*=UTF-8''kimlik-%C3%B6n.pdf");
        response.Content.Headers.ContentEncoding.ShouldBe(["identity"]);
    }

    // ── I2: client-declared media types never run as documents of this origin ───────────────────────────────

    [Theory]
    [InlineData("text/html", "attachment")]
    [InlineData("text/html; charset=utf-8", "attachment")]
    [InlineData("image/svg+xml", "attachment")]
    [InlineData("application/xhtml+xml", "attachment")]
    [InlineData("application/xml", "attachment")]
    [InlineData("text/xml", "attachment")]
    [InlineData("application/javascript", "attachment")]
    [InlineData("text/javascript", "attachment")]
    [InlineData("application/rss+xml", "attachment")]
    [InlineData("application/pdf", "inline")]
    [InlineData("image/png", "inline")]
    public async Task Get_DispositionFollowsTheMediaType_AndAlwaysCarriesTheSandboxCsp(string mime, string disposition)
    {
        ReturnsContent(handle: Handle(mime: mime));
        await using var app = await StartAsync();

        var response = await app.GetTestClient().GetAsync(Url);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentDisposition!.DispositionType.ShouldBe(disposition);
        response.Headers.GetValues("Content-Security-Policy").ShouldBe(["sandbox; default-src 'none'"]);
    }

    [Theory]
    [InlineData("not a media type")]
    [InlineData("text/html\r\nX-Injected: 1")]
    [InlineData("")]
    [InlineData(null)]
    public async Task Get_UnparseableStoredMimeType_IsServedAsOctetStream(string? mime)
    {
        ReturnsContent(handle: Handle(mime: mime));
        await using var app = await StartAsync();

        var response = await app.GetTestClient().GetAsync(Url);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/octet-stream");
        response.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("inline");
        response.Headers.GetValues("Content-Security-Policy").ShouldBe(["sandbox; default-src 'none'"]);
    }

    [Theory]
    [InlineData("a\"b.pdf")]
    [InlineData("evil\r\nSet-Cookie: x=1.pdf")]
    public async Task Get_QuoteOrCrlfInTheName_StaysInsideTheDispositionHeader(string name)
    {
        ReturnsContent(handle: Handle(name: name));
        await using var app = await StartAsync();

        var response = await app.GetTestClient().GetAsync(Url);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.Contains("Set-Cookie").ShouldBeFalse();
        var header = response.Content.Headers.GetValues("Content-Disposition").Single();
        header.ShouldNotContain("\r");
        header.ShouldNotContain("\n");
        response.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("inline");
    }

    [Fact]
    public async Task Get_LongName_IsServedAsStored()
    {
        // The write path caps names at 255 characters (FileOffloadService.NormalizeName); the header carries it whole.
        var name = new string('a', 251) + ".pdf";
        ReturnsContent(handle: Handle(name: name));
        await using var app = await StartAsync();

        var response = await app.GetTestClient().GetAsync(Url);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentDisposition!.ToString().ShouldContain(name);
    }

    [Fact]
    public async Task Get_IfNoneMatch_Returns304WithETag()
    {
        ReturnsContent(notModified: true);
        await using var app = await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, Url);
        request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"abc123\""));

        var response = await app.GetTestClient().SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.NotModified);
        response.Headers.ETag!.Tag.ShouldBe("\"abc123\"");
        response.Headers.CacheControl!.NoCache.ShouldBeTrue();
        response.Content.Headers.LastModified.ShouldBe(Written);
        (await response.Content.ReadAsByteArrayAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Get_RevokedRoleRevalidatingACurrentCopy_Gets403AndNoBytes()
    {
        // The app service decides authorization before If-None-Match (InstanceFileAppServiceTests); the handler must
        // pass the denial through even though the caller named the current ETag.
        Returns(Result<InstanceFileStream>.Fail(WorkflowErrors.QueryAccessDenied("s1")));
        await using var app = await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, Url);
        request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"abc123\""));

        var response = await app.GetTestClient().SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        response.Headers.ETag.ShouldBeNull();
        (await response.Content.ReadAsStringAsync()).ShouldNotContain("abc123");
    }

    [Fact]
    public async Task Get_IfRangeWithTheLastModifiedDate_ServesTheRange()
    {
        // vnext-client-sdk-core#183 item 7: without Last-Modified a dated If-Range could never match.
        ReturnsContent();
        await using var app = await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, Url);
        request.Headers.Range = new RangeHeaderValue(1, 2);
        request.Headers.IfRange = new RangeConditionHeaderValue(Written);

        var response = await app.GetTestClient().SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.PartialContent);
        (await response.Content.ReadAsByteArrayAsync()).ShouldBe([2, 3]);
    }

    [Fact]
    public async Task Get_Range_Returns206WithSlice()
    {
        ReturnsContent();
        await using var app = await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, Url);
        request.Headers.Range = new RangeHeaderValue(0, 1);

        var response = await app.GetTestClient().SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.PartialContent);
        (await response.Content.ReadAsByteArrayAsync()).ShouldBe([1, 2]);
        response.Content.Headers.ContentRange!.ToString().ShouldBe("bytes 0-1/3");
    }

    [Fact]
    public async Task Get_RangeBeyondLength_Returns416()
    {
        ReturnsContent();
        await using var app = await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, Url);
        request.Headers.Range = new RangeHeaderValue(10, 20);

        var response = await app.GetTestClient().SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.RequestedRangeNotSatisfiable);
    }

    [Fact]
    public async Task Head_AnswersFromTheHandle_WithoutOpeningTheStore()
    {
        ReturnsStat(handle: Handle() with { Size = 6265 });
        await using var app = await StartAsync();

        var response = await app.GetTestClient().SendAsync(new HttpRequestMessage(HttpMethod.Head, Url));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentLength.ShouldBe(6265);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/pdf");
        response.Content.Headers.LastModified.ShouldBe(Written);
        response.Headers.ETag!.Tag.ShouldBe("\"abc123\"");
        response.Headers.AcceptRanges.ShouldContain("bytes");
        response.Headers.CacheControl!.NoCache.ShouldBeTrue();
        response.Headers.GetValues("Content-Security-Policy").ShouldBe(["sandbox; default-src 'none'"]);
        response.Content.Headers.ContentDisposition!.DispositionType.ShouldBe("inline");
        (await response.Content.ReadAsByteArrayAsync()).ShouldBeEmpty();
        // The store-backed read is never asked: a HEAD costs a record lookup, not an object download.
        await _files.Received(1).StatAsync(Arg.Any<InstanceFileRequest>(), Arg.Any<CancellationToken>());
        await _files.DidNotReceiveWithAnyArgs().OpenAsync(default!, default);
    }

    [Fact]
    public async Task Head_Range_AnswersTheSameHeadersAsAGet()
    {
        ReturnsStat();
        await using var app = await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Head, Url);
        request.Headers.Range = new RangeHeaderValue(0, 1);

        var response = await app.GetTestClient().SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.PartialContent);
        response.Content.Headers.ContentRange!.ToString().ShouldBe("bytes 0-1/3");
        response.Content.Headers.ContentLength.ShouldBe(2);
        await _files.DidNotReceiveWithAnyArgs().OpenAsync(default!, default);
    }

    [Fact]
    public async Task Head_IfNoneMatch_Returns304()
    {
        ReturnsStat(notModified: true);
        await using var app = await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Head, Url);
        request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"abc123\""));

        var response = await app.GetTestClient().SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.NotModified);
        await _files.DidNotReceiveWithAnyArgs().OpenAsync(default!, default);
    }

    [Fact]
    public async Task Head_FileNotFound_Returns404()
    {
        _files.StatAsync(Arg.Any<InstanceFileRequest>(), Arg.Any<CancellationToken>())
            .Returns(Result<InstanceFileStream>.Fail(WorkflowErrors.FileNotFound("x")));
        await using var app = await StartAsync();

        (await app.GetTestClient().SendAsync(new HttpRequestMessage(HttpMethod.Head, Url)))
            .StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Get_MissingFileParameter_Returns400WithoutReadingTheStore()
    {
        await using var app = await StartAsync();

        var response = await app.GetTestClient().GetAsync("/f");

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await _files.DidNotReceiveWithAnyArgs().OpenAsync(default!, default);
    }

    [Fact]
    public async Task Get_FileNotFound_Returns404()
    {
        Returns(Result<InstanceFileStream>.Fail(WorkflowErrors.FileNotFound("x")));
        await using var app = await StartAsync();

        (await app.GetTestClient().GetAsync(Url)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Get_QueryRolesDenied_Returns403()
    {
        Returns(Result<InstanceFileStream>.Fail(WorkflowErrors.QueryAccessDenied("s1")));
        await using var app = await StartAsync();

        (await app.GetTestClient().GetAsync(Url)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Get_StoreUnavailable_Returns503()
    {
        Returns(Result<InstanceFileStream>.Fail(WorkflowErrors.FileStoreUnavailable("vnext-blob-local")));
        await using var app = await StartAsync();

        (await app.GetTestClient().GetAsync(Url)).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task Get_ObjectGoneFromTheStore_Returns404WithItsOwnCode_NotA503()
    {
        // vnext#1264: a viewer must stop retrying a document whose object is gone; 503 stays "the store is down".
        Returns(Result<InstanceFileStream>.Fail(
            WorkflowErrors.FileObjectMissing("vnext-blob-local", "11111111-1111-1111-1111-111111111111")));
        await using var app = await StartAsync();

        var response = await app.GetTestClient().GetAsync(Url);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var body = await response.Content.ReadAsStringAsync();
        body.ShouldContain(WorkflowErrorCodes.FileObjectMissing);
        body.ShouldNotContain(WorkflowErrorCodes.FileNotFound);
    }

    [Fact]
    public async Task Get_IfModifiedSince_IsDecidedByTheAppService_BeforeTheStoreIsRead()
    {
        // The service gets the date and answers not-modified itself; the file executor never sees a stream.
        ReturnsContent(notModified: true);
        await using var app = await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, Url);
        request.Headers.IfModifiedSince = Written;

        var response = await app.GetTestClient().SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.NotModified);
        response.Content.Headers.LastModified.ShouldBe(Written);
        await _files.Received(1).OpenAsync(
            Arg.Is<InstanceFileRequest>(r => r.IfModifiedSince == Written), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Get_WithoutIfModifiedSince_PassesNoDate()
    {
        ReturnsContent();
        await using var app = await StartAsync();

        await app.GetTestClient().GetAsync(Url);

        await _files.Received(1).OpenAsync(
            Arg.Is<InstanceFileRequest>(r => r.IfModifiedSince == null), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Get_IfUnmodifiedSinceBeforeTheVersion_Is412()
    {
        // Last-Modified switches the date preconditions on: this answer is part of the documented contract.
        ReturnsContent();
        await using var app = await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, Url);
        request.Headers.IfUnmodifiedSince = Written.AddDays(-1);

        var response = await app.GetTestClient().SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await response.Content.ReadAsByteArrayAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task Get_PassesFileRoute_IfNoneMatchAndAuthorizationToTheAppService()
    {
        ReturnsContent();
        await using var app = await StartAsync();

        await app.GetTestClient().GetAsync(Url);

        await _files.Received(1).OpenAsync(
            Arg.Is<InstanceFileRequest>(r => r.Domain == "core" && r.Flow == "kyc" && r.Instance == "i1"
                && r.File == "11111111-1111-1111-1111-111111111111" && r.Authorization != null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public void FunctionController_HasADedicatedGetAndHeadActionOnTheFileRoute()
    {
        var method = typeof(FunctionController).GetMethod(nameof(FunctionController.FileFunctionAsync))!;
        method.GetCustomAttributes<HttpHeadAttribute>().Single().Template.ShouldEndWith("/functions/file");
        method.GetCustomAttributes<HttpGetAttribute>().Single().Template.ShouldEndWith("/functions/file");
        // Listed in the API description (it used to be hidden with IgnoreApi).
        method.GetCustomAttributes<ApiExplorerSettingsAttribute>().ShouldBeEmpty();
    }

    [Fact]
    public void Handler_AnswersGetAndHeadOnly()
    {
        new FileFunctionHandler(_files).AllowedVerbs.ShouldBe(["GET", "HEAD"]);
    }

    [Fact]
    public void Handler_IsKeyedByTheFileFunctionType()
    {
        new FileFunctionHandler(_files).FunctionType.ShouldBe("file");
    }
}
