using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Options;

namespace BBT.Workflow.Git;

/// <summary>Result of one git command.</summary>
/// <param name="ExitCode">Process exit code.</param>
/// <param name="Output">Everything written to standard output.</param>
/// <param name="Error">Everything written to standard error, as text.</param>
public sealed record GitResult(int ExitCode, byte[] Output, string Error)
{
    /// <summary>Standard output as UTF-8 text, trimmed.</summary>
    public string Text => Encoding.UTF8.GetString(Output).Trim();
}

/// <summary>
/// Runs the <c>git</c> executable. The host speaks the git protocol and builds objects through git's own
/// plumbing instead of re-implementing pack and object formats.
/// </summary>
public sealed class GitCli(IOptions<GitHostOptions> options)
{
    /// <summary>
    /// Runs git in <paramref name="repository"/> and fails with <see cref="GitCommandException"/> on a
    /// non-zero exit code unless <paramref name="allowFailure"/> is set.
    /// </summary>
    /// <param name="repository">The bare repository (<c>--git-dir</c>), or null for none.</param>
    /// <param name="arguments">Arguments after <c>git</c>.</param>
    /// <param name="input">Bytes for standard input, or null.</param>
    /// <param name="environment">Extra environment variables.</param>
    /// <param name="allowFailure">Return a non-zero exit code instead of throwing.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task<GitResult> RunAsync(
        string? repository,
        IReadOnlyList<string> arguments,
        Stream? input = null,
        IReadOnlyDictionary<string, string>? environment = null,
        bool allowFailure = false,
        CancellationToken cancellationToken = default)
    {
        using var output = new MemoryStream();
        var (exitCode, error) = await RunAsync(repository, arguments, input, output, environment, cancellationToken);
        if (exitCode != 0 && !allowFailure)
            throw new GitCommandException(arguments, exitCode, error);
        return new GitResult(exitCode, output.ToArray(), error);
    }

    /// <summary>Runs git and copies its standard output to <paramref name="output"/> as it arrives.</summary>
    public async Task<(int ExitCode, string Error)> RunAsync(
        string? repository,
        IReadOnlyList<string> arguments,
        Stream? input,
        Stream output,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default)
    {
        var start = new ProcessStartInfo(options.Value.GitExecutable)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (repository is not null)
        {
            start.ArgumentList.Add("--git-dir");
            start.ArgumentList.Add(repository);
        }

        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        // Never read a user's or the machine's git configuration, and never prompt.
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["LC_ALL"] = "C";
        foreach (var (name, value) in environment ?? new Dictionary<string, string>())
            start.Environment[name] = value;

        using var process = Process.Start(start)
                            ?? throw new InvalidOperationException("git could not be started.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.CommandTimeoutSeconds));

        try
        {
            var errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
            var outputTask = process.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
            var inputTask = WriteInputAsync(process, input, timeout.Token);

            await Task.WhenAll(inputTask, outputTask);
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, await errorTask);
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* already gone */ }
            throw;
        }
    }

    private static async Task WriteInputAsync(Process process, Stream? input, CancellationToken cancellationToken)
    {
        try
        {
            if (input is not null)
                await input.CopyToAsync(process.StandardInput.BaseStream, cancellationToken);
        }
        catch (IOException)
        {
            // git closed its input early (it had read all it wanted); the exit code tells the rest.
        }
        finally
        {
            process.StandardInput.Close();
        }
    }
}

/// <summary>A git command exited with a non-zero code.</summary>
public sealed class GitCommandException(IReadOnlyList<string> arguments, int exitCode, string error)
    : Exception($"git {string.Join(' ', arguments.Take(3))} exited with {exitCode}: {error.Trim()}")
{
    /// <summary>The exit code.</summary>
    public int ExitCode { get; } = exitCode;

    /// <summary>What git wrote to standard error.</summary>
    public string Error { get; } = error;
}
