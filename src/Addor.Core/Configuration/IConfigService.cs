namespace Addor.Core.Configuration;

/// <summary>
/// Event arguments raised when the active configuration changes.
/// </summary>
public sealed class ConfigChangedEventArgs(AppConfig oldConfig, AppConfig newConfig) : EventArgs
{
    public AppConfig OldConfig { get; } = oldConfig;

    public AppConfig NewConfig { get; } = newConfig;
}

/// <summary>
/// Manages loading, validating, and persisting <see cref="AppConfig"/> with live change notifications.
/// </summary>
public interface IConfigService
{
    string ConfigFilePath { get; }

    AppConfig Current { get; }

    event EventHandler<ConfigChangedEventArgs>? ConfigChanged;

    AppConfig Load();

    AppConfig Save(AppConfig config);

    ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false);
}
