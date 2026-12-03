using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace BBT.Workflow.Execution;

/// <summary>
/// Withholds free error text in a hop that admitted <c>transientInput</c> (vnext#1237).
/// <para>
/// A mapping or task of that hop can read the transient values, so any text it produces — an exception message, a parse
/// error that quotes its input, a task error, a script's failure — may contain one. Instead of searching that text for the
/// values (which would reveal short values by position and miss transformed copies), the runtime replaces it where it is
/// produced: the message becomes <see cref="WithheldText"/>, a stack trace keeps its frames and exception types only.
/// What stays is enough to locate a failure: error codes, exception types, frames, task keys, status codes.
/// </para>
/// <para>
/// The scope is ambient (<see cref="AsyncLocal{T}"/>): the pipeline opens it for the declaring hop and closes it before the
/// hop hands over to the next one, so a chained automatic hop — which cannot see the values — keeps its full text.
/// </para>
/// </summary>
public static class TransientInputDiagnostics
{
    /// <summary>What a withheld message reads.</summary>
    public const string WithheldText = "[withheld: transient input hop]";

    private static readonly AsyncLocal<bool> Active = new();

    /// <summary>True inside the hop that admitted transient input.</summary>
    public static bool IsWithholding => Active.Value;

    /// <summary>Opens the scope for the current flow; disposing restores the previous value.</summary>
    public static IDisposable Begin()
    {
        var previous = Active.Value;
        Active.Value = true;
        return new Restore(previous);
    }

    /// <summary>Opens the scope only when <paramref name="withholding"/> is true; otherwise a no-op scope.</summary>
    public static IDisposable BeginIf(bool withholding) => withholding ? Begin() : NoScope.Instance;

    /// <summary>
    /// The declaring hop's scope: withholds while it is open (when <paramref name="values"/> is non-null) and, on dispose,
    /// restores the previous scope and drops the values — nothing after the hop can read them through a kept reference.
    /// </summary>
    public static IDisposable EnterHop(TransientInputValues? values)
        => values is null ? NoScope.Instance : new HopScope(values, Begin());

    /// <summary>The text, or <see cref="WithheldText"/> inside the scope (null and empty pass through).</summary>
    [return: NotNullIfNotNull(nameof(text))]
    public static string? Text(string? text)
        => IsWithholding && !string.IsNullOrEmpty(text) ? WithheldText : text;

    /// <summary>
    /// A task URL for a log line: inside the scope only its scheme and authority (a value an input mapping put into the path
    /// or the query would otherwise be logged); unchanged outside.
    /// </summary>
    [return: NotNullIfNotNull(nameof(url))]
    public static string? Url(string? url) => IsWithholding ? WithholdUrl(url) : url;

    /// <summary>The scheme and authority of <paramref name="url"/> followed by <see cref="WithheldText"/>.</summary>
    [return: NotNullIfNotNull(nameof(url))]
    public static string? WithholdUrl(string? url)
    {
        if (string.IsNullOrEmpty(url))
            return url;
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? $"{uri.Scheme}://{uri.Authority}/{WithheldText}"
            : WithheldText;
    }

    /// <summary>The stack-trace text, reduced to exception types and frames inside the scope.</summary>
    [return: NotNullIfNotNull(nameof(text))]
    public static string? StackTrace(string? text)
        => IsWithholding ? SanitizeStackTrace(text) : text;

    /// <summary>The exception, or a <see cref="WithheldDiagnosticsException"/> standing in for it inside the scope.</summary>
    [return: NotNullIfNotNull(nameof(exception))]
    public static Exception? Exception(Exception? exception)
        => IsWithholding && exception is not null and not WithheldDiagnosticsException
            ? new WithheldDiagnosticsException(exception)
            : exception;

    /// <summary>
    /// Keeps the frames (<c>at …</c>) and the <c>--- End of …</c> markers of a rendered exception and replaces every
    /// message line with its exception type and <see cref="WithheldText"/>.
    /// </summary>
    public static string? SanitizeStackTrace(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var builder = new StringBuilder(text.Length);
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("at ", StringComparison.Ordinal) || trimmed.StartsWith("--- ", StringComparison.Ordinal))
            {
                builder.Append(line).Append('\n');
                continue;
            }

            if (trimmed.Length == 0)
                continue;

            var inner = trimmed.StartsWith("--->", StringComparison.Ordinal);
            var body = inner ? trimmed[4..].TrimStart() : trimmed;
            var type = ExceptionTypeOf(body);
            builder.Append(inner ? " ---> " : string.Empty)
                .Append(type is null ? WithheldText : $"{type}: {WithheldText}")
                .Append('\n');
        }

        return builder.ToString().TrimEnd('\n');
    }

    /// <summary>The leading type name of a rendered exception line (<c>System.FormatException: …</c>), or null.</summary>
    private static string? ExceptionTypeOf(string line)
    {
        var colon = line.IndexOf(": ", StringComparison.Ordinal);
        var candidate = colon > 0 ? line[..colon] : line;
        if (candidate.Length == 0 || candidate.Length > 256)
            return null;
        foreach (var c in candidate)
        {
            if (!(char.IsLetterOrDigit(c) || c is '.' or '_' or '`' or '+'))
                return null;
        }

        return candidate.Contains('.') || candidate.EndsWith("Exception", StringComparison.Ordinal) ? candidate : null;
    }

    private sealed class Restore(bool previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            Active.Value = previous;
        }
    }

    private sealed class HopScope(TransientInputValues values, IDisposable withholding) : IDisposable
    {
        public void Dispose()
        {
            withholding.Dispose();
            values.Clear();
        }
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
/// Stands in for an exception raised in a hop that admitted transient input (vnext#1237): it keeps the original type
/// names and stack frames and withholds every message, so logs, spans and incidents can still locate the failure.
/// </summary>
public sealed class WithheldDiagnosticsException : Exception
{
    private readonly string _rendered;
    private readonly string? _frames;

    /// <summary>Wraps <paramref name="original"/> without its messages.</summary>
    public WithheldDiagnosticsException(Exception original)
        : base($"{original.GetType().FullName}: {TransientInputDiagnostics.WithheldText}")
    {
        OriginalTypeName = original.GetType().FullName ?? original.GetType().Name;
        _frames = original.StackTrace;
        _rendered = TransientInputDiagnostics.SanitizeStackTrace(original.ToString()) ?? Message;
    }

    /// <summary>The full name of the exception type this one stands in for.</summary>
    public string OriginalTypeName { get; }

    /// <inheritdoc />
    public override string? StackTrace => _frames;

    /// <inheritdoc />
    public override string ToString() => _rendered;
}
