using Microsoft.AspNetCore.Mvc;

namespace BBT.Workflow.Controllers.Instances;

/// <summary>
/// Strategy for handling a specific system function type within a workflow instance context.
/// Each implementation handles exactly one <see cref="FunctionType"/> and produces the full HTTP response.
/// </summary>
/// <remarks>
/// Register all implementations with DI as <c>IEnumerable&lt;IInstanceFunctionHandler&gt;</c>.
/// The <see cref="IInstanceFunctionHandlerFactory"/> resolves the correct handler at runtime.
/// </remarks>
public interface IInstanceFunctionHandler
{
    /// <summary>
    /// The system function key this handler is responsible for (matches a <c>FunctionTypeConst</c> constant).
    /// </summary>
    string FunctionType { get; }

    /// <summary>
    /// The HTTP verbs this system function answers. Every system function is a read today, so the default is
    /// <c>GET</c>. The controller compares the request's verb with this list and rejects any other with 405 before the
    /// handler runs (a handler never looks at the verb, and would otherwise answer a <c>DELETE</c> like a read).
    /// </summary>
    IReadOnlyList<string> AllowedVerbs => SystemFunctionVerbs.Get;

    /// <summary>
    /// Handles the function request and returns the full HTTP response.
    /// </summary>
    Task<IActionResult> HandleAsync(InstanceFunctionRequest request, CancellationToken cancellationToken);
}
