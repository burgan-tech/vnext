using System;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BBT.Workflow.Files;
using Dapr.Client;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Infrastructure.Tests.Files;

/// <summary>
/// The contract <c>BindingMissingObject</c> depends on, against a real sidecar: the production
/// <see cref="DaprBindingFileBlobStore"/> over a real <see cref="DaprClient"/> (gRPC) and daprd, with an S3 binding
/// (an S3-compatible server) and a local storage binding. Dapr has no "not found" status for an output binding, so a missing object is
/// recognised by the component's error text — an internal message, not an API. The unit tests pin our side of that text;
/// this pins Dapr's, so a sidecar that words it differently fails here instead of silently turning a missing object back
/// into a 503.
/// </summary>
/// <remarks>
/// <see cref="SidecarFixture.DaprdImage"/> is the sidecar version this was last run against. Raise it together with the
/// sidecar the environments run (the compose files and the Helm chart do not pin one).
/// </remarks>
public sealed class DaprBindingMissingObjectContractTests(DaprBindingMissingObjectContractTests.SidecarFixture sidecar)
    : IClassFixture<DaprBindingMissingObjectContractTests.SidecarFixture>
{
    private const string S3 = "blob-s3";
    private const string LocalStorage = "blob-local";
    private const string S3WithoutItsBucket = "blob-s3-nobucket";

    private DaprBindingFileBlobStore Store() => new(
        sidecar.Client,
        Options.Create(new FileStorageOptions { KeyPrefix = "vnext-runtime/" }),
        NullLogger<DaprBindingFileBlobStore>.Instance);

    [Theory]
    [InlineData(S3)]
    [InlineData(LocalStorage)]
    public async Task Get_OfAnObjectTheStoreDoesNotHold_IsFileObjectMissing(string component)
    {
        var store = Store();
        var stored = Guid.NewGuid().ToString("D");

        // Before anything was stored under the prefix (local storage: the directory does not exist yet) ...
        var beforeAnyWrite = await store.GetAsync(component, Guid.NewGuid().ToString("D"), CancellationToken.None);
        // ... and next to an object that is there.
        var put = await store.PutAsync(component, stored, new byte[] { 1, 2, 3 }, "application/pdf", CancellationToken.None);
        var present = await store.GetAsync(component, stored, CancellationToken.None);
        var missing = await store.GetAsync(component, Guid.NewGuid().ToString("D"), CancellationToken.None);

        put.IsSuccess.ShouldBeTrue();
        present.Value.ShouldBe(new byte[] { 1, 2, 3 });
        beforeAnyWrite.Error.Code.ShouldBe(WorkflowErrorCodes.FileObjectMissing);
        missing.Error.Code.ShouldBe(WorkflowErrorCodes.FileObjectMissing);
    }

    [Theory]
    [InlineData(S3WithoutItsBucket)]
    [InlineData("no-such-binding")]
    public async Task Get_FromAStoreThatCannotAnswer_StaysFileStoreUnavailable(string component)
    {
        var result = await Store().GetAsync(component, Guid.NewGuid().ToString("D"), CancellationToken.None);

        result.Error.Code.ShouldBe(WorkflowErrorCodes.FileStoreUnavailable);
    }

    /// <summary>
    /// One daprd with the three bindings, and the S3-compatible server its S3 bindings talk to. The server only has to
    /// answer the standard <c>NoSuchKey</c> / <c>NoSuchBucket</c> errors: the wording under test is the one Dapr's
    /// binding gives them. (MinIO, which the texts were first measured against, no longer publishes a pullable image.)
    /// </summary>
    public sealed class SidecarFixture : IAsyncLifetime
    {
        public const string DaprdImage = "daprio/daprd:1.18.0";
        private const string S3Image = "adobe/s3mock:4.7.0";

        private const string S3Host = "s3";
        private const int S3Port = 9090;
        private const string AccessKey = "contractaccess";
        private const string SecretKey = "contractsecret123";
        private const string Bucket = "contract";
        private const int DaprHttpPort = 3500;
        private const int DaprGrpcPort = 50001;

        private INetwork _network = null!;
        private IContainer _s3 = null!;
        private IContainer _daprd = null!;

        public DaprClient Client { get; private set; } = null!;

        async Task IAsyncLifetime.InitializeAsync()
        {
            _network = new NetworkBuilder().Build();
            await _network.CreateAsync();

            _s3 = new ContainerBuilder()
                .WithImage(S3Image)
                .WithNetwork(_network)
                .WithNetworkAliases(S3Host)
                .WithEnvironment("COM_ADOBE_TESTING_S3MOCK_STORE_INITIAL_BUCKETS", Bucket)
                .WithPortBinding(S3Port, assignRandomHostPort: true)
                // Listing the buckets answers 200 once the server is up.
                .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(S3Port).ForPath("/")))
                .Build();
            await _s3.StartAsync();

            _daprd = new ContainerBuilder()
                .WithImage(DaprdImage)
                .WithNetwork(_network)
                .WithResourceMapping(Encoding.UTF8.GetBytes(S3Component(S3, Bucket)), "/components/s3.yaml")
                .WithResourceMapping(
                    Encoding.UTF8.GetBytes(S3Component(S3WithoutItsBucket, "no-such-bucket")), "/components/s3-nobucket.yaml")
                .WithResourceMapping(Encoding.UTF8.GetBytes(LocalStorageComponent), "/components/local.yaml")
                .WithCommand(
                    "./daprd", "--app-id", "file-store-contract", "--resources-path", "/components",
                    "--dapr-http-port", DaprHttpPort.ToString(), "--dapr-grpc-port", DaprGrpcPort.ToString())
                .WithPortBinding(DaprHttpPort, assignRandomHostPort: true)
                .WithPortBinding(DaprGrpcPort, assignRandomHostPort: true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r
                    .ForPort(DaprHttpPort).ForPath("/v1.0/healthz/outbound").ForStatusCode(HttpStatusCode.NoContent)))
                .Build();
            await _daprd.StartAsync();

            Client = new DaprClientBuilder()
                .UseGrpcEndpoint($"http://{_daprd.Hostname}:{_daprd.GetMappedPublicPort(DaprGrpcPort)}")
                .Build();
        }

        async Task IAsyncLifetime.DisposeAsync()
        {
            Client?.Dispose();
            if (_daprd is not null)
                await _daprd.DisposeAsync();
            if (_s3 is not null)
                await _s3.DisposeAsync();
            if (_network is not null)
                await _network.DisposeAsync();
        }

        private static string S3Component(string name, string bucket) => $"""
            apiVersion: dapr.io/v1alpha1
            kind: Component
            metadata:
              name: {name}
            spec:
              type: bindings.aws.s3
              version: v1
              metadata:
                - name: bucket
                  value: {bucket}
                - name: region
                  value: us-east-1
                - name: endpoint
                  value: http://{S3Host}:{S3Port}
                - name: accessKey
                  value: {AccessKey}
                - name: secretKey
                  value: {SecretKey}
                - name: forcePathStyle
                  value: "true"
                - name: disableSSL
                  value: "true"
            """;

        // daprd runs as a non-root user: /tmp is the directory of its image that it can write to.
        private const string LocalStorageComponent = """
            apiVersion: dapr.io/v1alpha1
            kind: Component
            metadata:
              name: blob-local
            spec:
              type: bindings.localstorage
              version: v1
              metadata:
                - name: rootPath
                  value: /tmp
            """;
    }
}
