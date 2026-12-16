namespace Addor.Core.Auth;

/// <summary>
/// Describes a process invocation with arguments and an execution timeout.
/// </summary>
public sealed record ProcessRunRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    TimeSpan Timeout,
    string? StandardInput = null,
    string? WorkingDirectory = null);

/// <summary>
/// Captures the exit status and standard streams of a completed process.
/// </summary>
public sealed record ProcessRunResult(
    int ExitCode,
    string StandardOutput,
    string StandardError);

/// <summary>
/// Executes external processes and captures their output.
/// </summary>
public interface IProcessRunner
{
    Task<ProcessRunResult> RunAsync(ProcessRunRequest request, CancellationToken cancellationToken = default);
}
