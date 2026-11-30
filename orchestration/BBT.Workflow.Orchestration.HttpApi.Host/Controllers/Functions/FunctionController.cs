using System.Text.Json;
using BBT.Aether.AspNetCore.Controllers;
using BBT.Aether.AspNetCore.Results;
using BBT.Aether.Results;
using BBT.Aether.Users;
using BBT.Workflow.Authorization;
using BBT.Workflow.Definitions.Functions;
using BBT.Workflow.Functions;
using BBT.Workflow.Instances;
using BBT.Workflow.Instances.DTOs;
using BBT.Workflow.Logging;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;

namespace BBT.Workflow.Controllers.Instances;

/// <summary>
/// Controller for handling workflow function operations
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}")]
[ServiceFilter(typeof(ResponseHeaderFilter))]
public sealed class FunctionController(
    IFunctionAppService functionAppService,
    IFunctionInfoAppService functionInfoAppService,
    IFunctionMetricsAppService functionMetricsAppService,
    ICurrentUser currentUser,
    IInstanceFunctionHandlerFactory handlerFactory,
    IDomainFunctionHandlerFactory domainHandlerFactory,
    IAuthorizeAppService authorizeAppService) : AetherControllerBase
{
    /// <summary>The workflow-scoped <c>authorize</c> type that asks whether the caller may start an instance.</summary>
    private const string AuthorizeTypeInstance = "instance";

    /// <summary>The documented media type of a file download; the response carries the file's stored type.</summary>
    private const string BinaryContentType = "application/octet-stream";

    /// <summary>
    /// Workflow-scoped <c>authorize</c>: answers whether the caller may START an instance of the
    /// workflow, from the workflow's own <c>startTransition.roles</c>. There is no instance to address
    /// before a start, so a gateway gates <c>POST .../instances/start</c> with this call.
    /// <c>type=instance</c> ("may this caller start an instance?") is the only supported type today; the
    /// parameter exists so other workflow-scoped questions can be added. The caller's roles are resolved exactly as on the
    /// instance-scoped <c>authorize</c>.
    /// </summary>
    /// <param name="domain">Domain of the workflow.</param>
    /// <param name="workflow">Workflow key.</param>
    /// <param name="type">What is authorized. Supported: <c>instance</c> (start a new instance). Ordinal; required.</param>
    /// <param name="role">Optional role parameter, composed as on the instance-scoped endpoint.</param>
    /// <param name="version">Optional workflow version; the same version the start request would use.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <response code="200">The caller may start an instance.</response>
    /// <response code="400">The <c>type</c> is missing or unsupported (<c>Authorization:110005</c>).</response>
    /// <response code="403">The caller may not start an instance.</response>
    /// <response code="404">Workflow or version not found.</response>
    [HttpGet("{domain}/workflows/{workflow}/functions/authorize")]
    public async Task<IActionResult> AuthorizeStartAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromQuery] string? type = null,
        [FromQuery] string? role = null,
        [FromQuery] string? version = null,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(type, AuthorizeTypeInstance, StringComparison.Ordinal))
            return FromResult(Result<AuthorizeOutput>.Fail(WorkflowErrors.AuthorizeUnsupportedType(type)));

        var binding = HttpContext.GetRequestBindingContext();
        var routeValues = HttpContext.GetRouteData()?.Values
            .ToDictionary(kv => kv.Key, kv => kv.Value?.ToString());
        var requestContext = new AuthorizationRequestContext(binding.Headers, binding.QueryParameters, routeValues);

        var result = await authorizeAppService.GetStartAuthorizeResultAsync(
            domain, workflow, role, version, requestContext, cancellationToken);

        if (!result.IsSuccess || result.Value!.Allowed)
            return result.ToActionResult(HttpContext);

        return new ObjectResult(result.Value) { StatusCode = 403 };
    }

    /// <summary>
    /// Paged execution metrics for a domain-registered function (vnext-client-sdk-core#60, item D):
    /// its recent runs (newest first) plus a window summary (count / p50 / p95 / failure-rate). A
    /// function is not record-based, so this is a paged execution series, not an attempts model.
    /// </summary>
    [HttpGet("{domain}/functions/{function}/metrics")]
    public async Task<IActionResult> GetDomainFunctionMetricsAsync(
        [FromRoute] string domain,
        [FromRoute] string function,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] bool? succeeded = null,
        CancellationToken cancellationToken = default)
    {
        var input = new GetFunctionMetricsInput
        {
            Domain = domain,
            Workflow = null,
            FunctionKey = function,
            Page = page,
            PageSize = pageSize,
            From = from,
            To = to,
            Succeeded = succeeded
        };

        var response = await functionMetricsAppService.GetFunctionMetricsAsync(input, cancellationToken);
        return FromResult(response);
    }

    /// <summary>
    /// The flow-scoped sibling of <see cref="GetDomainFunctionMetricsAsync"/> — the same shape,
    /// narrowed to executions that ran under the given workflow.
    /// </summary>
    [HttpGet("{domain}/workflows/{workflow}/functions/{function}/metrics")]
    public async Task<IActionResult> GetFlowFunctionMetricsAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string function,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] bool? succeeded = null,
        CancellationToken cancellationToken = default)
    {
        var input = new GetFunctionMetricsInput
        {
            Domain = domain,
            Workflow = workflow,
            FunctionKey = function,
            Page = page,
            PageSize = pageSize,
            From = from,
            To = to,
            Succeeded = succeeded
        };

        var response = await functionMetricsAppService.GetFunctionMetricsAsync(input, cancellationToken);
        return FromResult(response);
    }

    [HttpGet("{domain}/functions")]
    public async Task<IActionResult> GetDomainFunctionsAsync(
        [FromRoute] string domain,
        CancellationToken cancellationToken = default)
    {
        var response = await functionAppService.GetFunctionsAsync(domain, cancellationToken);
        return FromResult(response);
    }

    [HttpGet("{domain}/functions/{function}")]
    public async Task<IActionResult> GetFunctionByKeyAsync(
        [FromRoute] string domain,
        [FromRoute] string function,
        [FromQuery] string? version = null,
        CancellationToken cancellationToken = default)
    {
        var requestContext = HttpContext.GetRequestBindingContext();

        var request = new DomainFunctionRequest(
            domain,
            function,
            version,
            requestContext.Headers,
            requestContext.QueryParameters,
            HttpContext);

        var handler = domainHandlerFactory.Get(function.ToLowerInvariant());
        if (IsVerbRejected(handler.AllowedVerbs))
            return VerbNotAllowed(handler.FunctionType, handler.AllowedVerbs!);

        return await handler.HandleAsync(request, cancellationToken);
    }

    /// <summary>
    /// Describes a domain-scoped function: whether the caller may run it, with which verbs, and the
    /// view and schema contracts that apply - as hyperlinks, in the state function's style.
    /// Only custom (sys-functions) functions are describable; built-in system functions return 404.
    /// </summary>
    [HttpGet("{domain}/functions/{function}/info")]
    public async Task<IActionResult> GetDomainFunctionInfoAsync(
        [FromRoute] string domain,
        [FromRoute] string function,
        [FromQuery] string? version = null,
        CancellationToken cancellationToken = default)
    {
        var requestContext = HttpContext.GetRequestBindingContext();

        var result = await functionInfoAppService.GetInfoByKeyAsync(
            domain, function, version,
            requestContext.Headers, requestContext.QueryParameters, cancellationToken);

        return FromResult(result);
    }

    /// <summary>
    /// Returns the view a domain-scoped function's <c>inputView</c> or <c>outputView</c> resolves to
    /// for this request. Rules are re-evaluated on every call.
    /// </summary>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpGet("{domain}/functions/{function}/view")]
    public async Task<IActionResult> GetDomainFunctionViewAsync(
        [FromRoute] string domain,
        [FromRoute] string function,
        [FromQuery] string? target = null,
        [FromQuery] string? version = null,
        CancellationToken cancellationToken = default)
    {
        var requestContext = HttpContext.GetRequestBindingContext();

        var result = await functionInfoAppService.GetViewByKeyAsync(
            domain, function, target ?? string.Empty, version,
            requestContext.Headers, requestContext.QueryParameters, cancellationToken);

        return FromResult(result);
    }

    /// <summary>
    /// Returns the schema a domain-scoped function's <c>inputSchema</c> or <c>outputSchema</c>
    /// resolves to for this request.
    /// </summary>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpGet("{domain}/functions/{function}/schema")]
    public async Task<IActionResult> GetDomainFunctionSchemaAsync(
        [FromRoute] string domain,
        [FromRoute] string function,
        [FromQuery] string? target = null,
        [FromQuery] string? version = null,
        CancellationToken cancellationToken = default)
    {
        var requestContext = HttpContext.GetRequestBindingContext();

        var result = await functionInfoAppService.GetSchemaByKeyAsync(
            domain, function, target ?? string.Empty, version,
            requestContext.Headers, requestContext.QueryParameters, cancellationToken);

        return FromResult(result);
    }

    /// <summary>
    /// Describes a function in the context of a workflow instance. Serves functions of every scope,
    /// and resolves contract rules against the instance's current data.
    /// </summary>
    [HttpGet("{domain}/workflows/{workflow}/instances/{instance}/functions/{function}/info")]
    public async Task<IActionResult> GetInstanceFunctionInfoAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromRoute] string function,
        CancellationToken cancellationToken = default)
    {
        var requestContext = HttpContext.GetRequestBindingContext();

        var result = await functionInfoAppService.GetInfoByInstanceAsync(
            domain, workflow, instance, function,
            requestContext.Headers, requestContext.QueryParameters, cancellationToken);

        return FromResult(result);
    }

    /// <summary>
    /// Returns the view an instance-bound function's <c>inputView</c> or <c>outputView</c> resolves to
    /// for this request.
    /// </summary>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpGet("{domain}/workflows/{workflow}/instances/{instance}/functions/{function}/view")]
    public async Task<IActionResult> GetInstanceFunctionViewAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromRoute] string function,
        [FromQuery] string? target = null,
        CancellationToken cancellationToken = default)
    {
        var requestContext = HttpContext.GetRequestBindingContext();

        var result = await functionInfoAppService.GetViewByInstanceAsync(
            domain, workflow, instance, function, target ?? string.Empty,
            requestContext.Headers, requestContext.QueryParameters, cancellationToken);

        return FromResult(result);
    }

    /// <summary>
    /// Returns the schema an instance-bound function's <c>inputSchema</c> or <c>outputSchema</c>
    /// resolves to for this request.
    /// </summary>
    [ApiExplorerSettings(IgnoreApi = true)]
    [HttpGet("{domain}/workflows/{workflow}/instances/{instance}/functions/{function}/schema")]
    public async Task<IActionResult> GetInstanceFunctionSchemaAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromRoute] string function,
        [FromQuery] string? target = null,
        CancellationToken cancellationToken = default)
    {
        var requestContext = HttpContext.GetRequestBindingContext();

        var result = await functionInfoAppService.GetSchemaByInstanceAsync(
            domain, workflow, instance, function, target ?? string.Empty,
            requestContext.Headers, requestContext.QueryParameters, cancellationToken);

        return FromResult(result);
    }

    [HttpGet("{domain}/workflows/{workflow}/instances/{instance}/functions/{function}")]
    public async Task<IActionResult> GetFunctionWithInstanceAsync(
        [FromRoute] string domain,
        [FromRoute] string function,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromQuery] FunctionQueryParameters parameters,
        [FromHeader(Name = "If-None-Match")] string? ifNoneMatch,
        CancellationToken cancellationToken = default)
    {
        var requestContext = HttpContext.GetRequestBindingContext();
        var functionType = function.ToLowerInvariant();

        var handler = handlerFactory.Get(functionType);
        if (handler != null)
        {
            if (IsVerbRejected(handler.AllowedVerbs))
                return VerbNotAllowed(handler.FunctionType, handler.AllowedVerbs);

            var request = new InstanceFunctionRequest(
                domain,
                workflow,
                instance,
                parameters,
                ifNoneMatch,
                requestContext.Headers,
                requestContext.QueryParameters,
                currentUser,
                HttpContext);

            return await handler.HandleAsync(request, cancellationToken);
        }

        var result = await functionAppService.GetFunctionByInstanceAsync(
            function, workflow, domain, instance,
            requestContext.Headers, requestContext.QueryParameters, null, HttpContext.Request.Method, cancellationToken);

        return FunctionResponseActionResultMapper.ToActionResult(result, HttpContext);
    }

    /// <summary>
    /// The <c>file</c> system function: the raw bytes of an x-storage file of this instance. Declared on its own
    /// (the literal route wins over <c>functions/{function}</c>) so the API description shows a binary download
    /// and <c>HEAD</c>, which answers the same headers (incl. <c>Content-Length</c>) from the stored handle, without
    /// a body and without reading the store.
    /// </summary>
    /// <param name="domain">Domain of the workflow.</param>
    /// <param name="workflow">Workflow key.</param>
    /// <param name="instance">Instance id or key.</param>
    /// <param name="file">The handle's <c>file</c> id (a GUID), as stored in the instance's data. Required.</param>
    /// <param name="parameters">Common function query parameters.</param>
    /// <param name="ifNoneMatch">The quoted <c>eTag</c> of the handle; a match answers 304 without a store read.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <response code="200">The file's bytes (<c>GET</c>) or its headers (<c>HEAD</c>).</response>
    /// <response code="206">The requested byte range.</response>
    /// <response code="304">The caller's copy is current; authorization was checked again.</response>
    /// <response code="400">The <c>file</c> parameter is missing (<c>Instance:100048</c>).</response>
    /// <response code="403">The state's <c>queryRoles</c> deny the caller.</response>
    /// <response code="404">
    /// The instance does not reference the file, or its path is hidden from the caller (<c>Instance:100049</c>);
    /// or the file is referenced but the store answered that its object does not exist (<c>Instance:100056</c>,
    /// <c>GET</c> only; do not auto-retry).
    /// </response>
    /// <response code="412">
    /// An <c>If-Match</c> or <c>If-Unmodified-Since</c> precondition failed. <c>Last-Modified</c> moves forward when a
    /// newer data version carries the same file, so prefer the <c>ETag</c> for a precondition.
    /// </response>
    /// <response code="416">The requested range is outside the file.</response>
    /// <response code="503">The file store or the master schema is unavailable; retry.</response>
    [HttpGet("{domain}/workflows/{workflow}/instances/{instance}/functions/file")]
    [HttpHead("{domain}/workflows/{workflow}/instances/{instance}/functions/file")]
    [ProducesResponseType(typeof(FileStreamResult), StatusCodes.Status200OK, BinaryContentType)]
    [ProducesResponseType(typeof(FileStreamResult), StatusCodes.Status206PartialContent, BinaryContentType)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(StatusCodes.Status416RangeNotSatisfiable)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public Task<IActionResult> FileFunctionAsync(
        [FromRoute] string domain,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromQuery] string? file,
        [FromQuery] FunctionQueryParameters parameters,
        [FromHeader(Name = "If-None-Match")] string? ifNoneMatch,
        CancellationToken cancellationToken = default)
    {
        // Bound for the API description only: the handler reads it from the request's query parameters.
        _ = file;
        return GetFunctionWithInstanceAsync(
            domain, FunctionTypeConst.File, workflow, instance, parameters, ifNoneMatch, cancellationToken);
    }

    [HttpPost("{domain}/functions/{function}")]
    [HttpPatch("{domain}/functions/{function}")]
    [HttpDelete("{domain}/functions/{function}")]
    public async Task<IActionResult> InvokeDomainFunctionAsync(
        [FromRoute] string domain,
        [FromRoute] string function,
        [FromBody] JsonElement? body = null,
        [FromQuery] string? version = null,
        CancellationToken cancellationToken = default)
    {
        var requestContext = HttpContext.GetRequestBindingContext();

        var request = new DomainFunctionRequest(
            domain,
            function,
            version,
            requestContext.Headers,
            requestContext.QueryParameters,
            HttpContext,
            body);

        var handler = domainHandlerFactory.Get(function.ToLowerInvariant());
        if (IsVerbRejected(handler.AllowedVerbs))
            return VerbNotAllowed(handler.FunctionType, handler.AllowedVerbs!);

        return await handler.HandleAsync(request, cancellationToken);
    }

    [HttpPost("{domain}/workflows/{workflow}/instances/{instance}/functions/{function}")]
    [HttpPatch("{domain}/workflows/{workflow}/instances/{instance}/functions/{function}")]
    [HttpDelete("{domain}/workflows/{workflow}/instances/{instance}/functions/{function}")]
    public async Task<IActionResult> InvokeInstanceFunctionAsync(
        [FromRoute] string domain,
        [FromRoute] string function,
        [FromRoute] string workflow,
        [FromRoute] string instance,
        [FromQuery] FunctionQueryParameters parameters,
        [FromBody] JsonElement? body = null,
        CancellationToken cancellationToken = default)
    {
        var requestContext = HttpContext.GetRequestBindingContext();
        var functionType = function.ToLowerInvariant();

        // A system function answers only the verbs it declares (today each one is a read). Its handler never looks at
        // the verb, so an undeclared one that reached it would be answered like a GET (a "DELETE functions/file" used
        // to return 200 with the bytes).
        var handler = handlerFactory.Get(functionType);
        if (handler != null)
        {
            if (IsVerbRejected(handler.AllowedVerbs))
                return VerbNotAllowed(handler.FunctionType, handler.AllowedVerbs);

            var request = new InstanceFunctionRequest(
                domain,
                workflow,
                instance,
                parameters,
                null,
                requestContext.Headers,
                requestContext.QueryParameters,
                currentUser,
                HttpContext,
                body);

            return await handler.HandleAsync(request, cancellationToken);
        }

        var result = await functionAppService.GetFunctionByInstanceAsync(
            function, workflow, domain, instance,
            requestContext.Headers, requestContext.QueryParameters, body, HttpContext.Request.Method, cancellationToken);

        return FunctionResponseActionResultMapper.ToActionResult(result, HttpContext);
    }

    /// <summary>
    /// Whether a built-in function's declared verbs exclude this request's verb. <c>null</c> declares nothing (a custom
    /// function decides from its definition), so nothing is rejected here.
    /// </summary>
    private bool IsVerbRejected(IReadOnlyList<string>? allowedVerbs)
        => allowedVerbs is not null
           && !allowedVerbs.Contains(HttpContext.Request.Method, StringComparer.OrdinalIgnoreCase);

    /// <summary>405 with an <c>Allow</c> header, through the mapping a custom function's rejected verb already uses.</summary>
    private IActionResult VerbNotAllowed(string function, IReadOnlyList<string> allowedVerbs)
        => FunctionResponseActionResultMapper.ToActionResult(
            Result<FunctionResponseOutput>.Fail(
                WorkflowErrors.FunctionVerbNotAllowed(function, HttpContext.Request.Method, allowedVerbs)),
            HttpContext);
}
