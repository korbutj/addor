using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Addor.Core.Configuration;

/// <summary>
/// Persists <see cref="AppConfig"/> as JSON with atomic writes, validation, and corrupt-file recovery.
/// </summary>
public sealed class JsonConfigService : IConfigService
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _syncRoot = new();
    private readonly ILogger<JsonConfigService>? _logger;
    private AppConfig _current = AppConfig.CreateDefault();
    private bool _hasLoaded;

    public JsonConfigService(string configFilePath, ILogger<JsonConfigService>? logger = null)
    {
        if (string.IsNullOrWhiteSpace(configFilePath))
        {
            throw new ArgumentException("Configuration file path cannot be null or whitespace.", nameof(configFilePath));
        }

        ConfigFilePath = configFilePath;
        _logger = logger;
    }

    public string ConfigFilePath { get; }

    public AppConfig Current
    {
        get
        {
            lock (_syncRoot)
            {
                return _current;
            }
        }
    }

    public event EventHandler<ConfigChangedEventArgs>? ConfigChanged;

    public ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false) =>
        AppConfigValidator.Validate(config, allowEmptyOrganizationUrl);

    public AppConfig Load()
    {
        AppConfig previous;
        AppConfig loaded;
        bool shouldRaise;

        lock (_syncRoot)
        {
            previous = _current;
            var wasLoaded = _hasLoaded;

            if (!File.Exists(ConfigFilePath))
            {
                loaded = AppConfig.CreateDefault();
                WriteAtomically(loaded);
            }
            else
            {
                loaded = LoadExistingOrRecover();
            }

            _current = loaded;
            _hasLoaded = true;
            shouldRaise = wasLoaded && !previous.Equals(loaded);
        }

        if (shouldRaise)
        {
            ConfigChanged?.Invoke(this, new ConfigChangedEventArgs(previous, loaded));
        }

        return loaded;
    }

    public AppConfig Save(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var normalized = AppConfigValidator.Normalize(config);
        var validation = AppConfigValidator.Validate(normalized, allowEmptyOrganizationUrl: false);
        if (!validation.IsValid)
        {
            throw new ConfigValidationException(validation.Errors);
        }

        AppConfig previous;
        lock (_syncRoot)
        {
            previous = _current;
            WriteAtomically(normalized);
            _current = normalized;
            _hasLoaded = true;
        }

        ConfigChanged?.Invoke(this, new ConfigChangedEventArgs(previous, normalized));
        return normalized;
    }

    private AppConfig LoadExistingOrRecover()
    {
        AppConfig? deserialized;
        try
        {
            var json = File.ReadAllText(ConfigFilePath);
            deserialized = JsonSerializer.Deserialize<AppConfig>(json, SerializerOptions);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            var backupPath = BackupCorruptFile(ex.Message);
            _logger?.LogWarning(
                ex,
                "Configuration file {ConfigFilePath} contained invalid JSON. Backed up to {BackupPath} and reset to defaults.",
                ConfigFilePath,
                backupPath);

            var fallback = AppConfig.CreateDefault();
            WriteAtomically(fallback);
            return fallback;
        }

        if (deserialized is null)
        {
            var backupPath = BackupCorruptFile("Deserialized configuration was null.");
            _logger?.LogWarning(
                "Configuration file {ConfigFilePath} deserialized to null. Backed up to {BackupPath} and reset to defaults.",
                ConfigFilePath,
                backupPath);

            var fallback = AppConfig.CreateDefault();
            WriteAtomically(fallback);
            return fallback;
        }

        var normalized = AppConfigValidator.Normalize(deserialized);
        var validation = AppConfigValidator.Validate(normalized, allowEmptyOrganizationUrl: true);
        if (!validation.IsValid)
        {
            var reason = string.Join("; ", validation.Errors.Select(e => $"{e.Field}: {e.Message}"));
            var backupPath = BackupCorruptFile(reason);
            _logger?.LogWarning(
                "Configuration file {ConfigFilePath} failed validation ({ValidationErrors}). Backed up to {BackupPath} and reset to defaults.",
                ConfigFilePath,
                reason,
                backupPath);

            var fallback = AppConfig.CreateDefault();
            WriteAtomically(fallback);
            return fallback;
        }

        return normalized;
    }

    private string BackupCorruptFile(string reason)
    {
        var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff");
        var backupPath = $"{ConfigFilePath}.corrupt.{timestamp}.bak";
        if (File.Exists(backupPath))
        {
            backupPath = $"{ConfigFilePath}.corrupt.{timestamp}.{Guid.NewGuid():N}.bak";
        }

        try
        {
            File.Move(ConfigFilePath, backupPath, overwrite: false);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(
                ex,
                "Failed to back up invalid configuration file {ConfigFilePath} ({Reason}) to {BackupPath}.",
                ConfigFilePath,
                reason,
                backupPath);
        }

        return backupPath;
    }

    private void WriteAtomically(AppConfig config)
    {
        var dir = Path.GetDirectoryName(ConfigFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var targetDirectory = string.IsNullOrEmpty(dir) ? "." : dir;
        var tempPath = Path.Combine(
            targetDirectory,
            $"{Path.GetFileName(ConfigFilePath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, config, SerializerOptions);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, ConfigFilePath, overwrite: true);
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
}
