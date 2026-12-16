using System.IO;

namespace Addor.Core.Infrastructure;

/// <summary>
/// Provides standard local filesystem paths used by Addor.
/// </summary>
public static class AppPaths
{
    public static string DefaultAppDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "addor");

    public static string DefaultLogsDirectory =>
        Path.Combine(DefaultAppDataDirectory, "logs");

    public static string DefaultConfigFilePath =>
        Path.Combine(DefaultAppDataDirectory, "config.json");

    public static string DefaultSeenMentionsFilePath =>
        Path.Combine(DefaultAppDataDirectory, "seen-mentions.json");

    public static string DefaultWorkItemAssignmentsFilePath =>
        Path.Combine(DefaultAppDataDirectory, "work-item-assignments-state.json");

    public static string DefaultNotificationStateFilePath =>
        Path.Combine(DefaultAppDataDirectory, "notifications-state.json");

    public static string DefaultWorkspaceWindowStateFilePath =>
        Path.Combine(DefaultAppDataDirectory, "workspace-window-state.json");
}
