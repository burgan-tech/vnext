using System.Collections.Generic;
using System.Text;
using BBT.Workflow.Middlewares;
using BBT.Workflow.Payloads;
using Microsoft.AspNetCore.Http;
using NSubstitute;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.Scripting;

/// <summary>
/// vnext#1237: the raw request body is visible to every script of the request (and to a SubFlow leaf the parent proxies
/// the request to), so the admission removes the declared <c>transientInput</c> members from it by name — from the
/// envelope's <c>attributes</c>, or from the root of a free-form body — and drops a body it cannot parse.
/// </summary>
public sealed class HttpContextRawBodyProviderTransientInputTests
{
    private const string Secret = "VALUE-1234";
    private static readonly IReadOnlyList<string> Password = ["password"];

    [Fact]
    public void AnEnvelope_LosesTheMemberFromItsAttributes_AndKeepsEverythingElse()
    {
        var (provider, _) = WithCapturedBody(
            $$$"""{"key":"K1","tags":["a"],"attributes":{"userName":"ali","password":"{{{Secret}}}"},"stage":"s"}""");

        provider.RemoveRawBodyAttributePaths(Password);

        provider.GetRawBody().ShouldBe("""{"key":"K1","tags":["a"],"attributes":{"userName":"ali"},"stage":"s"}""");
    }

    [Fact]
    public void ANestedPath_IsRemovedWithoutTouchingItsSiblings()
    {
        var (provider, _) = WithCapturedBody(
            $$$"""{"attributes":{"credentials":{"user":"ali","pin":"{{{Secret}}}"},"amount":5}}""");

        provider.RemoveRawBodyAttributePaths(["credentials.pin"]);

        provider.GetRawBody().ShouldBe("""{"attributes":{"credentials":{"user":"ali"},"amount":5}}""");
    }

    [Fact]
    public void AFreeFormBody_LosesTheMemberFromItsRoot()
    {
        var (provider, _) = WithCapturedBody($$$"""{"userName":"ali","password":"{{{Secret}}}"}""");

        provider.RemoveRawBodyAttributePaths(Password);

        provider.GetRawBody().ShouldBe("""{"userName":"ali"}""");
    }

    [Fact]
    public void TheRawModeHeader_TreatsAnEnvelopeShapedBodyAsTheFreeFormPayload()
    {
        // x-vnext-payload-mode: raw — the whole body is the payload, so the declared path is read from its root.
        var (provider, _) = WithCapturedBody(
            $$$"""{"attributes":{"note":"kept"},"password":"{{{Secret}}}"}""", payloadMode: PayloadEnvelope.RawMode);

        provider.RemoveRawBodyAttributePaths(Password);

        provider.GetRawBody().ShouldBe("""{"attributes":{"note":"kept"}}""");
    }

    [Fact]
    public void AnEnvelopeModeHeader_ReadsTheAttributes()
    {
        var (provider, _) = WithCapturedBody(
            $$$"""{"attributes":{"password":"{{{Secret}}}"},"other":1}""", payloadMode: "standard");

        provider.RemoveRawBodyAttributePaths(Password);

        provider.GetRawBody().ShouldBe("""{"attributes":{},"other":1}""");
    }

    [Fact]
    public void ALazyCapture_IsReadAndRewritten()
    {
        var bytes = Encoding.UTF8.GetBytes($$$"""{"attributes":{"password":"{{{Secret}}}","a":1}}""");
        var (provider, _) = WithCapturedBody(new RawRequestBodyCapture(bytes, bytes.Length));

        provider.RemoveRawBodyAttributePaths(Password);

        provider.GetRawBody().ShouldBe("""{"attributes":{"a":1}}""");
    }

    [Fact]
    public void ABodyThatIsNotJson_IsDropped()
    {
        var (provider, context) = WithCapturedBody($"password={Secret}&userName=ali");

        provider.RemoveRawBodyAttributePaths(Password);

        provider.GetRawBody().ShouldBeNull();
        context.Items[RawRequestBodyBufferingMiddleware.RawBodyItemsKey].ShouldBeNull();
    }

    [Fact]
    public void ABodyWithoutTheMember_IsKeptAsItWas()
    {
        const string body = """{"attributes":{"userName":"ali"}}""";
        var (provider, _) = WithCapturedBody(body);

        provider.RemoveRawBodyAttributePaths(Password);

        provider.GetRawBody().ShouldBe(body);
    }

    [Fact]
    public void AnEnvelopeWithNullAttributes_IsKeptAsItWas()
    {
        const string body = """{"key":"K1","attributes":null}""";
        var (provider, _) = WithCapturedBody(body);

        provider.RemoveRawBodyAttributePaths(Password);

        provider.GetRawBody().ShouldBe(body);
    }

    [Fact]
    public void ARootArray_IsKeptAsItWas()
    {
        const string body = """[{"password":"x"}]""";
        var (provider, _) = WithCapturedBody(body);

        provider.RemoveRawBodyAttributePaths(Password);

        provider.GetRawBody().ShouldBe(body, "an array payload has no declared member; the schema decides what it accepts");
    }

    [Fact]
    public void NoPaths_LeaveTheBodyAlone()
    {
        var body = $$$"""{"password":"{{{Secret}}}"}""";
        var (provider, _) = WithCapturedBody(body);

        provider.RemoveRawBodyAttributePaths([]);

        provider.GetRawBody().ShouldBe(body);
    }

    [Fact]
    public void WithoutACapturedBody_NothingIsAdded()
    {
        var context = new DefaultHttpContext();
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(context);

        new HttpContextRawBodyProvider(accessor).RemoveRawBodyAttributePaths(Password);

        context.Items.ContainsKey(RawRequestBodyBufferingMiddleware.RawBodyItemsKey).ShouldBeFalse();
    }

    [Fact]
    public void WithoutAnHttpContext_ItIsANoOp()
    {
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns((HttpContext?)null);

        Should.NotThrow(() => new HttpContextRawBodyProvider(accessor).RemoveRawBodyAttributePaths(Password));
    }

    [Fact]
    public void AnEmptyBody_IsKeptAsItWas()
    {
        var (provider, _) = WithCapturedBody("   ");

        provider.RemoveRawBodyAttributePaths(Password);

        provider.GetRawBody().ShouldBe("   ");
    }

    private static (HttpContextRawBodyProvider Provider, DefaultHttpContext Context) WithCapturedBody(
        object captured, string? payloadMode = null)
    {
        var context = new DefaultHttpContext();
        context.Items[RawRequestBodyBufferingMiddleware.RawBodyItemsKey] = captured;
        if (payloadMode is not null)
            context.Request.Headers[PayloadEnvelope.ModeHeaderName] = payloadMode;
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(context);
        return (new HttpContextRawBodyProvider(accessor), context);
    }
}
