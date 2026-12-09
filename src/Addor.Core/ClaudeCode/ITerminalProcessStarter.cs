using System.Diagnostics;

namespace Addor.Core.ClaudeCode;

/// <summary>
/// Abstraction over filesystem and process startup for terminal launching.
/// </summary>
public interface ITerminalProcessStarter
{
    bool DirectoryExists(string path);

    bool ExecutableExists(string executableName);

    bool TryStart(ProcessStartInfo startInfo, out string? errorMessage);
}
