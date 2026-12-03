using System.Diagnostics.CodeAnalysis;

namespace BBT.Workflow.Execution;

/// <summary>
/// The executing host's side of vnext#1237: while a task invocation flagged <see cref="TaskInvokeRequest.WithholdDiagnostics"/>
/// runs, its log lines and spans carry the task URL's scheme and authority only, and no error text — the binding was built by
/// an input mapping that could read a transient value. Ambient (<see cref="AsyncLocal{T}"/>), opened by the invoke handler.
/// </summary>
public static class TaskInvocationWithholding
{
    /// <summary>What a withheld text reads.</summary>
    public const string WithheldText = "[withheld: transient input hop]";

    private static readonly AsyncLocal<bool> Active = new();

    /// <summary>True while a flagged invocation runs.</summary>
    public static bool IsWithholding => Active.Value;

    /// <summary>Opens the scope when <paramref name="withholding"/> is true; disposing restores the previous value.</summary>
    public static IDisposable BeginIf(bool withholding)
    {
        if (!withholding)
            return NoScope.Instance;
        var previous = Active.Value;
        Active.Value = true;
        return new Restore(previous);
    }

    /// <summary>The text, or <see cref="WithheldText"/> inside the scope.</summary>
    [return: NotNullIfNotNull(nameof(text))]
    public static string? Text(string? text) => IsWithholding && !string.IsNullOrEmpty(text) ? WithheldText : text;

    /// <summary>The URL, reduced to its scheme and authority inside the scope.</summary>
    [return: NotNullIfNotNull(nameof(url))]
    public static string? Url(string? url)
    {
        if (!IsWithholding || string.IsNullOrEmpty(url))
            return url;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? $"{uri.Scheme}://{uri.Authority}/{WithheldText}"
            : WithheldText;
    }

    /// <summary>
    /// The exception, or a <see cref="WithheldInvocationException"/> standing in for it inside the scope (types and frames
    /// kept, messages withheld) — for an error log line or a span event.
    /// </summary>
    [return: NotNullIfNotNull(nameof(exception))]
    public static Exception? Exception(Exception? exception)
        => IsWithholding && exception is not null and not WithheldInvocationException
            ? new WithheldInvocationException(exception)
            : exception;

    private sealed class Restore(bool previous) : IDisposable
    {
        public void Dispose() => Active.Value = previous;
    }

    private sealed class NoScope : IDisposable
    {
        public static readonly NoScope Instance = new();

        public void Dispose()
        {
        }
    }
}

/// <summary>
/// Stands in for an exception raised by a flagged task invocation (vnext#1237): it keeps the exception types (the original
/// and every inner one) and the stack frames, and withholds every message.
/// </summary>
public sealed class WithheldInvocationException : Exception
{
    private readonly string _rendered;
    private readonly string? _frames;

    /// <summary>Wraps <paramref name="original"/> without its messages.</summary>
    public WithheldInvocationException(Exception original)
        : base($"{original.GetType().FullName}: {TaskInvocationWithholding.WithheldText}")
    {
        OriginalTypeName = original.GetType().FullName ?? original.GetType().Name;
        _frames = original.StackTrace;
        var rendered = new System.Text.StringBuilder(Message);
        for (var inner = original.InnerException; inner is not null; inner = inner.InnerException)
            rendered.Append(" ---> ").Append(inner.GetType().FullName).Append(": ").Append(TaskInvocationWithholding.WithheldText);
        if (!string.IsNullOrEmpty(_frames))
            rendered.Append(Environment.NewLine).Append(_frames);
        _rendered = rendered.ToString();
    }

    /// <summary>The full name of the exception type this one stands in for.</summary>
    public string OriginalTypeName { get; }

    /// <inheritdoc />
    public override string? StackTrace => _frames;

    /// <inheritdoc />
    public override string ToString() => _rendered;
}
