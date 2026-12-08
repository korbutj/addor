using Addor.Core.Configuration;
using Addor.Shell;
using Addor.Core.Shell;
using Addor.Themes;
using Addor.Core.Themes;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Addor.Tests;

public sealed class ThemeServiceTests
{
    [Theory]
    [InlineData(ThemeMode.Light, EffectiveTheme.Dark, EffectiveTheme.Light)]
    [InlineData(ThemeMode.Light, EffectiveTheme.Light, EffectiveTheme.Light)]
    [InlineData(ThemeMode.Dark, EffectiveTheme.Light, EffectiveTheme.Dark)]
    [InlineData(ThemeMode.Dark, EffectiveTheme.Dark, EffectiveTheme.Dark)]
    [InlineData(ThemeMode.System, EffectiveTheme.Light, EffectiveTheme.Light)]
    [InlineData(ThemeMode.System, EffectiveTheme.Dark, EffectiveTheme.Dark)]
    public void Constructor_ResolvesEffectiveThemeFromConfigAndSystemTheme(
        ThemeMode configuredMode,
        EffectiveTheme systemTheme,
        EffectiveTheme expectedTheme)
    {
        var configService = new FakeConfigService(new AppConfig { ThemeMode = configuredMode });
        var systemProvider = new FakeSystemThemeProvider(systemTheme);

        using var service = new ThemeService(configService, systemProvider);

        Assert.Equal(configuredMode, service.ConfiguredMode);
        Assert.Equal(expectedTheme, service.CurrentTheme);
    }

    [Fact]
    public void ConfigChanged_RaisesThemeChanged_WhenEffectiveThemeChanges()
    {
        var configService = new FakeConfigService(new AppConfig { ThemeMode = ThemeMode.Light });
        var systemProvider = new FakeSystemThemeProvider(EffectiveTheme.Dark);
        using var service = new ThemeService(configService, systemProvider);

        var events = new List<ThemeChangedEventArgs>();
        service.ThemeChanged += (_, args) => events.Add(args);

        configService.UpdateConfig(new AppConfig { ThemeMode = ThemeMode.Dark });

        var change = Assert.Single(events);
        Assert.Equal(EffectiveTheme.Light, change.PreviousTheme);
        Assert.Equal(EffectiveTheme.Dark, change.CurrentTheme);
        Assert.Equal(ThemeMode.Dark, change.ConfiguredMode);
        Assert.Equal(ThemeMode.Dark, service.ConfiguredMode);
        Assert.Equal(EffectiveTheme.Dark, service.CurrentTheme);

        configService.UpdateConfig(new AppConfig { ThemeMode = ThemeMode.System });
        Assert.Single(events);
        Assert.Equal(ThemeMode.System, service.ConfiguredMode);

        systemProvider.SetSystemTheme(EffectiveTheme.Light);
        Assert.Equal(2, events.Count);
        Assert.Equal(EffectiveTheme.Dark, events[1].PreviousTheme);
        Assert.Equal(EffectiveTheme.Light, events[1].CurrentTheme);
        Assert.Equal(ThemeMode.System, events[1].ConfiguredMode);
    }

    [Fact]
    public void ConfigChanged_DoesNotRaiseThemeChanged_WhenEffectiveThemeRemainsUnchanged()
    {
        var configService = new FakeConfigService(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            ThemeMode = ThemeMode.System
        });
        var systemProvider = new FakeSystemThemeProvider(EffectiveTheme.Light);
        using var service = new ThemeService(configService, systemProvider);

        var events = new List<ThemeChangedEventArgs>();
        service.ThemeChanged += (_, args) => events.Add(args);

        // System (currently Light) -> explicit Light: effective theme stays Light.
        configService.UpdateConfig(configService.Current with { ThemeMode = ThemeMode.Light });
        // Unrelated config change while Light remains Light.
        configService.UpdateConfig(configService.Current with { PollIntervalSeconds = 120 });

        Assert.Empty(events);
        Assert.Equal(ThemeMode.Light, service.ConfiguredMode);
        Assert.Equal(EffectiveTheme.Light, service.CurrentTheme);
    }

    [Fact]
    public void SystemThemeChanged_RaisesThemeChanged_OnlyInSystemMode()
    {
        var configService = new FakeConfigService(new AppConfig { ThemeMode = ThemeMode.System });
        var systemProvider = new FakeSystemThemeProvider(EffectiveTheme.Light);
        using var service = new ThemeService(configService, systemProvider);

        var events = new List<ThemeChangedEventArgs>();
        service.ThemeChanged += (_, args) => events.Add(args);

        systemProvider.SetSystemTheme(EffectiveTheme.Dark);

        var change = Assert.Single(events);
        Assert.Equal(EffectiveTheme.Light, change.PreviousTheme);
        Assert.Equal(EffectiveTheme.Dark, change.CurrentTheme);
        Assert.Equal(ThemeMode.System, change.ConfiguredMode);
        Assert.Equal(EffectiveTheme.Dark, service.CurrentTheme);

        // Firing again with no actual OS theme change should not emit a duplicate event.
        systemProvider.RaiseSystemThemeChangedOnly();
        Assert.Single(events);
    }

    [Theory]
    [InlineData(ThemeMode.Light)]
    [InlineData(ThemeMode.Dark)]
    public void SystemThemeChanged_DoesNotRaiseThemeChanged_InExplicitMode(ThemeMode explicitMode)
    {
        var configService = new FakeConfigService(new AppConfig { ThemeMode = explicitMode });
        var systemProvider = new FakeSystemThemeProvider(EffectiveTheme.Light);
        using var service = new ThemeService(configService, systemProvider);

        var events = new List<ThemeChangedEventArgs>();
        service.ThemeChanged += (_, args) => events.Add(args);

        systemProvider.SetSystemTheme(EffectiveTheme.Dark);
        systemProvider.SetSystemTheme(EffectiveTheme.Light);

        Assert.Empty(events);
        Assert.Equal(
            explicitMode == ThemeMode.Light ? EffectiveTheme.Light : EffectiveTheme.Dark,
            service.CurrentTheme);
    }

    [Fact]
    public void Dispose_UnsubscribesFromConfigAndSystemThemeProviders()
    {
        var configService = new FakeConfigService(new AppConfig { ThemeMode = ThemeMode.System });
        var systemProvider = new FakeSystemThemeProvider(EffectiveTheme.Light);
        var service = new ThemeService(configService, systemProvider);

        Assert.Equal(1, configService.SubscriberCount);
        Assert.Equal(1, systemProvider.SubscriberCount);

        var events = new List<ThemeChangedEventArgs>();
        service.ThemeChanged += (_, args) => events.Add(args);

        service.Dispose();
        // Idempotent second dispose should also succeed cleanly.
        service.Dispose();

        Assert.Equal(0, configService.SubscriberCount);
        Assert.Equal(0, systemProvider.SubscriberCount);

        systemProvider.SetSystemTheme(EffectiveTheme.Dark);
        configService.UpdateConfig(new AppConfig { ThemeMode = ThemeMode.Dark });

        Assert.Empty(events);
        Assert.Equal(EffectiveTheme.Light, service.CurrentTheme);
        Assert.Equal(ThemeMode.System, service.ConfiguredMode);
    }

    [Theory]
    [InlineData(0, EffectiveTheme.Dark)]
    [InlineData(1, EffectiveTheme.Light)]
    [InlineData(2, EffectiveTheme.Light)]
    [InlineData(null, EffectiveTheme.Light)]
    [InlineData("invalid", EffectiveTheme.Light)]
    public void WindowsSystemThemeProvider_ParseAppsUseLightThemeValue_MapsExpectedTheme(
        object? registryValue,
        EffectiveTheme expected)
    {
        Assert.Equal(expected, WindowsSystemThemeProvider.ParseAppsUseLightThemeValue(registryValue));
    }

    [Fact]
    public void AppHostBuilder_RegistersThemeServicesAsSingletons()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"addor-theme-host-tests-{Guid.NewGuid():N}");
        try
        {
            var configPath = Path.Combine(tempDir, "config.json");
            using var host = AppHostBuilder.BuildHost([], tempDir, configPath);

            var provider1 = host.Services.GetRequiredService<ISystemThemeProvider>();
            var provider2 = host.Services.GetRequiredService<ISystemThemeProvider>();
            var themeService1 = host.Services.GetRequiredService<IThemeService>();
            var themeService2 = host.Services.GetRequiredService<IThemeService>();

            Assert.IsType<WindowsSystemThemeProvider>(provider1);
            Assert.Same(provider1, provider2);
            Assert.IsType<ThemeService>(themeService1);
            Assert.Same(themeService1, themeService2);
            Assert.Equal(ThemeMode.System, themeService1.ConfiguredMode);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class FakeConfigService : IConfigService
    {
        private EventHandler<ConfigChangedEventArgs>? _configChanged;

        public FakeConfigService(AppConfig initial)
        {
            Current = initial;
        }

        public string ConfigFilePath => "fake-config.json";

        public AppConfig Current { get; private set; }

        public int SubscriberCount { get; private set; }

        public event EventHandler<ConfigChangedEventArgs>? ConfigChanged
        {
            add
            {
                _configChanged += value;
                SubscriberCount++;
            }
            remove
            {
                _configChanged -= value;
                SubscriberCount = Math.Max(0, SubscriberCount - 1);
            }
        }

        public AppConfig Load() => Current;

        public AppConfig Save(AppConfig config)
        {
            UpdateConfig(config);
            return Current;
        }

        public ConfigValidationResult Validate(AppConfig config, bool allowEmptyOrganizationUrl = false) =>
            AppConfigValidator.Validate(config, allowEmptyOrganizationUrl);

        public void UpdateConfig(AppConfig nextConfig)
        {
            var previous = Current;
            Current = nextConfig;
            _configChanged?.Invoke(this, new ConfigChangedEventArgs(previous, nextConfig));
        }
    }

    private sealed class FakeSystemThemeProvider : ISystemThemeProvider
    {
        private EventHandler? _systemThemeChanged;
        private EffectiveTheme _theme;

        public FakeSystemThemeProvider(EffectiveTheme initialTheme)
        {
            _theme = initialTheme;
        }

        public int SubscriberCount { get; private set; }

        public event EventHandler? SystemThemeChanged
        {
            add
            {
                _systemThemeChanged += value;
                SubscriberCount++;
            }
            remove
            {
                _systemThemeChanged -= value;
                SubscriberCount = Math.Max(0, SubscriberCount - 1);
            }
        }

        public EffectiveTheme GetSystemTheme() => _theme;

        public void SetSystemTheme(EffectiveTheme theme)
        {
            _theme = theme;
            _systemThemeChanged?.Invoke(this, EventArgs.Empty);
        }

        public void RaiseSystemThemeChangedOnly()
        {
            _systemThemeChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
