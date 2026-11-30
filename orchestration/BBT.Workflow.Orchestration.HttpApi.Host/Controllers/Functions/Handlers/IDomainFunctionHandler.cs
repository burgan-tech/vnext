using Microsoft.AspNetCore.Mvc;

namespace BBT.Workflow.Controllers.Instances;

/// <summary>
/// Strategy for handling a specific function type at domain level (without instance context).
/// Each implementation handles exactly one function key and produces the full HTTP response.
/// </summary>
public interface IDomainFunctionHandler
{
    /// <summary>
    /// The function key this handler is responsible for.
    /// </summary>
    string FunctionType { get; }

    /// <summary>
    /// The HTTP verbs a built-in domain function answers; the controller compares the request's verb with this list
    /// and rejects any other with 405 before the handler runs. <c>null</c> means the handler decides itself: a custom
    /// function declares its verbs in its definition. There is deliberately no default: every handler states which of
    /// the two it is, so a new built-in function cannot silently accept every verb.
    /// </summary>
    IReadOnlyList<string>? AllowedVerbs { get; }

    /// <summary>
    /// Handles the function request and returns the full HTTP response.
    /// </summary>
    Task<IActionResult> HandleAsync(DomainFunctionRequest request, CancellationToken cancellationToken);
}
