using BBT.Aether.AspNetCore.Results;
using BBT.Aether.Results;
using BBT.Workflow.Authorization;
using BBT.Workflow.Definitions.Functions;
using BBT.Workflow.Files;
using BBT.Workflow.Logging;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace BBT.Workflow.Controllers.Instances;

/// <summary>
/// Handles the <c>file</c> system function: <c>functions/file?file=&lt;guid&gt;</c> returns the raw bytes of an
/// x-storage file of THIS instance (latest data only, no subflow descent). Authorization lives in the engine:
/// the state's <c>queryRoles</c> (403) and the path's <c>x-roles</c> (404).
/// </summary>
/// <remarks>
/// The response is never reused without asking: <c>Cache-Control: private, no-cache</c> with the handle's strong
/// <c>ETag</c>. A revalidation runs the authorization again, so a caller whose role was revoked gets 403/404 instead of
/// the copy its browser kept; an unchanged file still answers 304 without a store read. <c>HEAD</c> is answered from
/// the stored handle alone.
/// </remarks>
public sealed class FileFunctionHandler(IInstanceFileAppService fileAppService) : IInstanceFunctionHandler
{
    public string FunctionType => FunctionTypeConst.File;

    /// <inheritdoc />
    public IReadOnlyList<string> AllowedVerbs => SystemFunctionVerbs.GetAndHead;

    public async Task<IActionResult> HandleAsync(
        InstanceFunctionRequest request, CancellationToken cancellationToken)
    {
        var file = request.QueryParameters.GetOrDefault("file");
        if (string.IsNullOrWhiteSpace(file))
        {
            return Result.Fail(WorkflowErrors.FileReferenceInvalid("file", "the 'file' query parameter is required"))
                .ToActionResult(request.HttpContext);
        }

        var fileRequest = new InstanceFileRequest(
            request.Domain,
            request.Workflow,
            request.Instance,
            file,
            request.IfNoneMatch,
            new AuthorizationRequestContext(request.Headers, request.QueryParameters))
        {
            // Decided next to If-None-Match, before the store is read; an unparseable date is ignored (RFC 9110).
            IfModifiedSince = request.HttpContext.Request.GetTypedHeaders().IfModifiedSince,
        };
        // A HEAD has no body: it is answered from the stored handle and the store is never read.
        var isHead = HttpMethods.IsHead(request.HttpContext.Request.Method);
        var result = isHead
            ? await fileAppService.StatAsync(fileRequest, cancellationToken)
            : await fileAppService.OpenAsync(fileRequest, cancellationToken);
        if (!result.IsSuccess)
            return Result.Fail(result.Error).ToActionResult(request.HttpContext);

        var content = result.Value!;
        var contentType = ContentTypeOf(content.Handle.MimeType);
        var headers = request.HttpContext.Response.Headers;
        // Who may read a file can change while its bytes cannot: a stored copy is revalidated on every use, and the
        // revalidation runs queryRoles and x-roles again before it answers 304.
        headers[HeaderNames.CacheControl] = CacheControl;
        headers[HeaderNames.XContentTypeOptions] = "nosniff";
        // The media type is client-declared: the response never runs as a document of this origin (sandboxed, no
        // sub-resources), and an active type (HTML, SVG, XML, script) is only ever downloaded, never rendered inline.
        headers[HeaderNames.ContentSecurityPolicy] = ContentSecurityPolicy;
        var disposition = new ContentDispositionHeaderValue(IsActive(contentType) ? "attachment" : "inline");
        if (!string.IsNullOrWhiteSpace(content.Handle.Name))
            disposition.SetHttpFileName(SafeFileName(content.Handle.Name));
        headers[HeaderNames.ContentDisposition] = disposition.ToString();

        var etag = new EntityTagHeaderValue($"\"{content.Handle.ETag}\"");
        if (content.NotModified)
        {
            headers[HeaderNames.ETag] = etag.ToString();
            if (content.LastModified is { } modified)
                headers[HeaderNames.LastModified] = HeaderUtilities.FormatDate(modified);
            return new StatusCodeResult(StatusCodes.Status304NotModified);
        }

        // Compression and Range do not mix (the middleware would gzip the already-sliced 206 body); a
        // pre-set Content-Encoding makes ResponseCompression skip this response (text/plain, svg, json, xml).
        headers[HeaderNames.ContentEncoding] = "identity";

        // FileStreamResult handles Range (206/416), If-Range, If-Match / If-Unmodified-Since (412) and Accept-Ranges
        // over the seekable stream, and disposes it. The stream is the verified object the Dapr binding answered (a range is a slice of it). For HEAD the
        // executor only asks the stream for its length, so the handle's size gives the same headers as a GET.
        var body = isHead ? new LengthOnlyStream(content.Handle.Size) : content.Content!;
        return new FileStreamResult(body, contentType)
        {
            EntityTag = etag,
            LastModified = content.LastModified,
            EnableRangeProcessing = true,
        };
    }

    internal const string CacheControl = "private, no-cache";
    internal const string ContentSecurityPolicy = "sandbox; default-src 'none'";
    private const string OctetStream = "application/octet-stream";

    private static readonly HashSet<string> ActiveMediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "text/html", "application/xhtml+xml", "image/svg+xml", "text/xml", "application/xml",
        "text/javascript", "application/javascript",
    };

    /// <summary>The stored media type when it parses, else <c>application/octet-stream</c> (never a 500).</summary>
    internal static string ContentTypeOf(string? mimeType)
        => !string.IsNullOrWhiteSpace(mimeType)
           && MediaTypeHeaderValue.TryParse(mimeType, out var parsed)
           && parsed.MediaType.HasValue
           && parsed.MediaType.Value.Contains('/')
            ? parsed.ToString()
            : OctetStream;

    /// <summary>Types a browser would execute or render as a document: always served as an attachment.</summary>
    internal static bool IsActive(string contentType)
    {
        if (!MediaTypeHeaderValue.TryParse(contentType, out var parsed) || !parsed.MediaType.HasValue)
            return false;
        var mediaType = parsed.MediaType.Value!;
        return ActiveMediaTypes.Contains(mediaType) || mediaType.EndsWith("+xml", StringComparison.OrdinalIgnoreCase);
    }

    // Control characters (CR/LF included) never reach a header; quotes and non-ASCII are escaped by SetHttpFileName.
    private static string SafeFileName(string name)
        => name.Any(char.IsControl) ? new string(name.Select(c => char.IsControl(c) ? '_' : c).ToArray()) : name;

    /// <summary>
    /// A seekable stream with a length and no content: what the file executor needs to write the headers of a HEAD
    /// (<c>Content-Length</c>, <c>Range</c>, preconditions) exactly as for a GET. It cannot be read, so a code path that
    /// tried to serve bytes from it fails instead of sending an empty file.
    /// </summary>
    private sealed class LengthOnlyStream(long length) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length { get; } = Math.Max(0, length);
        public override long Position { get; set; }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            _ => Length + offset,
        };
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
