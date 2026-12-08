using System.Drawing;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Forms;
using Addor.Core.Configuration;
using Addor.Infrastructure;
using Addor.Core.Infrastructure;
using Addor.Settings;
using Addor.Core.Settings;
using Addor.Shell;
using Addor.Core.Shell;
using Addor.Themes;
using Addor.Core.Themes;
using Addor.Tray;
using Addor.Core.Tray;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using AppThemeMode = Addor.Core.Configuration.ThemeMode;

namespace Addor.Tests;

public sealed partial class ThemeMigrationAndTrayThemeTests
{
    private static readonly string[] MigratedXamlRelativePaths =
    [
        Path.Combine("src", "Addor", "Settings", "SettingsWindow.xaml"),
        Path.Combine("src", "Addor", "Notifications", "AlertBannerWindow.xaml"),
        Path.Combine("src", "Addor", "Notifications", "MentionHistoryWindow.xaml")
    ];

    [Theory]
    [InlineData("src/Addor/Settings/SettingsWindow.xaml")]
    [InlineData("src/Addor/Notifications/AlertBannerWindow.xaml")]
    [InlineData("src/Addor/Notifications/MentionHistoryWindow.xaml")]
    public void MigratedWindowXaml_ContainsZeroHardcodedHexColors(string relativePath)
    {
        var fullPath = Path.Combine(FindRepositoryRoot(), relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(fullPath), $"Expected XAML file to exist at '{fullPath}'.");

        var xaml = File.ReadAllText(fullPath);
        var matches = HexColorRegex().Matches(xaml);

        Assert.Empty(matches.Select(m => m.Value));
    }

    [Fact]
    public void AllDynamicResourceKeysInMigratedWindows_ExistInBothLightAndDarkThemes()
    {
        var repoRoot = FindRepositoryRoot();
        var lightTheme = WpfThemeApplicator.LoadThemeDictionary(EffectiveTheme.Light);
        var darkTheme = WpfThemeApplicator.LoadThemeDictionary(EffectiveTheme.Dark);

        var allReferencedKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var relativePath in MigratedXamlRelativePaths)
        {
            var fullPath = Path.Combine(repoRoot, relativePath);
            var xaml = File.ReadAllText(fullPath);
            var keys = DynamicResourceRegex()
                .Matches(xaml)
                .Select(m => m.Groups[1].Value)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            Assert.NotEmpty(keys);

            foreach (var key in keys)
            {
                allReferencedKeys.Add(key);
                Assert.True(lightTheme.Contains(key), $"{relativePath} references DynamicResource '{key}' which is missing from LightTheme.xaml.");
                Assert.True(darkTheme.Contains(key), $"{relativePath} references DynamicResource '{key}' which is missing from DarkTheme.xaml.");
            }
        }

        Assert.Contains("ShadowColor", allReferencedKeys);
        Assert.Contains("WindowBackgroundBrush", allReferencedKeys);
    }

    [Fact]
    public void MigratedWindowXaml_IncludesThemedPeekAndControlDetails()
    {
        var repoRoot = FindRepositoryRoot();

        var settingsXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Addor", "Settings", "SettingsWindow.xaml"));
        Assert.Contains("TargetType=\"ComboBoxItem\"", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("SaveButtonStyle", settingsXaml, StringComparison.Ordinal);
        Assert.Contains("{DynamicResource DividerBrush}", settingsXaml, StringComparison.Ordinal);

        var alertXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Addor", "Notifications", "AlertBannerWindow.xaml"));
        Assert.Contains("x:Name=\"PeekMessageBorder\"", alertXaml, StringComparison.Ordinal);
        Assert.Contains("{DynamicResource SurfaceSubtleBrush}", alertXaml, StringComparison.Ordinal);

        var historyXaml = File.ReadAllText(Path.Combine(repoRoot, "src", "Addor", "Notifications", "MentionHistoryWindow.xaml"));
        Assert.Contains("x:Name=\"PeekPanelBorder\"", historyXaml, StringComparison.Ordinal);
        Assert.Contains("CaretBrush=\"{DynamicResource PrimaryTextBrush}\"", historyXaml, StringComparison.Ordinal);
        Assert.Contains("DropShadowEffect Color=\"{DynamicResource ShadowColor}\"", historyXaml, StringComparison.Ordinal);
    }

    [Fact]
    public void ThemedTrayMenuRendererAndColorTable_ProduceDistinctLightAndDarkColors()
    {
        var lightRenderer = new ThemedTrayMenuRenderer(EffectiveTheme.Light);
        var darkRenderer = new ThemedTrayMenuRenderer(EffectiveTheme.Dark);

        Assert.Equal(EffectiveTheme.Light, lightRenderer.Theme);
        Assert.Equal(EffectiveTheme.Dark, darkRenderer.Theme);
        Assert.Equal(EffectiveTheme.Light, lightRenderer.ColorTable.Theme);
        Assert.Equal(EffectiveTheme.Dark, darkRenderer.ColorTable.Theme);

        Assert.False(lightRenderer.ColorTable.UseSystemColors);
        Assert.False(darkRenderer.ColorTable.UseSystemColors);

        Assert.NotEqual(lightRenderer.ColorTable.ToolStripDropDownBackground, darkRenderer.ColorTable.ToolStripDropDownBackground);
        Assert.NotEqual(lightRenderer.ColorTable.ImageMarginGradientBegin, darkRenderer.ColorTable.ImageMarginGradientBegin);
        Assert.NotEqual(lightRenderer.ColorTable.MenuBorder, darkRenderer.ColorTable.MenuBorder);
        Assert.NotEqual(lightRenderer.ColorTable.MenuItemSelected, darkRenderer.ColorTable.MenuItemSelected);
        Assert.NotEqual(lightRenderer.ColorTable.MenuItemPressedGradientBegin, darkRenderer.ColorTable.MenuItemPressedGradientBegin);
        Assert.NotEqual(lightRenderer.ColorTable.SeparatorDark, darkRenderer.ColorTable.SeparatorDark);
        Assert.NotEqual(lightRenderer.ColorTable.MenuTextColor, darkRenderer.ColorTable.MenuTextColor);
        Assert.NotEqual(lightRenderer.ColorTable.DisabledMenuTextColor, darkRenderer.ColorTable.DisabledMenuTextColor);
    }

    [Fact]
    public void ThemedTrayMenuRenderer_RendersEnabledDisabledTextArrowsAndSeparatorsWithoutThrowing()
    {
        using var bitmap = new Bitmap(220, 40);
        using var graphics = Graphics.FromImage(bitmap);
        using var font = new Font(FontFamily.GenericSansSerif, 9f);

        foreach (var theme in new[] { EffectiveTheme.Light, EffectiveTheme.Dark })
        {
            var renderer = new ThemedTrayMenuRenderer(theme);
            var enabledItem = new ToolStripMenuItem("Check Now") { Enabled = true };
            var disabledItem = new ToolStripMenuItem("Resume") { Enabled = false };
            var separator = new ToolStripSeparator { Width = 180, Height = 6 };

            var enabledTextArgs = new ToolStripItemTextRenderEventArgs(
                graphics,
                enabledItem,
                enabledItem.Text,
                new Rectangle(0, 0, 180, 24),
                Color.Empty,
                font,
                TextFormatFlags.Left);
            renderer.DrawItemText(enabledTextArgs);
            Assert.Equal(renderer.ColorTable.MenuTextColor, enabledTextArgs.TextColor);

            var disabledTextArgs = new ToolStripItemTextRenderEventArgs(
                graphics,
                disabledItem,
                disabledItem.Text,
                new Rectangle(0, 0, 180, 24),
                Color.Empty,
                font,
                TextFormatFlags.Left);
            renderer.DrawItemText(disabledTextArgs);
            Assert.Equal(renderer.ColorTable.DisabledMenuTextColor, disabledTextArgs.TextColor);

            var enabledArrowArgs = new ToolStripArrowRenderEventArgs(
                graphics,
                enabledItem,
                new Rectangle(160, 4, 16, 16),
                Color.Empty,
                ArrowDirection.Right);
            renderer.DrawArrow(enabledArrowArgs);
            Assert.Equal(renderer.ColorTable.MenuTextColor, enabledArrowArgs.ArrowColor);

            var disabledArrowArgs = new ToolStripArrowRenderEventArgs(
                graphics,
                disabledItem,
                new Rectangle(160, 4, 16, 16),
                Color.Empty,
                ArrowDirection.Right);
            renderer.DrawArrow(disabledArrowArgs);
            Assert.Equal(renderer.ColorTable.DisabledMenuTextColor, disabledArrowArgs.ArrowColor);

            renderer.DrawSeparator(new ToolStripSeparatorRenderEventArgs(graphics, separator, vertical: false));
        }
    }

    [Fact]
    public void TrayController_AppliesInitialThemeUpdatesLiveOnThemeChangedAndStopsAfterDispose()
    {
        var themeService = new FakeThemeService(EffectiveTheme.Dark);
        var dispatcher = new RecordingUiThreadDispatcher();
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));

        var controller = new TrayController(
            NullLogger<TrayController>.Instance,
            timeProvider,
            dispatcher,
            notificationService: null,
            themeService: themeService);

        Assert.Equal(1, themeService.SubscriberCount);

        controller.Initialize();
        var invokeCountAfterInit = dispatcher.InvokeCount;

        var menu = controller.ContextMenu;
        Assert.NotNull(menu);
        var darkRenderer = Assert.IsType<ThemedTrayMenuRenderer>(menu.Renderer);
        Assert.Equal(EffectiveTheme.Dark, darkRenderer.Theme);
        Assert.Equal(darkRenderer.ColorTable.ToolStripDropDownBackground, menu.BackColor);
        Assert.Equal(darkRenderer.ColorTable.MenuTextColor, menu.ForeColor);

        var snoozeItem = menu.Items.OfType<ToolStripMenuItem>().Single(i => i.Name == "Snooze");
        var snoozeDarkRenderer = Assert.IsType<ThemedTrayMenuRenderer>(snoozeItem.DropDown.Renderer);
        Assert.Equal(EffectiveTheme.Dark, snoozeDarkRenderer.Theme);

        themeService.RaiseThemeChanged(EffectiveTheme.Light);

        Assert.Equal(invokeCountAfterInit + 1, dispatcher.InvokeCount);
        var lightRenderer = Assert.IsType<ThemedTrayMenuRenderer>(menu.Renderer);
        Assert.Equal(EffectiveTheme.Light, lightRenderer.Theme);
        Assert.Equal(lightRenderer.ColorTable.ToolStripDropDownBackground, menu.BackColor);
        Assert.Equal(lightRenderer.ColorTable.MenuTextColor, menu.ForeColor);

        var snoozeLightRenderer = Assert.IsType<ThemedTrayMenuRenderer>(snoozeItem.DropDown.Renderer);
        Assert.Equal(EffectiveTheme.Light, snoozeLightRenderer.Theme);

        controller.Dispose();
        var invokeCountAfterDispose = dispatcher.InvokeCount;

        Assert.Equal(0, themeService.SubscriberCount);

        themeService.RaiseThemeChanged(EffectiveTheme.Dark);
        Assert.Equal(invokeCountAfterDispose, dispatcher.InvokeCount);
    }

    [Fact]
    public void SettingsWindow_WithThemeService_LoadsWithMergedThemeResourcesAndUnsubscribesOnClose()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"addor-settings-theme-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var configService = new JsonConfigService(Path.Combine(tempDir, "config.json"));
            configService.Load();
            var startupService = new FakeStartupRegistrationService();
            var viewModel = new SettingsViewModel(configService, startupService, NullLogger<SettingsViewModel>.Instance);
            var themeService = new FakeThemeService(EffectiveTheme.Dark);

            RunOnStaThread(() =>
            {
                var window = new SettingsWindow(viewModel, themeService);
                WpfThemeApplicator.ApplyTheme(window.Resources, EffectiveTheme.Dark);
                Assert.Equal(1, themeService.SubscriberCount);

                themeService.RaiseThemeChanged(EffectiveTheme.Light);

                window.Close();
                Assert.Equal(0, themeService.SubscriberCount);
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void AppHostBuilder_WiresThemeServiceIntoTrayControllerAndSettingsWindowService()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"addor-theme-wiring-{Guid.NewGuid():N}");
        try
        {
            var configPath = Path.Combine(tempDir, "config.json");
            using var host = AppHostBuilder.BuildHost([], tempDir, configPath);

            var themeService = host.Services.GetRequiredService<IThemeService>();
            var trayController = host.Services.GetRequiredService<ITrayController>();
            var settingsService = host.Services.GetRequiredService<ISettingsWindowService>();

            Assert.NotNull(themeService);
            Assert.IsType<TrayController>(trayController);
            Assert.IsType<SettingsWindowService>(settingsService);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "Addor.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Addor.sln from test base directory.");
    }

    private static void RunOnStaThread(Action action)
    {
        Exception? capturedException = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                capturedException = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (capturedException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(capturedException).Throw();
        }
    }

    [GeneratedRegex("#[0-9A-Fa-f]{3,8}")]
    private static partial Regex HexColorRegex();

    [GeneratedRegex(@"\{DynamicResource\s+([A-Za-z0-9_.-]+)\s*\}")]
    private static partial Regex DynamicResourceRegex();

    private sealed class FakeThemeService : IThemeService
    {
        private EventHandler<ThemeChangedEventArgs>? _themeChanged;

        public FakeThemeService(EffectiveTheme initialTheme)
        {
            CurrentTheme = initialTheme;
        }

        public AppThemeMode ConfiguredMode => AppThemeMode.System;

        public EffectiveTheme CurrentTheme { get; private set; }

        public int SubscriberCount { get; private set; }

        public event EventHandler<ThemeChangedEventArgs>? ThemeChanged
        {
            add
            {
                _themeChanged += value;
                SubscriberCount++;
            }
            remove
            {
                _themeChanged -= value;
                SubscriberCount = Math.Max(0, SubscriberCount - 1);
            }
        }

        public void RaiseThemeChanged(EffectiveTheme nextTheme)
        {
            var previous = CurrentTheme;
            CurrentTheme = nextTheme;
            _themeChanged?.Invoke(this, new ThemeChangedEventArgs(previous, nextTheme, AppThemeMode.System));
        }

        public void Dispose()
        {
        }
    }

    private sealed class RecordingUiThreadDispatcher : IUiThreadDispatcher
    {
        public int InvokeCount { get; private set; }

        public bool CheckAccess() => true;

        public void Invoke(Action action)
        {
            InvokeCount++;
            action();
        }

        public void BeginInvoke(Action action)
        {
            action();
        }
    }

    private sealed class FakeStartupRegistrationService : IStartupRegistrationService
    {
        public string? LastError => null;

        public bool IsEnabled() => false;

        public bool SetEnabled(bool enabled) => true;

        public bool Reconcile(bool startWithWindows) => true;
    }

    private sealed class FakeTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
