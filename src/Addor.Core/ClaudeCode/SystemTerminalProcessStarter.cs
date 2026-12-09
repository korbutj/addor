using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// Default <see cref="ITerminalProcessStarter"/> using the OS filesystem, PATH, and <see cref="Process.Start(ProcessStartInfo)"/>.
/// </summary>
public sealed class SystemTerminalProcessStarter : ITerminalProcessStarter
{
    public bool DirectoryExists(string path) =>
        !string.IsNullOrWhiteSpace(path) && Directory.Exists(path);

    public bool ExecutableExists(string executableName)
    {
        if (string.IsNullOrWhiteSpace(executableName))
        {
            return false;
        }

        var trimmed = executableName.Trim();
        if (Path.IsPathRooted(trimmed) ||
            trimmed.Contains(Path.DirectorySeparatorChar) ||
            trimmed.Contains(Path.AltDirectorySeparatorChar))
        {
            return File.Exists(trimmed);
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return false;
        }

        var hasExtension = Path.HasExtension(trimmed);
        var pathExtEnv = Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD";
        var extensions = hasExtension
            ? [string.Empty]
            : pathExtEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var ext in extensions)
            {
                var candidate = Path.Combine(dir, trimmed + ext);
                if (File.Exists(candidate))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public bool TryStart(ProcessStartInfo startInfo, out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(startInfo);

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                errorMessage = $"Failed to start '{startInfo.FileName}'.";
                return false;
            }

            errorMessage = null;
            return true;
        }
        catch (Win32Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }
}
