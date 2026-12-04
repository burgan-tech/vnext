using System.Text.Json;
using BBT.Workflow.Orchestration.Controllers.Instances;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.HttpApi;

/// <summary>
/// vnext#1233 at the transition endpoint: a JSON Patch document is accepted in exactly one shape — the top-level array
/// body read as a standard payload. A raw-mode array is business data, an object is the envelope, and the
/// <c>application/json-patch+json</c> media type is recognized but never required.
/// </summary>
public class InstanceControllerJsonPatchBodyTests
{
    private static JsonElement? Body(string json) => JsonDocument.Parse(json).RootElement;

    private static HeaderDictionary Headers(string? mode = null)
    {
        var headers = new HeaderDictionary();
        if (mode is not null)
            headers["x-vnext-payload-mode"] = mode;
        return headers;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("standard")]
    public void ATopLevelArray_ReadAsStandard_IsAJsonPatchBody(string? mode)
        => InstanceController.IsJsonPatchBody(
            Headers(mode), Body("""[ { "op": "remove", "path": "/caseRef" } ]""")).ShouldBeTrue();

    [Fact]
    public void ARawModeArray_IsBusinessData_NeverAPatch()
        => InstanceController.IsJsonPatchBody(
            Headers("raw"), Body("""[ { "op": "remove", "path": "/caseRef" } ]""")).ShouldBeFalse();

    [Theory]
    [InlineData("""{ "attributes": [ { "op": "remove", "path": "/caseRef" } ] }""")] // a patch inside the envelope
    [InlineData("""{ "op": "remove", "path": "/caseRef" }""")] // one operation, not a document
    [InlineData("\"[]\"")]
    [InlineData("7")]
    public void AnythingButATopLevelArray_IsNotAJsonPatchBody(string json)
        => InstanceController.IsJsonPatchBody(Headers(), Body(json)).ShouldBeFalse();

    [Fact]
    public void NoBody_IsNotAJsonPatchBody()
        => InstanceController.IsJsonPatchBody(Headers(), null).ShouldBeFalse();

    [Fact]
    public void AJsonPatchBody_IsNotRefusedAsUnbindable_TheTransitionDecides()
    {
        // The controller lets the array through only marked as a patch; intake refuses it (Instance:100058) for any
        // transition that does not declare inputFormat json-patch.
        var body = Body("""[ { "op": "remove", "path": "/caseRef" } ]""");

        InstanceController.IsJsonPatchBody(Headers(), body).ShouldBeTrue();
        InstanceController.UnbindableBody(Headers(), body).ShouldNotBeNull();
    }

    [Theory]
    [InlineData("application/json-patch+json", true)]
    [InlineData("application/json-patch+json; charset=utf-8", true)]
    [InlineData("Application/JSON-Patch+JSON", true)]
    [InlineData("application/json", false)]
    [InlineData("application/merge-patch+json", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void TheJsonPatchMediaType_IsRecognized_ParametersIgnored(string? contentType, bool expected)
        => InstanceController.IsJsonPatchMedia(contentType).ShouldBe(expected);
}
