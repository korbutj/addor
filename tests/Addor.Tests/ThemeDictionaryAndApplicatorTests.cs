using System.Windows;
using System.Windows.Media;
using Addor.Core.Configuration;
using Addor.Shell;
using Addor.Core.Shell;
using Addor.Themes;
using Addor.Core.Themes;
using Addor.Tray;
using Addor.Core.Tray;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using AppThemeMode = Addor.Core.Configuration.ThemeMode;
using WpfColor = System.Windows.Media.Color;

namespace Addor.Tests;

public sealed class ThemeDictionaryAndApplicatorTests
{
    private static readonly string[] ExpectedBrushKeys =
    [
        // Surfaces
        "WindowBackgroundBrush",
        "SurfaceBackgroundBrush",
        "SurfaceElevatedBrush",
        "SurfaceSubtleBrush",
        "SurfaceHoverBrush",
        "SurfacePressedBrush",
        "CardBackgroundBrush",
        "CardHoverBackgroundBrush",
        "CardUnreadBackgroundBrush",
        "CardUnreadHoverBackgroundBrush",
        "InputBackgroundBrush",
        "InputDisabledBackgroundBrush",
        "EmptyStateIconBackgroundBrush",

        // Borders & Dividers
        "WindowBorderBrush",
        "CardBorderBrush",
        "CardHoverBorderBrush",
        "CardUnreadBorderBrush",
        "CardUnreadHoverBorderBrush",
        "DividerBrush",
        "HeaderBorderBrush",
        "InputBorderBrush",
        "ControlBorderBrush",
        "ControlHoverBorderBrush",

        // Text Hierarchy
        "PrimaryTextBrush",
        "HeadingTextBrush",
        "BodyTextBrush",
        "SecondaryTextBrush",
        "MutedTextBrush",
        "SubtleTextBrush",
        "DisabledTextBrush",
        "InverseTextBrush",

        // Accent & Actions
        "AccentBrush",
        "AccentHoverBrush",
        "AccentPressedBrush",
        "AccentTextBrush",
        "AccentSubtleBackgroundBrush",
        "AccentSubtleHoverBrush",
        "AccentSubtleBorderBrush",
        "AccentSubtleHoverBorderBrush",
        "SecondaryButtonBackgroundBrush",
        "SecondaryButtonHoverBrush",
        "SecondaryButtonPressedBrush",
        "SecondaryButtonTextBrush",
        "FilterTabBackgroundBrush",
        "FilterTabHoverBrush",
        "FilterTabTextBrush",
        "FilterTabBorderBrush",

        // Source Badges & Accent Bars
        "SourceWorkItemAccentBrush",
        "SourcePullRequestAccentBrush",
        "SourceReviewerAccentBrush",
        "SourceBadgeDefaultBackgroundBrush",
        "SourceBadgeDefaultTextBrush",
        "SourceBadgeWorkItemBackgroundBrush",
        "SourceBadgeWorkItemTextBrush",
        "SourceBadgePullRequestBackgroundBrush",
        "SourceBadgePullRequestTextBrush",
        "SourceBadgeReviewerBackgroundBrush",
        "SourceBadgeReviewerTextBrush",

        // Feedback / Status
        "ErrorTextBrush",
        "WarningTextBrush"
    ];

    [Fact]
    public void LightAndDarkThemeDictionaries_LoadCleanly_HaveExactKeyParity_AndExpectedTypes()
    {
        var light = WpfThemeApplicator.LoadThemeDictionary(EffectiveTheme.Light);
        var dark = WpfThemeApplicator.LoadThemeDictionary(EffectiveTheme.Dark);

        Assert.NotEmpty(light);
        Assert.NotEmpty(dark);

        var lightKeys = light.Keys.Cast<object>().Select(k => k.ToString()!).OrderBy(k => k, StringComparer.Ordinal).ToList();
        var darkKeys = dark.Keys.Cast<object>().Select(k => k.ToString()!).OrderBy(k => k, StringComparer.Ordinal).ToList();

        Assert.Equal(lightKeys, darkKeys);

        foreach (var expectedKey in ExpectedBrushKeys)
        {
            Assert.True(light.Contains(expectedKey), $"LightTheme.xaml missing expected key '{expectedKey}'.");
            Assert.True(dark.Contains(expectedKey), $"DarkTheme.xaml missing expected key '{expectedKey}'.");
            Assert.IsType<SolidColorBrush>(light[expectedKey]);
            Assert.IsType<SolidColorBrush>(dark[expectedKey]);
        }

        Assert.True(light.Contains("ShadowColor"));
        Assert.True(dark.Contains("ShadowColor"));
        Assert.IsType<WpfColor>(light["ShadowColor"]);
        Assert.IsType<WpfColor>(dark["ShadowColor"]);

        foreach (var key in lightKeys)
        {
            if (key.EndsWith("Brush", StringComparison.Ordinal))
            {
                Assert.IsType<SolidColorBrush>(light[key]);
                Assert.IsType<SolidColorBrush>(dark[key]);
            }
        }
    }

    [Fact]
    public void LightAndDarkThemeDictionaries_HaveDistinctSurfaceTextAndShadowValues()
    {
        var light = WpfThemeApplicator.LoadThemeDictionary(EffectiveTheme.Light);
        var dark = WpfThemeApplicator.LoadThemeDictionary(EffectiveTheme.Dark);

        string[] distinctBrushTokens =
        [
            "WindowBackgroundBrush",
            "SurfaceBackgroundBrush",
            "SurfaceElevatedBrush",
            "CardBackgroundBrush",
            "CardUnreadBackgroundBrush",
            "PrimaryTextBrush",
            "HeadingTextBrush",
            "MutedTextBrush",
            "AccentBrush",
            "ErrorTextBrush",
            "WarningTextBrush"
        ];

        foreach (var token in distinctBrushTokens)
        {
            var lightBrush = Assert.IsType<SolidColorBrush>(light[token]);
            var darkBrush = Assert.IsType<SolidColorBrush>(dark[token]);
            Assert.NotEqual(lightBrush.Color, darkBrush.Color);
        }

        Assert.Equal(WpfColor.FromRgb(0x0F, 0x17, 0x2A), Assert.IsType<WpfColor>(light["ShadowColor"]));
        Assert.Equal(WpfColor.FromRgb(0x00, 0x00, 0x00), Assert.IsType<WpfColor>(dark["ShadowColor"]));
    }

    [Fact]
    public void ApplyTheme_SwapsLightAndDarkCleanly_WithoutDuplicates_AndPreservesUnrelatedDictionaries()
    {
        var unrelatedBefore = new ResourceDictionary { ["CustomKey"] = "KeepBefore" };
        var unrelatedAfter = new ResourceDictionary { ["AnotherKey"] = "KeepAfter" };

        var target = new ResourceDictionary();
        target.MergedDictionaries.Add(unrelatedBefore);
        target.MergedDictionaries.Add(unrelatedAfter);

        WpfThemeApplicator.ApplyTheme(target, EffectiveTheme.Light);

        Assert.Equal(3, target.MergedDictionaries.Count);
        Assert.Same(unrelatedBefore, target.MergedDictionaries[0]);
        Assert.Same(unrelatedAfter, target.MergedDictionaries[1]);
        var lightWindowBg = Assert.IsType<SolidColorBrush>(target["WindowBackgroundBrush"]).Color;
        Assert.Equal("KeepBefore", target["CustomKey"]);
        Assert.Equal("KeepAfter", target["AnotherKey"]);

        WpfThemeApplicator.ApplyTheme(target, EffectiveTheme.Dark);

        Assert.Equal(3, target.MergedDictionaries.Count);
        Assert.Same(unrelatedBefore, target.MergedDictionaries[0]);
        Assert.Same(unrelatedAfter, target.MergedDictionaries[1]);
        var darkWindowBg = Assert.IsType<SolidColorBrush>(target["WindowBackgroundBrush"]).Color;
        Assert.NotEqual(lightWindowBg, darkWindowBg);

        // Applying Dark again or switching back to Light should never accumulate duplicates.
        WpfThemeApplicator.ApplyTheme(target, EffectiveTheme.Dark);
        WpfThemeApplicator.ApplyTheme(target, EffectiveTheme.Light);

        Assert.Equal(3, target.MergedDictionaries.Count);
        Assert.Equal(lightWindowBg, Assert.IsType<SolidColorBrush>(target["WindowBackgroundBrush"]).Color);
        Assert.Equal("KeepBefore", target["CustomKey"]);
        Assert.Equal("KeepAfter", target["AnotherKey"]);
    }

    [Fact]
    public void InitializeAndThemeChanged_AppliesThemeViaDispatcher_AndStopsAfterDispose()
    {
        var themeService = new FakeThemeService(EffectiveTheme.Light);
        var dispatcher = new RecordingUiThreadDispatcher();
        var target = new ResourceDictionary();

        var applicator = new WpfThemeApplicator(
            themeService,
            dispatcher,
            resourceDictionaryProvider: () => target);

        applicator.Initialize();
        Assert.Equal(1, themeService.SubscriberCount);
        Assert.Equal(0, dispatcher.InvokeCount);
        var lightBg = Assert.IsType<SolidColorBrush>(target["WindowBackgroundBrush"]).Color;

        themeService.RaiseThemeChanged(EffectiveTheme.Dark);
        Assert.Equal(1, dispatcher.InvokeCount);
        Assert.Single(target.MergedDictionaries);
        var darkBg = Assert.IsType<SolidColorBrush>(target["WindowBackgroundBrush"]).Color;
        Assert.NotEqual(lightBg, darkBg);

        themeService.RaiseThemeChanged(EffectiveTheme.Light);
        Assert.Equal(2, dispatcher.InvokeCount);
        Assert.Single(target.MergedDictionaries);
        Assert.Equal(lightBg, Assert.IsType<SolidColorBrush>(target["WindowBackgroundBrush"]).Color);

        applicator.Dispose();
        // Idempotent second dispose should also succeed cleanly.
        applicator.Dispose();

        Assert.Equal(0, themeService.SubscriberCount);

        themeService.RaiseThemeChanged(EffectiveTheme.Dark);
        Assert.Equal(2, dispatcher.InvokeCount);
        Assert.Equal(lightBg, Assert.IsType<SolidColorBrush>(target["WindowBackgroundBrush"]).Color);
    }

    [Fact]
    public void ApplyTheme_WithNullResourceDictionaryProvider_DoesNotThrow()
    {
        var themeService = new FakeThemeService(EffectiveTheme.Dark);
        var dispatcher = new RecordingUiThreadDispatcher();

        using var applicator = new WpfThemeApplicator(
            themeService,
            dispatcher,
            resourceDictionaryProvider: () => null);

        applicator.Initialize();
        applicator.ApplyTheme(EffectiveTheme.Light);
        themeService.RaiseThemeChanged(EffectiveTheme.Dark);

        Assert.Equal(1, dispatcher.InvokeCount);
    }

    [Fact]
    public void WindowTitleBarThemeHelper_WithZeroHandle_ReturnsFalseWithoutThrowing()
    {
        Assert.False(WindowTitleBarThemeHelper.TryApplyTitleBarTheme(IntPtr.Zero, EffectiveTheme.Light));
        Assert.False(WindowTitleBarThemeHelper.TryApplyTitleBarTheme(IntPtr.Zero, EffectiveTheme.Dark));
    }

    [Fact]
    public void AppHostBuilder_RegistersWpfThemeApplicatorAsSingleton()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"addor-theme-applicator-host-{Guid.NewGuid():N}");
        try
        {
            var configPath = Path.Combine(tempDir, "config.json");
            using var host = AppHostBuilder.BuildHost([], tempDir, configPath);

            var applicator1 = host.Services.GetRequiredService<IWpfThemeApplicator>();
            var applicator2 = host.Services.GetRequiredService<IWpfThemeApplicator>();

            Assert.IsType<WpfThemeApplicator>(applicator1);
            Assert.Same(applicator1, applicator2);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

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
}
