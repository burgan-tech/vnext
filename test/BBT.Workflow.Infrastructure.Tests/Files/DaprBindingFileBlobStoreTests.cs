using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BBT.Workflow.Files;
using Dapr;
using Dapr.Client;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Infrastructure.Tests.Files;

public sealed class DaprBindingFileBlobStoreTests
{
    private readonly DaprClient _dapr = Substitute.For<DaprClient>();

    private DaprBindingFileBlobStore Store(string prefix = "vnext-runtime/") =>
        new(_dapr, Options.Create(new FileStorageOptions { KeyPrefix = prefix }), NullLogger<DaprBindingFileBlobStore>.Instance);

    [Fact]
    public async Task Put_SendsRawBytesWithBothKeyMetadata()
    {
        BindingRequest? sent = null;
        _dapr.InvokeBindingAsync(Arg.Do<BindingRequest>(r => sent = r), Arg.Any<CancellationToken>())
            .Returns(new BindingResponse(new BindingRequest("x", "create"), ReadOnlyMemory<byte>.Empty, new Dictionary<string, string>()));

        (await Store().PutAsync("vnext-blob-s3", "f1", new byte[] { 1, 2 }, "application/pdf", default)).IsSuccess.ShouldBeTrue();

        sent!.BindingName.ShouldBe("vnext-blob-s3");
        sent.Operation.ShouldBe("create");
        sent.Data.ToArray().ShouldBe(new byte[] { 1, 2 });
        sent.Metadata["key"].ShouldBe("vnext-runtime/f1");
        sent.Metadata["fileName"].ShouldBe("vnext-runtime/f1");
        sent.Metadata["Content-Type"].ShouldBe("application/pdf");
        sent.Metadata.ShouldNotContainKey("contentType");
    }

    [Fact]
    public async Task Put_BindingThrows_ReturnsFileStoreUnavailable()
    {
        _dapr.InvokeBindingAsync(Arg.Any<BindingRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(new DaprException("down"));
        var result = await Store().PutAsync("c", "f", new byte[] { 1 }, null, default);
        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileStoreUnavailable);
    }

    [Fact]
    public async Task Get_ReturnsData()
    {
        _dapr.InvokeBindingAsync(Arg.Is<BindingRequest>(r => r.Operation == "get" && r.Metadata["key"] == "f"), Arg.Any<CancellationToken>())
            .Returns(new BindingResponse(new BindingRequest("c", "get"), new byte[] { 9 }, new Dictionary<string, string>()));
        (await Store(prefix: "").GetAsync("c", "f", default)).Value.ShouldBe(new byte[] { 9 });
    }

    // ── vnext#1264: an object that is gone is not an outage ─────────────────────────────────────────────────────
    // The texts are what daprd 1.16.19 and 1.18.0 answer over gRPC (status Internal) for each binding type.

    private void GetFails(string detail) =>
        _dapr.InvokeBindingAsync(Arg.Any<BindingRequest>(), Arg.Any<CancellationToken>()).ThrowsAsync(
            new DaprException(
                "Binding operation failed: the Dapr endpoint indicated a failure. See InnerException for details.",
                new RpcException(new Status(StatusCode.Internal, detail))));

    [Theory]
    [InlineData("error invoking output binding c: object not found")]
    [InlineData("error invoking output binding c: file not found: /blobs/vnext-runtime/f")]
    public async Task Get_ObjectGoneFromTheStore_IsFileObjectMissing(string detail)
    {
        GetFails(detail);

        var result = await Store().GetAsync("c", "f", default);

        result.IsSuccess.ShouldBeFalse();
        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileObjectMissing);
        result.Error.Target.ShouldBe("f");
    }

    [Theory]
    // A missing bucket, a missing component and a timeout are the store failing, not the object being gone.
    [InlineData("error invoking output binding c: s3 binding error: error downloading S3 object: operation error S3: GetObject, https response error StatusCode: 404, api error NoSuchBucket: The specified bucket does not exist")]
    [InlineData("error invoking output binding c: couldn't find output binding c")]
    [InlineData("error invoking output binding c: context deadline exceeded")]
    // The text must be the component's whole answer for THIS binding, not a phrase somewhere in another error.
    [InlineData("error invoking output binding other: object not found")]
    [InlineData("error invoking output binding c: s3 binding error: object not found")]
    [InlineData("object not found")]
    [InlineData("")]
    public async Task Get_AnyOtherBindingFailure_StaysFileStoreUnavailable(string detail)
    {
        GetFails(detail);

        (await Store().GetAsync("c", "f", default)).Error.Code.ShouldBe(WorkflowErrorCodes.FileStoreUnavailable);
    }

    [Fact]
    public async Task Get_FailureWithoutAGrpcStatus_StaysFileStoreUnavailable()
    {
        _dapr.InvokeBindingAsync(Arg.Any<BindingRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new DaprException("object not found"));

        (await Store().GetAsync("c", "f", default)).Error.Code.ShouldBe(WorkflowErrorCodes.FileStoreUnavailable);
    }

    [Fact]
    public async Task Put_IsNeverClassifiedAsAMissingObject()
    {
        GetFails("error invoking output binding c: object not found");

        (await Store().PutAsync("c", "f", new byte[] { 1 }, null, default))
            .Error.Code.ShouldBe(WorkflowErrorCodes.FileStoreUnavailable);
    }

    // ── A cancellation the caller did not ask for is a store failure, not an unhandled exception ────────────────

    [Fact]
    public async Task Get_CancelledByTheCaller_PassesTheCancellationOn()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        _dapr.InvokeBindingAsync(Arg.Any<BindingRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException(cts.Token));

        await Should.ThrowAsync<OperationCanceledException>(() => Store().GetAsync("c", "f", cts.Token));
    }

    [Fact]
    public async Task Get_CancelledWithoutTheCallerAskingForIt_IsFileStoreUnavailable()
    {
        // A timeout inside the client surfaces as a cancellation; it used to escape as an unhandled exception (500).
        _dapr.InvokeBindingAsync(Arg.Any<BindingRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TaskCanceledException("the client gave up"));

        var result = await Store().GetAsync("c", "f", CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileStoreUnavailable);
    }

    [Fact]
    public async Task Put_CancelledWithoutTheCallerAskingForIt_IsFileStoreUnavailable()
    {
        _dapr.InvokeBindingAsync(Arg.Any<BindingRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TaskCanceledException("the client gave up"));

        var result = await Store().PutAsync("c", "f", new byte[] { 1 }, null, CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileStoreUnavailable);
    }

    [Fact]
    public async Task Put_CancelledByTheCaller_PassesTheCancellationOn()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        _dapr.InvokeBindingAsync(Arg.Any<BindingRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException(cts.Token));

        await Should.ThrowAsync<OperationCanceledException>(() => Store().PutAsync("c", "f", new byte[] { 1 }, null, cts.Token));
    }
}
