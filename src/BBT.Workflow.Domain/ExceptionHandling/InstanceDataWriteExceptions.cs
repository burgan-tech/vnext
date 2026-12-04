using BBT.Aether;
using BBT.Aether.ExceptionHandling;
using BBT.Workflow.Logging;

namespace BBT.Workflow.ExceptionHandling;

/// <summary>
/// The per-instance <c>FOR UPDATE</c> row lock guarding an InstanceData write could not be
/// acquired within <c>lock_timeout</c> — a concurrent writer (typically an updateData request
/// racing a running pipeline) held it for the whole wait budget. Transient: the caller can
/// retry. Maps to HTTP 409.
/// </summary>
public class InstanceDataLockTimeoutException(Guid instanceId) : UserFriendlyException(
    code: WorkflowErrorCodes.InstanceDataLockTimeout,
    message: $"Instance data write lock could not be acquired for instance \"{instanceId}\"; a concurrent write is in progress");

/// <summary>
/// An InstanceData write statement exceeded <c>statement_timeout</c> and was cancelled by
/// PostgreSQL. Transient server-side pressure: the transaction was rolled back and the caller
/// can retry. Maps to HTTP 503 so retrying relays treat it as transient.
/// </summary>
public class InstanceDataWriteTimeoutException(Guid instanceId) : UserFriendlyException(
    code: WorkflowErrorCodes.InstanceDataWriteTimeout,
    message: $"Instance data write timed out for instance \"{instanceId}\"");

/// <summary>
/// An <c>x-encryption.type: "encrypt"</c> value of the instance cannot be decrypted with this host's
/// keyring. The engine refuses to act on the token string; restoring the key recovers. Maps to HTTP 503.
/// </summary>
public class EncryptionKeyUnavailableException(Guid instanceId, string path) : UserFriendlyException(
    code: WorkflowErrorCodes.EncryptionKeyUnavailable,
    message: $"An encrypted field of instance \"{instanceId}\" cannot be decrypted (path \"{path}\"); its key is not available on this host")
{
    /// <summary>The first undecryptable path.</summary>
    public string Path { get; } = path;
}

/// <summary>
/// A write handed the InstanceData funnel a JSON value that is not an object — a mapping output that returned an array,
/// a string, a number or a boolean. Instance data is a JSON object that every write is merged into key by key; a
/// non-object would have replaced the whole document, so the write is refused and nothing is stored. The funnel's
/// backstop: client bodies are refused earlier at intake, transition and start mapping outputs in the transition data
/// mapper, task outputs in the task engine — all with the same code, as Results. What still reaches this exception (a
/// SubFlow output mapping, reported as <c>SubFlowOutputMappingFailed</c>) fails that write. The value is never echoed.
/// Carries its own HTTP 400 — the status the same code has as a Result — so it needs no entry in the error-code map.
/// </summary>
public class InstanceDataNotAnObjectException(Guid instanceId, System.Text.Json.JsonValueKind kind) : UserFriendlyException(
    code: WorkflowErrorCodes.InstanceDataNotAnObject,
    message: $"Instance data of \"{instanceId}\" must stay a JSON object; this write carried a JSON " +
             $"{WorkflowErrors.DescribeKind(kind)} (a mapping or task output must return an object)"), IHasHttpStatusCode
{
    /// <summary>The JSON kind the write carried.</summary>
    public System.Text.Json.JsonValueKind Kind { get; } = kind;

    /// <inheritdoc />
    public int HttpStatusCode => (int)System.Net.HttpStatusCode.BadRequest;
}

/// <summary>
/// A request introduced a string carrying the reserved <c>ENCRYPTED:AES256:</c> prefix at a path where it is not
/// the token already stored. The value itself is never echoed. Maps to HTTP 400.
/// </summary>
public class EncryptedValueReservedException(string path) : UserFriendlyException(
    code: WorkflowErrorCodes.EncryptedValueReserved,
    message: $"The value at \"{path}\" carries a reserved x-encryption prefix (\"ENCRYPTED:AES256:\" or \"HASHED:\"); only the value already stored at that path may be sent back")
{
    /// <summary>The offending path.</summary>
    public string Path { get; } = path;
}

/// <summary>
/// The master schema could not be resolved while field encryption is configured; the write is refused so that
/// nothing is stored in plaintext by accident. Transient. Maps to HTTP 503.
/// </summary>
public class EncryptionSchemaUnavailableException(string schemaKey) : UserFriendlyException(
    code: WorkflowErrorCodes.EncryptionSchemaUnavailable,
    message: $"Master schema \"{schemaKey}\" could not be resolved; the instance data write is refused because field encryption is configured")
{
}

/// <summary>
/// The write funnel refused a JSON Patch write (vnext#1233) before persisting anything: an operation does not fit the
/// head it read under the row lock, or the caller's check of the result (<see cref="Instances.InstanceDataPatch.VerifyResult"/>)
/// failed. Carries the refusal as the caller answers it; its message names the operation and path, never a value. The
/// lock transaction (or savepoint) is rolled back. Maps by its code (<c>Instance:100059</c>–<c>100061</c>).
/// </summary>
public class InstanceDataPatchRefusedException(BBT.Aether.Results.Error error) : UserFriendlyException(
    code: error.Code ?? WorkflowErrorCodes.JsonPatchInvalid,
    message: error.Message ?? "The JSON Patch document was refused")
{
    /// <summary>The refusal, as the transition answers it.</summary>
    public BBT.Aether.Results.Error Error { get; } = error;
}
