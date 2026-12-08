using System.IO;

namespace Addor.Core.Auth;

/// <summary>
/// Resolves the Azure CLI executable path on Windows.
/// </summary>
public interface IAzCliExecutableResolver
{
    string? ResolveExecutablePath();
}

/// <summary>
/// Locates <c>az.cmd</c>, <c>az.exe</c>, or <c>az.bat</c> on <c>PATH</c> or in standard Windows install directories.
/// </summary>
public sealed class AzCliExecutableResolver : IAzCliExecutableResolver
{
    private static readonly string[] CandidateFileNames = ["az.cmd", "az.exe", "az.bat"];

    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly Func<string, bool> _fileExists;

    public AzCliExecutableResolver(
        Func<string, string?>? getEnvironmentVariable = null,
        Func<string, bool>? fileExists = null)
    {
        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        _fileExists = fileExists ?? File.Exists;
    }

    public string? ResolveExecutablePath()
    {
        var pathVariable = _getEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathVariable))
        {
            var pathEntries = pathVariable.Split(
                Path.PathSeparator,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (var rawEntry in pathEntries)
            {
                var directory = rawEntry.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(directory))
                {
                    continue;
                }

                foreach (var candidateName in CandidateFileNames)
                {
                    var fullPath = Path.Combine(directory, candidateName);
                    if (_fileExists(fullPath))
                    {
                        return fullPath;
                    }
                }
            }
        }

        foreach (var fallbackPath in GetFallbackInstallPaths())
        {
            if (_fileExists(fallbackPath))
            {
                return fallbackPath;
            }
        }

        return null;
    }

    private IEnumerable<string> GetFallbackInstallPaths()
    {
        var programFiles = _getEnvironmentVariable("ProgramFiles");
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            yield return Path.Combine(programFiles, "Microsoft SDKs", "Azure", "CLI2", "wbin", "az.cmd");
        }

        var programFilesX86 = _getEnvironmentVariable("ProgramFiles(x86)");
        if (!string.IsNullOrWhiteSpace(programFilesX86))
        {
            yield return Path.Combine(programFilesX86, "Microsoft SDKs", "Azure", "CLI2", "wbin", "az.cmd");
        }

        var localAppData = _getEnvironmentVariable("LOCALAPPDATA");
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            yield return Path.Combine(localAppData, "Programs", "Microsoft SDKs", "Azure", "CLI2", "wbin", "az.cmd");
        }
    }
}
