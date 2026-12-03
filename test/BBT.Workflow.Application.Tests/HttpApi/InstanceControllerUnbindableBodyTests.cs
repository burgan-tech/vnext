using System.Text.Json;
using BBT.Workflow.Orchestration.Controllers.Instances;
using Microsoft.AspNetCore.Http;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.HttpApi;

/// <summary>
/// A top-level request body that is not a JSON object is read as a standard payload unless
/// <c>x-vnext-payload-mode: raw</c> says otherwise (<see cref="PayloadModeDetector"/>), and an array or a scalar cannot
/// be bound to the envelope: the binder threw and the start/transition endpoints answered 500. They now answer 400 with
/// <see cref="WorkflowErrorCodes.InstanceDataNotAnObject"/>. A raw-mode non-object body is not refused here — it goes on
/// to intake, which takes it only for a transition with a mapping.
/// </summary>
public class InstanceControllerUnbindableBodyTests
{
    private static JsonElement? Body(string json) => JsonDocument.Parse(json).RootElement;

    private static IHeaderDictionary Headers(string? mode = null)
    {
        var headers = new HeaderDictionary();
        if (mode is not null)
            headers["x-vnext-payload-mode"] = mode;
        return headers;
    }

    [Theory]
    [InlineData("[1, 2, 3]", "array")]
    [InlineData("\"text\"", "string")]
    [InlineData("7", "number")]
    [InlineData("true", "boolean")]
    public void ANonObjectBody_WithoutTheRawHeader_IsAClientError(string json, string kind)
    {
        var refused = InstanceController.UnbindableBody(Headers(), Body(json));

        refused.ShouldNotBeNull();
        var error = refused.Value;
        error.Code.ShouldBe(WorkflowErrorCodes.InstanceDataNotAnObject);
        error.Message.ShouldNotBeNull();
        error.Message.ShouldContain($"a JSON {kind}");
        error.Message.ShouldContain("x-vnext-payload-mode: raw");
        error.Target.ShouldBe("body");
    }

    [Fact]
    public void ANonObjectBody_DeclaredStandard_IsAClientError()
        => InstanceController.UnbindableBody(Headers("standard"), Body("[1]")).ShouldNotBeNull();

    [Fact]
    public void ANonObjectBody_DeclaredRaw_GoesOnToIntake()
        => InstanceController.UnbindableBody(Headers("raw"), Body("[1, 2, 3]")).ShouldBeNull();

    [Theory]
    [InlineData("""{"attributes":[1,2,3]}""")] // an envelope binds; intake judges its attributes
    [InlineData("""{"name":"Ali"}""")]
    [InlineData("{}")]
    public void AnObjectBody_Binds(string json)
        => InstanceController.UnbindableBody(Headers(), Body(json)).ShouldBeNull();

    [Fact]
    public void NoBody_Binds()
        => InstanceController.UnbindableBody(Headers(), null).ShouldBeNull();
}
