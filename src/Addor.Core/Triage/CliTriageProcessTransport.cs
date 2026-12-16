using System.ComponentModel;
using System.IO;
using System.Text;
using Addor.Core.Auth;
using Addor.Core.Configuration;

namespace Addor.Core.Triage;

/// <summary>
/// Executes a local CLI AI process (such as <c>claude</c>, <c>codex</c>, or a custom command)
/// and reads the response either directly from stdout or via a <c>.md</c> file.
/// </summary>
internal static class CliTriageProcessTransport
{
    private static readonly string[] WindowsCandidateExtensions = [".exe", ".cmd", ".bat"];

    public static async Task<AiCompletionCallResult> RunAsync(
        IProcessRunner processRunner,
        TriageProvider provider,
        string? cliCommand,
        string? cliArguments,
        TriageCliOutputMode outputMode,
        string? outputDirectory,
        string? modelName,
        string systemPrompt,
        string userPrompt,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        string? workingDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(processRunner);

        var resolvedCommand = string.IsNullOrWhiteSpace(cliCommand)
            ? AppConfig.GetDefaultTriageCliCommand(provider)
            : cliCommand.Trim();

        if (string.IsNullOrWhiteSpace(resolvedCommand))
        {
            return AiCompletionCallResult.Failure("CLI command is required.");
        }

        var resolvedWorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
            ? null
            : workingDirectory.Trim();
        if (resolvedWorkingDirectory is not null && !Directory.Exists(resolvedWorkingDirectory))
        {
            return AiCompletionCallResult.Failure($"CLI starting directory does not exist: '{resolvedWorkingDirectory}'.");
        }

        var trimmedModel = (modelName ?? string.Empty).Trim();
        var argumentsTemplate = cliArguments is null
            ? AppConfig.GetDefaultTriageCliArguments(provider, outputMode)
            : cliArguments.Trim();

        if (argumentsTemplate.Contains("{model}", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(trimmedModel))
        {
            return AiCompletionCallResult.Failure("Model name is required when CLI arguments reference {model}.");
        }

        var combinedPrompt = BuildCombinedPrompt(systemPrompt, userPrompt);
        var usesPromptArg = argumentsTemplate.Contains("{prompt}", StringComparison.OrdinalIgnoreCase);
        var usesPromptFile = argumentsTemplate.Contains("{promptFile}", StringComparison.OrdinalIgnoreCase);
        var usesOutputFilePlaceholder = argumentsTemplate.Contains("{outputFile}", StringComparison.OrdinalIgnoreCase);
        var useMarkdownFile = outputMode == TriageCliOutputMode.MarkdownFile || usesOutputFilePlaceholder;

        string? promptFilePath = null;
        string? outputFilePath = null;
        var keepOutputFile = !string.IsNullOrWhiteSpace(outputDirectory);

        try
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "Addor", "triage");

            if (usesPromptFile)
            {
                Directory.CreateDirectory(tempRoot);
                promptFilePath = Path.Combine(tempRoot, $"prompt-{Guid.NewGuid():N}.md");
                await File.WriteAllTextAsync(promptFilePath, combinedPrompt, Encoding.UTF8, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (useMarkdownFile)
            {
                var targetDir = keepOutputFile ? outputDirectory!.Trim() : tempRoot;
                Directory.CreateDirectory(targetDir);
                var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
                outputFilePath = Path.Combine(targetDir, $"triage-{timestamp}-{Guid.NewGuid():N}.md");
            }

            var parsedArguments = BuildArguments(
                argumentsTemplate,
                trimmedModel,
                combinedPrompt,
                promptFilePath,
                outputFilePath);

            var (executable, finalArguments) = ResolveInvocation(resolvedCommand, parsedArguments);
            var standardInput = (!usesPromptArg && !usesPromptFile) ? combinedPrompt : null;

            var runResult = await processRunner
                .RunAsync(
                    new ProcessRunRequest(executable, finalArguments, timeout, standardInput, resolvedWorkingDirectory),
                    cancellationToken)
                .ConfigureAwait(false);

            if (runResult.ExitCode != 0)
            {
                var stderrSnippet = TrimErrorSnippet(runResult.StandardError, runResult.StandardOutput);
                return AiCompletionCallResult.Failure(
                    string.IsNullOrWhiteSpace(stderrSnippet)
                        ? $"CLI process '{resolvedCommand}' exited with code {runResult.ExitCode}."
                        : $"CLI process '{resolvedCommand}' exited with code {runResult.ExitCode}: {stderrSnippet}");
            }

            string? responseContent;
            if (useMarkdownFile && outputFilePath is not null)
            {
                if (File.Exists(outputFilePath))
                {
                    responseContent = await File.ReadAllTextAsync(outputFilePath, Encoding.UTF8, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    responseContent = null;
                }

                if (string.IsNullOrWhiteSpace(responseContent) && !string.IsNullOrWhiteSpace(runResult.StandardOutput))
                {
                    responseContent = runResult.StandardOutput;
                    await File.WriteAllTextAsync(outputFilePath, responseContent, Encoding.UTF8, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            else
            {
                responseContent = runResult.StandardOutput;
            }

            if (string.IsNullOrWhiteSpace(responseContent))
            {
                var modeLabel = useMarkdownFile ? "the .md output file or stdout" : "stdout";
                return AiCompletionCallResult.Failure($"CLI process '{resolvedCommand}' returned an empty response on {modeLabel}.");
            }

            return AiCompletionCallResult.Success(responseContent.Trim());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException ex)
        {
            return AiCompletionCallResult.Failure(ex.Message);
        }
        catch (Win32Exception ex)
        {
            return AiCompletionCallResult.Failure($"Failed to start CLI process '{resolvedCommand}': {ex.Message}");
        }
        catch (IOException ex)
        {
            return AiCompletionCallResult.Failure($"CLI I/O error: {ex.Message}");
        }
        finally
        {
            TryDeleteFile(promptFilePath);
            if (!keepOutputFile)
            {
                TryDeleteFile(outputFilePath);
            }
        }
    }

    internal static string BuildCombinedPrompt(string systemPrompt, string userPrompt) =>
        $"{systemPrompt.Trim()}\n\n---\n{userPrompt.Trim()}";

    internal static IReadOnlyList<string> SplitArguments(string? argumentsTemplate)
    {
        if (string.IsNullOrWhiteSpace(argumentsTemplate))
        {
            return [];
        }

        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < argumentsTemplate.Length; i++)
        {
            var ch = argumentsTemplate[i];
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    private static IReadOnlyList<string> BuildArguments(
        string argumentsTemplate,
        string modelName,
        string combinedPrompt,
        string? promptFilePath,
        string? outputFilePath)
    {
        var rawTokens = SplitArguments(argumentsTemplate);
        if (rawTokens.Count == 0)
        {
            return [];
        }

        var result = new List<string>(rawTokens.Count);
        foreach (var token in rawTokens)
        {
            var substituted = token
                .Replace("{model}", modelName, StringComparison.OrdinalIgnoreCase)
                .Replace("{prompt}", combinedPrompt, StringComparison.OrdinalIgnoreCase);

            if (promptFilePath is not null)
            {
                substituted = substituted.Replace("{promptFile}", promptFilePath, StringComparison.OrdinalIgnoreCase);
            }

            if (outputFilePath is not null)
            {
                substituted = substituted.Replace("{outputFile}", outputFilePath, StringComparison.OrdinalIgnoreCase);
            }

            result.Add(substituted);
        }

        return result;
    }

    internal static (string FileName, IReadOnlyList<string> Arguments) ResolveInvocation(
        string command,
        IReadOnlyList<string> arguments,
        Func<string, string?>? getEnvironmentVariable = null,
        Func<string, bool>? fileExists = null)
    {
        var resolvedPath = ResolveExecutablePath(command, getEnvironmentVariable, fileExists);
        var effectiveExecutable = resolvedPath ?? command;

        if (OperatingSystem.IsWindows() &&
            (effectiveExecutable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
             effectiveExecutable.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            var wrappedArgs = new List<string>(arguments.Count + 3) { "/d", "/c", effectiveExecutable };
            wrappedArgs.AddRange(arguments);
            return ("cmd.exe", wrappedArgs);
        }

        return (effectiveExecutable, arguments);
    }

    private static string? ResolveExecutablePath(
        string command,
        Func<string, string?>? getEnvironmentVariable,
        Func<string, bool>? fileExists)
    {
        var exists = fileExists ?? File.Exists;
        var getEnv = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;

        if (Path.IsPathRooted(command) ||
            command.Contains(Path.DirectorySeparatorChar) ||
            command.Contains(Path.AltDirectorySeparatorChar))
        {
            return exists(command) ? command : null;
        }

        var hasExtension = !string.IsNullOrEmpty(Path.GetExtension(command));
        var candidateNames = hasExtension
            ? [command]
            : WindowsCandidateExtensions.Select(ext => command + ext).Append(command).ToArray();

        var searchDirectories = new List<string>();
        var pathVariable = getEnv("PATH");
        if (!string.IsNullOrWhiteSpace(pathVariable))
        {
            searchDirectories.AddRange(
                pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(entry => entry.Trim().Trim('"'))
                    .Where(entry => !string.IsNullOrWhiteSpace(entry)));
        }

        var appData = getEnv("APPDATA");
        if (!string.IsNullOrWhiteSpace(appData))
        {
            searchDirectories.Add(Path.Combine(appData, "npm"));
        }

        var localAppData = getEnv("LOCALAPPDATA");
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            searchDirectories.Add(Path.Combine(localAppData, "Programs"));
        }

        foreach (var directory in searchDirectories)
        {
            foreach (var candidateName in candidateNames)
            {
                var fullPath = Path.Combine(directory, candidateName);
                if (exists(fullPath))
                {
                    return fullPath;
                }
            }
        }

        return null;
    }

    private static string TrimErrorSnippet(string? stderr, string? stdout)
    {
        var raw = !string.IsNullOrWhiteSpace(stderr) ? stderr : stdout;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var firstLine = raw.Trim().Replace("\r\n", "\n").Split('\n')[0].Trim();
        return firstLine.Length > 200 ? firstLine[..200] + "..." : firstLine;
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of temp files.
        }
    }
}
