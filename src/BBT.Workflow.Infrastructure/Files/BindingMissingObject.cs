using Grpc.Core;

namespace BBT.Workflow.Files;

/// <summary>
/// Tells an object that is gone from the store apart from a store that failed, on a binding <c>get</c>. Dapr has no
/// "not found" status for an output binding: daprd answers both with gRPC <c>Internal</c> and the text
/// <c>error invoking output binding &lt;name&gt;: &lt;component error&gt;</c>, so the component's own error is the only
/// signal, and it differs per binding type. Only the texts below are a missing object; every other failure (a missing
/// bucket, a missing component, a timeout, an unknown binding type) stays a store failure.
/// </summary>
/// <remarks>
/// Measured against daprd 1.16.19 and 1.18.0: <c>bindings.aws.s3</c> answers <c>object not found</c> for
/// <c>NoSuchKey</c> (and a different text for <c>NoSuchBucket</c>); <c>bindings.localstorage</c> answers
/// <c>file not found: &lt;absolute path&gt;</c>. Local storage cannot tell a deleted file from a root path whose volume
/// is not mounted: both are a file that is not there. The texts are Dapr's internal wording, not an API:
/// <c>DaprBindingMissingObjectContractTests</c> runs the store against a real sidecar and fails when they change.
/// </remarks>
internal static class BindingMissingObject
{
    private const string InvokeFailure = "error invoking output binding ";
    private const string S3ObjectNotFound = "object not found";
    private const string LocalStorageFileNotFound = "file not found: ";

    /// <summary>The component's reason when it says the object does not exist; <c>null</c> for any other failure.</summary>
    internal static string? ReasonOf(Exception exception, string component)
    {
        for (var e = (Exception?)exception; e is not null; e = e.InnerException)
        {
            if (e is not RpcException rpc)
                continue;

            var prefix = $"{InvokeFailure}{component}: ";
            var detail = rpc.Status.Detail;
            if (detail is null || !detail.StartsWith(prefix, StringComparison.Ordinal))
                return null;

            var reason = detail[prefix.Length..];
            return IsMissingObject(reason) ? reason : null;
        }

        return null;
    }

    private static bool IsMissingObject(string reason)
        => string.Equals(reason, S3ObjectNotFound, StringComparison.Ordinal)
           || reason.StartsWith(LocalStorageFileNotFound, StringComparison.Ordinal);
}
