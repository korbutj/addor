using System.Drawing;
using System.IO;
using Addor.Infrastructure;
using Addor.Core.Infrastructure;
using Addor.Tray;
using Addor.Core.Tray;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Tests;

/// <summary>
/// Verifies single-file compatibility for runtime asset generation, local data paths, and startup registration.
/// </summary>
public sealed class PackagingAndSingleFileTests
{
    [Fact]
    public void TrayIconSet_AllStatusesAndBadgedIcons_GenerateWithoutFilesystemDependencies()
    {
        using var iconSet = new TrayIconSet();

        foreach (var status in Enum.GetValues<TrayStatus>())
        {
            var baseIcon = iconSet.GetIcon(status);
            AssertValidIcon(baseIcon);

            var singleDigitIcon = iconSet.GetIcon(status, unreadCount: 1);
            AssertValidIcon(singleDigitIcon);
            Assert.NotSame(baseIcon, singleDigitIcon);

            var overflowIcon = iconSet.GetIcon(status, unreadCount: 12);
            AssertValidIcon(overflowIcon);
            Assert.NotSame(singleDigitIcon, overflowIcon);

            using var standaloneBadged = TrayIconSet.CreateBadgedIcon(status, unreadCount: 5);
            AssertValidIcon(standaloneBadged);
        }
    }

    [Fact]
    public void AppPaths_ResolvesValidLocalAppDataPaths()
    {
        var expectedRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "addor");

        Assert.True(Path.IsPathRooted(AppPaths.DefaultAppDataDirectory));
        Assert.Equal(expectedRoot, AppPaths.DefaultAppDataDirectory);
        Assert.Equal(Path.Combine(expectedRoot, "logs"), AppPaths.DefaultLogsDirectory);
        Assert.Equal(Path.Combine(expectedRoot, "config.json"), AppPaths.DefaultConfigFilePath);
        Assert.Equal(Path.Combine(expectedRoot, "seen-mentions.json"), AppPaths.DefaultSeenMentionsFilePath);
        Assert.Equal(Path.Combine(expectedRoot, "notifications-state.json"), AppPaths.DefaultNotificationStateFilePath);
    }

    [Fact]
    public void StartupRegistrationService_UsesEnvironmentProcessPathAndInjectedPath()
    {
        var store = new InMemoryRegistryRunKeyStore();
        var defaultService = new StartupRegistrationService(store, NullLogger<StartupRegistrationService>.Instance);

        var expectedProcessPath = Environment.ProcessPath;
        Assert.False(string.IsNullOrWhiteSpace(expectedProcessPath));

        Assert.True(defaultService.SetEnabled(true));
        Assert.Null(defaultService.LastError);
        Assert.Equal($"\"{expectedProcessPath}\"", store.GetValue(StartupRegistrationService.DefaultValueName));
        Assert.True(defaultService.IsEnabled());

        var customStore = new InMemoryRegistryRunKeyStore();
        var singleFileService = new StartupRegistrationService(
            customStore,
            NullLogger<StartupRegistrationService>.Instance,
            processPathProvider: () => @"C:\Program Files\Addor\addor.exe");

        Assert.True(singleFileService.SetEnabled(true));
        Assert.Null(singleFileService.LastError);
        Assert.Equal("\"C:\\Program Files\\Addor\\addor.exe\"", customStore.GetValue(StartupRegistrationService.DefaultValueName));
        Assert.True(singleFileService.IsEnabled());

        Assert.True(singleFileService.SetEnabled(false));
        Assert.Null(customStore.GetValue(StartupRegistrationService.DefaultValueName));
        Assert.False(singleFileService.IsEnabled());
    }

    private static void AssertValidIcon(Icon icon)
    {
        Assert.NotNull(icon);
        Assert.NotEqual(IntPtr.Zero, icon.Handle);
        Assert.Equal(32, icon.Width);
        Assert.Equal(32, icon.Height);
    }

    private sealed class InMemoryRegistryRunKeyStore : IRegistryRunKeyStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

        public string? GetValue(string valueName) =>
            _values.TryGetValue(valueName, out var value) ? value : null;

        public void SetValue(string valueName, string value) =>
            _values[valueName] = value;

        public void DeleteValue(string valueName) =>
            _values.Remove(valueName);
    }
}
