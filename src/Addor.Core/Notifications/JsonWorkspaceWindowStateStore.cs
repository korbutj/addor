using System.IO;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Addor.Core.Notifications;

/// <summary>
/// Persists and loads the Notification Workspace window bounds and splitter layout.
/// </summary>
public interface IWorkspaceWindowStateStore
{
    WorkspaceWindowState Load();

    void Save(WorkspaceWindowState state);
}

/// <summary>
/// Atomic, corrupt-tolerant JSON store for <see cref="WorkspaceWindowState"/>.
/// </summary>
public sealed class JsonWorkspaceWindowStateStore : IWorkspaceWindowStateStore
{
    public const int CurrentSchemaVersion = 1;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _syncRoot = new();
    private readonly ILogger<JsonWorkspaceWindowStateStore>? _logger;

    public JsonWorkspaceWindowStateStore(
        string stateFilePath,
        ILogger<JsonWorkspaceWindowStateStore>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(stateFilePath))
        {
            throw new ArgumentException("State file path cannot be null or whitespace.", nameof(stateFilePath));
        }

        StateFilePath = stateFilePath;
        _logger = logger;
    }

    public string StateFilePath { get; }

    public WorkspaceWindowState Load()
    {
        lock (_syncRoot)
        {
            if (!File.Exists(StateFilePath))
            {
                return new WorkspaceWindowState();
            }

            WorkspaceWindowStateDocument? deserialized;
            try
            {
                var json = File.ReadAllText(StateFilePath);
                deserialized = JsonSerializer.Deserialize<WorkspaceWindowStateDocument>(json, SerializerOptions);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                RecoverCorruptFileLocked($"invalid JSON ({ex.Message})", ex);
                return new WorkspaceWindowState();
            }

            if (deserialized is null)
            {
                RecoverCorruptFileLocked("state file deserialized to null");
                return new WorkspaceWindowState();
            }

            if (deserialized.SchemaVersion <= 0 || deserialized.SchemaVersion > CurrentSchemaVersion)
            {
                RecoverCorruptFileLocked($"unsupported schemaVersion {deserialized.SchemaVersion}");
                return new WorkspaceWindowState();
            }

            if (deserialized.State is null)
            {
                RecoverCorruptFileLocked("missing state object");
                return new WorkspaceWindowState();
            }

            return NormalizeState(deserialized.State);
        }
    }

    public void Save(WorkspaceWindowState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        var normalized = NormalizeState(state);

        lock (_syncRoot)
        {
            WriteAtomicallyLocked(normalized);
        }
    }

    private static WorkspaceWindowState NormalizeState(WorkspaceWindowState state)
    {
        var width = double.IsFinite(state.Width) && state.Width > 0
            ? state.Width
            : WorkspaceWindowLayoutCalculator.DefaultWidth;
        var height = double.IsFinite(state.Height) && state.Height > 0
            ? state.Height
            : WorkspaceWindowLayoutCalculator.DefaultHeight;
        var listPaneWidth = WorkspaceWindowLayoutCalculator.ClampListPaneWidth(state.ListPaneWidth, width);

        return new WorkspaceWindowState
        {
            Left = state.Left is { } l && double.IsFinite(l) ? l : null,
            Top = state.Top is { } t && double.IsFinite(t) ? t : null,
            Width = width,
            Height = height,
            IsMaximized = state.IsMaximized,
            ListPaneWidth = listPaneWidth
        };
    }

    private void RecoverCorruptFileLocked(string reason, Exception? exception = null)
    {
        var backupPath = BackupCorruptFile(reason);
        if (exception is not null)
        {
            _logger?.LogWarning(
                exception,
                "Workspace window state file {StateFilePath} was corrupt ({Reason}). Backed up to {BackupPath} and reset to defaults.",
                StateFilePath,
                reason,
                backupPath);
        }
        else
        {
            _logger?.LogWarning(
                "Workspace window state file {StateFilePath} was corrupt ({Reason}). Backed up to {BackupPath} and reset to defaults.",
                StateFilePath,
                reason,
                backupPath);
        }
    }

    private string BackupCorruptFile(string reason)
    {
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff");
        var backupPath = $"{StateFilePath}.corrupt.{timestamp}.bak";
        if (File.Exists(backupPath))
        {
            backupPath = $"{StateFilePath}.corrupt.{timestamp}.{Guid.NewGuid():N}.bak";
        }

        try
        {
            File.Move(StateFilePath, backupPath, overwrite: false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(
                ex,
                "Failed to back up corrupt workspace window state file {StateFilePath} ({Reason}) to {BackupPath}.",
                StateFilePath,
                reason,
                backupPath);
        }

        return backupPath;
    }

    private void WriteAtomicallyLocked(WorkspaceWindowState state)
    {
        var dir = Path.GetDirectoryName(StateFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var targetDirectory = string.IsNullOrEmpty(dir) ? "." : dir;
        var tempPath = Path.Combine(
            targetDirectory,
            $"{Path.GetFileName(StateFilePath)}.{Guid.NewGuid():N}.tmp");

        var document = new WorkspaceWindowStateDocument
        {
            SchemaVersion = CurrentSchemaVersion,
            State = state
        };

        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, document, SerializerOptions);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, StateFilePath, overwrite: true);
        }
        catch
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort cleanup of temp file before rethrowing.
                }
            }

            throw;
        }
    }

    private sealed class WorkspaceWindowStateDocument
    {
        public int SchemaVersion { get; set; }
        public WorkspaceWindowState? State { get; set; }
    }
}
