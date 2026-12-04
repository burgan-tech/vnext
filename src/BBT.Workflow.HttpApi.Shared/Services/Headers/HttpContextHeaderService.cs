using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http;

namespace BBT.Workflow.Headers;

/// <summary>
/// HTTP context-based implementation of <see cref="IHeaderService"/> that stores headers
/// in the current HTTP request context.
/// </summary>
/// <remarks>
/// This implementation uses <see cref="IHttpContextAccessor"/> to access the current HTTP context
/// and stores headers in the <see cref="Microsoft.AspNetCore.Http.HttpContext.Items"/> collection.
/// Headers are maintained for the duration of the HTTP request.
/// <para>
/// Thread-safe: same-order trigger-family tasks (Start, DirectTrigger, SubProcess) run in parallel and each
/// in-process start / transition writes its workflow header into the store of the request that started them.
/// The store is created under a per-request lock (<see cref="HttpContext.Items"/> and its lazy feature are not
/// thread-safe) and is a <see cref="ConcurrentDictionary{TKey,TValue}"/>, so a concurrent write can no longer
/// leave a torn entry whose null name Kestrel rejects ("Header name cannot be a null or empty string").
/// Same name: the last write wins, as before.
/// </para>
/// </remarks>
/// <param name="httpContextAccessor">The HTTP context accessor for accessing the current request context.</param>
internal sealed class HttpContextHeaderService(IHttpContextAccessor httpContextAccessor) : IHeaderService
{
    /// <summary>
    /// The key used to store headers in the HTTP context items collection.
    /// </summary>
    /// <value>The constant value "WorkflowHeaders".</value>
    internal const string HeaderKey = "WorkflowHeaders";

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">
    /// This exception is not thrown but the method will silently fail if no HTTP context is available.
    /// </exception>
    public void AddHeader(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key) || value == null)
            return;

        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext == null) return;

        GetOrCreateStore(httpContext)[key] = value;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidCastException">
    /// Thrown if the stored object in HTTP context cannot be cast to the expected dictionary type.
    /// This should not occur under normal circumstances.
    /// </exception>
    public IReadOnlyDictionary<string, string>? GetAllHeaders()
    {
        var httpContext = httpContextAccessor.HttpContext;
        if (httpContext == null)
            return new Dictionary<string, string>();

        lock (httpContext)
        {
            return httpContext.Items.TryGetValue(HeaderKey, out var obj)
                ? obj as IReadOnlyDictionary<string, string>
                : new Dictionary<string, string>();
        }
    }

    /// <summary>
    /// Returns the request's header store, creating it on first use. Items is read and written under a lock on
    /// the request's <see cref="HttpContext"/>; the store itself is safe for concurrent writers.
    /// </summary>
    private static ConcurrentDictionary<string, string> GetOrCreateStore(HttpContext httpContext)
    {
        lock (httpContext)
        {
            if (httpContext.Items.TryGetValue(HeaderKey, out var existing)
                && existing is ConcurrentDictionary<string, string> store)
            {
                return store;
            }

            store = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            httpContext.Items[HeaderKey] = store;
            return store;
        }
    }
}
