using System.Diagnostics;
using System.IO;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Addor.Core.Logging;

/// <summary>
/// Opens the local directory containing structured application log files.
/// </summary>
public interface ILogDirectoryOpener
{
    string LogsDirectory { get; }

    bool OpenLogsDirectory();
}

/// <summary>
/// Default <see cref="ILogDirectoryOpener"/> implementation using Windows shell execution.
/// </summary>
public sealed class ShellLogDirectoryOpener : ILogDirectoryOpener
{
    private readonly string _logsDirectory;
    private readonly Action<ProcessStartInfo> _processStarter;
    private readonly ILogger<ShellLogDirectoryOpener> _logger;

    public ShellLogDirectoryOpener(
        string logsDirectory,
        Action<ProcessStartInfo>? processStarter = null,
        ILogger<ShellLogDirectoryOpener>? logger = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logsDirectory);

        _logsDirectory = logsDirectory;
        _processStarter = processStarter ?? DefaultStartProcess;
        _logger = logger ?? NullLogger<ShellLogDirectoryOpener>.Instance;
    }

    public string LogsDirectory => _logsDirectory;

    public bool OpenLogsDirectory()
    {
        try
        {
            Directory.CreateDirectory(_logsDirectory);
            var startInfo = new ProcessStartInfo
            {
                FileName = _logsDirectory,
                UseShellExecute = true
            };

            _processStarter(startInfo);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to open logs directory {LogsDirectory}", _logsDirectory);
            return false;
        }
    }

    private static void DefaultStartProcess(ProcessStartInfo startInfo)
    {
        using var process = Process.Start(startInfo);
    }
}
