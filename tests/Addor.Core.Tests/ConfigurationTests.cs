using System.Text.Json;
using Addor.Core.Configuration;
using Xunit;

namespace Addor.Core.Tests;

public sealed class ConfigurationTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-config-tests-{Guid.NewGuid():N}");

    private string ConfigPath => Path.Combine(_tempDir, "config.json");

    [Fact]
    public void Load_WhenFileDoesNotExist_GeneratesDefaultConfigAndPersistsIt()
    {
        var service = new JsonConfigService(ConfigPath);

        var loaded = service.Load();

        Assert.Equal(AppConfig.CreateDefault(), loaded);
        Assert.Equal(loaded, service.Current);
        Assert.True(File.Exists(ConfigPath));

        var reloaded = new JsonConfigService(ConfigPath).Load();
        Assert.Equal(AppConfig.CreateDefault(), reloaded);
    }

    [Fact]
    public void SaveAndLoad_RoundTripsValidConfigAtomicallyWithoutTempFiles()
    {
        var service = new JsonConfigService(ConfigPath);
        var expected = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            Projects = ["Platform", "WebApp"],
            PollIntervalSeconds = 120,
            SoundEnabled = false,
            CustomSoundPath = @"C:\Sounds\alert.wav",
            NotificationMode = NotificationMode.NativeToast,
            StartWithWindows = true,
            AlertOnNewReviewerAssignment = false
        };

        var saved = service.Save(expected);

        Assert.Equal(expected, saved);
        Assert.Equal(expected, service.Current);
        Assert.Empty(Directory.GetFiles(_tempDir, "*.tmp"));

        var json = File.ReadAllText(ConfigPath);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("NativeToast", doc.RootElement.GetProperty("notificationMode").GetString());

        var freshService = new JsonConfigService(ConfigPath);
        var reloaded = freshService.Load();
        Assert.Equal(expected, reloaded);
    }

    [Fact]
    public void Save_NormalizesOrganizationUrlProjectsAndCustomSoundPath()
    {
        var service = new JsonConfigService(ConfigPath);
        var input = new AppConfig
        {
            OrganizationUrl = "  https://dev.azure.com/contoso/  ",
            Projects = ["  Alpha ", "", "   ", "alpha", "Beta", "BETA ", "Gamma"],
            CustomSoundPath = "   "
        };

        var saved = service.Save(input);

        Assert.Equal("https://dev.azure.com/contoso", saved.OrganizationUrl);
        Assert.Equal(["Alpha", "Beta", "Gamma"], saved.Projects);
        Assert.Null(saved.CustomSoundPath);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://dev.azure.com/contoso")]
    [InlineData("not-a-url")]
    [InlineData("/relative/path")]
    public void Save_RejectsInvalidOrganizationUrl(string invalidOrgUrl)
    {
        var service = new JsonConfigService(ConfigPath);
        var initial = service.Load();
        var eventRaised = false;
        service.ConfigChanged += (_, _) => eventRaised = true;

        var invalid = new AppConfig { OrganizationUrl = invalidOrgUrl };

        var ex = Assert.Throws<ConfigValidationException>(() => service.Save(invalid));
        Assert.Contains(ex.Errors, e => e.Field == nameof(AppConfig.OrganizationUrl));
        Assert.False(eventRaised);
        Assert.Equal(initial, service.Current);
        Assert.Equal(initial, new JsonConfigService(ConfigPath).Load());
    }

    [Theory]
    [InlineData(14)]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(3601)]
    public void Save_RejectsOutOfBoundsPollInterval(int pollIntervalSeconds)
    {
        var service = new JsonConfigService(ConfigPath);
        var invalid = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            PollIntervalSeconds = pollIntervalSeconds
        };

        var ex = Assert.Throws<ConfigValidationException>(() => service.Save(invalid));
        Assert.Contains(ex.Errors, e => e.Field == nameof(AppConfig.PollIntervalSeconds));
    }

    [Theory]
    [InlineData(AppConfig.MinPollIntervalSeconds)]
    [InlineData(AppConfig.MaxPollIntervalSeconds)]
    public void Save_AcceptsBoundaryPollIntervals(int pollIntervalSeconds)
    {
        var service = new JsonConfigService(ConfigPath);
        var valid = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            PollIntervalSeconds = pollIntervalSeconds
        };

        var saved = service.Save(valid);

        Assert.Equal(pollIntervalSeconds, saved.PollIntervalSeconds);
    }

    [Fact]
    public void Save_RejectsUndefinedNotificationMode()
    {
        var service = new JsonConfigService(ConfigPath);
        var invalid = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            NotificationMode = (NotificationMode)999
        };

        var ex = Assert.Throws<ConfigValidationException>(() => service.Save(invalid));
        Assert.Contains(ex.Errors, e => e.Field == nameof(AppConfig.NotificationMode));
    }

    [Fact]
    public void Load_WhenJsonIsCorrupt_BacksUpFileAndFallsBackToDefaults()
    {
        Directory.CreateDirectory(_tempDir);
        const string corruptContent = "{ not valid json !!!";
        File.WriteAllText(ConfigPath, corruptContent);

        var service = new JsonConfigService(ConfigPath);
        var loaded = service.Load();

        Assert.Equal(AppConfig.CreateDefault(), loaded);

        var backups = Directory.GetFiles(_tempDir, "config.json.corrupt.*.bak");
        var backupFile = Assert.Single(backups);
        Assert.Equal(corruptContent, File.ReadAllText(backupFile));

        var repaired = new JsonConfigService(ConfigPath).Load();
        Assert.Equal(AppConfig.CreateDefault(), repaired);
    }

    [Theory]
    [InlineData("""{"organizationUrl": "https://dev.azure.com/contoso", "pollIntervalSeconds": 5}""")]
    [InlineData("""{"organizationUrl": "http://example.com", "pollIntervalSeconds": 60}""")]
    public void Load_WhenConfigHasInvalidValues_BacksUpFileAndFallsBackToDefaults(string invalidJson)
    {
        Directory.CreateDirectory(_tempDir);
        File.WriteAllText(ConfigPath, invalidJson);

        var service = new JsonConfigService(ConfigPath);
        var loaded = service.Load();

        Assert.Equal(AppConfig.CreateDefault(), loaded);

        var backups = Directory.GetFiles(_tempDir, "config.json.corrupt.*.bak");
        var backupFile = Assert.Single(backups);
        Assert.Equal(invalidJson, File.ReadAllText(backupFile));
    }

    [Fact]
    public void Save_EmitsConfigChangedWithOldAndNewConfig()
    {
        var service = new JsonConfigService(ConfigPath);
        var initial = service.Load();

        ConfigChangedEventArgs? captured = null;
        service.ConfigChanged += (_, args) => captured = args;

        var updated = initial with
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            PollIntervalSeconds = 90
        };

        service.Save(updated);

        Assert.NotNull(captured);
        Assert.Equal(initial, captured.OldConfig);
        Assert.Equal(updated, captured.NewConfig);
    }

    [Fact]
    public void Load_AfterExternalChange_EmitsConfigChangedOnlyWhenChanged()
    {
        var service = new JsonConfigService(ConfigPath);
        var first = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            Projects = ["Core"]
        };
        service.Save(first);

        var events = new List<ConfigChangedEventArgs>();
        service.ConfigChanged += (_, args) => events.Add(args);

        service.Load();
        Assert.Empty(events);

        var second = first with
        {
            PollIntervalSeconds = 45,
            Projects = ["Core", "Portal"]
        };
        new JsonConfigService(ConfigPath).Save(second);

        service.Load();

        var change = Assert.Single(events);
        Assert.Equal(first, change.OldConfig);
        Assert.Equal(second, change.NewConfig);
    }

    [Theory]
    [InlineData(ThemeMode.System)]
    [InlineData(ThemeMode.Light)]
    [InlineData(ThemeMode.Dark)]
    public void SaveAndLoad_RoundTripsThemeMode(ThemeMode themeMode)
    {
        var service = new JsonConfigService(ConfigPath);
        var config = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            ThemeMode = themeMode
        };

        var saved = service.Save(config);
        Assert.Equal(themeMode, saved.ThemeMode);

        var reloaded = new JsonConfigService(ConfigPath).Load();
        Assert.Equal(themeMode, reloaded.ThemeMode);
        Assert.Equal(config, reloaded);
    }

    [Fact]
    public void Load_WhenLegacyConfigLacksThemeMode_DefaultsToSystem()
    {
        Directory.CreateDirectory(_tempDir);
        const string legacyJson = """
            {
              "organizationUrl": "https://dev.azure.com/contoso",
              "projects": ["Core"],
              "pollIntervalSeconds": 60,
              "soundEnabled": true,
              "notificationMode": "Banner",
              "startWithWindows": false,
              "alertOnNewReviewerAssignment": true
            }
            """;
        File.WriteAllText(ConfigPath, legacyJson);

        var loaded = new JsonConfigService(ConfigPath).Load();

        Assert.Equal(ThemeMode.System, loaded.ThemeMode);
        Assert.Equal("https://dev.azure.com/contoso", loaded.OrganizationUrl);
    }

    [Fact]
    public void Save_RejectsUndefinedThemeMode()
    {
        var service = new JsonConfigService(ConfigPath);
        var invalid = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            ThemeMode = (ThemeMode)99
        };

        var ex = Assert.Throws<ConfigValidationException>(() => service.Save(invalid));
        Assert.Contains(ex.Errors, e => e.Field == nameof(AppConfig.ThemeMode));
    }

    [Fact]
    public void EqualsAndGetHashCode_ReflectThemeMode()
    {
        var baseConfig = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            ThemeMode = ThemeMode.Light
        };
        var identical = baseConfig with { };
        var differentTheme = baseConfig with { ThemeMode = ThemeMode.Dark };

        Assert.True(baseConfig.Equals(identical));
        Assert.Equal(baseConfig.GetHashCode(), identical.GetHashCode());
        Assert.False(baseConfig.Equals(differentTheme));
        Assert.NotEqual(baseConfig, differentTheme);
    }

    [Fact]
    public void AlertOnOwnedPrComments_DefaultsToTrue_DistinguishesEquality_AndRoundTripsJson()
    {
        var defaults = AppConfig.CreateDefault();
        Assert.True(defaults.AlertOnOwnedPrComments);

        var enabled = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            AlertOnOwnedPrComments = true
        };
        var disabled = enabled with { AlertOnOwnedPrComments = false };
        var disabledCopy = disabled with { };

        Assert.False(enabled.Equals(disabled));
        Assert.NotEqual(enabled, disabled);
        Assert.NotEqual(enabled.GetHashCode(), disabled.GetHashCode());
        Assert.True(disabled.Equals(disabledCopy));
        Assert.Equal(disabled.GetHashCode(), disabledCopy.GetHashCode());

        var service = new JsonConfigService(ConfigPath);

        service.Save(disabled);
        var jsonDisabled = File.ReadAllText(ConfigPath);
        using (var doc = JsonDocument.Parse(jsonDisabled))
        {
            Assert.False(doc.RootElement.GetProperty("alertOnOwnedPrComments").GetBoolean());
        }

        Assert.False(new JsonConfigService(ConfigPath).Load().AlertOnOwnedPrComments);

        service.Save(enabled);
        Assert.True(new JsonConfigService(ConfigPath).Load().AlertOnOwnedPrComments);
    }

    [Fact]
    public void Load_WhenLegacyConfigLacksAlertOnOwnedPrComments_DefaultsToTrue()
    {
        Directory.CreateDirectory(_tempDir);
        const string legacyJson = """
            {
              "organizationUrl": "https://dev.azure.com/contoso",
              "projects": ["Core"],
              "pollIntervalSeconds": 60,
              "soundEnabled": true,
              "notificationMode": "Banner",
              "startWithWindows": false,
              "alertOnNewReviewerAssignment": true,
              "themeMode": "System"
            }
            """;
        File.WriteAllText(ConfigPath, legacyJson);

        var loaded = new JsonConfigService(ConfigPath).Load();

        Assert.True(loaded.AlertOnOwnedPrComments);
        Assert.Equal("https://dev.azure.com/contoso", loaded.OrganizationUrl);
    }

    [Fact]
    public void RepositoryMappingsAndClaudeSettings_DefaultsAndEquality_BehaveCorrectly()
    {
        var defaults = AppConfig.CreateDefault();
        Assert.Empty(defaults.RepositoryMappings);
        Assert.Equal(ClaudeTerminalPreference.Auto, defaults.ClaudeTerminalPreference);
        Assert.Equal(AppConfig.DefaultClaudeCliCommand, defaults.ClaudeCliCommand);

        var repoA = new RepositoryMapping { Name = "addor", LocalPath = @"C:\repos\addor", Description = "Desktop app" };
        var repoB = new RepositoryMapping { Name = "api", LocalPath = @"C:\repos\api", Description = "Backend API" };

        var first = defaults with
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            RepositoryMappings = [repoA, repoB],
            ClaudeTerminalPreference = ClaudeTerminalPreference.WindowsTerminal,
            ClaudeCliCommand = "claude-dev"
        };
        var same = first with
        {
            RepositoryMappings =
            [
                new RepositoryMapping { Name = "addor", LocalPath = @"C:\repos\addor", Description = "Desktop app" },
                new RepositoryMapping { Name = "api", LocalPath = @"C:\repos\api", Description = "Backend API" }
            ]
        };
        var reordered = first with { RepositoryMappings = [repoB, repoA] };
        var diffTerminal = first with { ClaudeTerminalPreference = ClaudeTerminalPreference.PowerShell };
        var diffCli = first with { ClaudeCliCommand = "claude" };

        Assert.Equal(first, same);
        Assert.Equal(first.GetHashCode(), same.GetHashCode());
        Assert.NotEqual(first, reordered);
        Assert.NotEqual(first, diffTerminal);
        Assert.NotEqual(first, diffCli);
    }

    [Fact]
    public void Normalize_TrimsRepositoryMappingsAndDefaultsBlankClaudeCliCommand()
    {
        var config = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            ClaudeCliCommand = "   ",
            RepositoryMappings =
            [
                null!,
                new RepositoryMapping
                {
                    Name = "  addor  ",
                    LocalPath = @"  C:\repos\addor\\  ",
                    Description = "  Tray app  "
                },
                new RepositoryMapping
                {
                    Name = "root",
                    LocalPath = @"C:\",
                    Description = ""
                }
            ]
        };

        var normalized = AppConfigValidator.Normalize(config);

        Assert.Equal(AppConfig.DefaultClaudeCliCommand, normalized.ClaudeCliCommand);
        Assert.Equal(2, normalized.RepositoryMappings.Count);
        Assert.Equal("addor", normalized.RepositoryMappings[0].Name);
        Assert.Equal(@"C:\repos\addor", normalized.RepositoryMappings[0].LocalPath);
        Assert.Equal("Tray app", normalized.RepositoryMappings[0].Description);
        Assert.Equal(@"C:\", normalized.RepositoryMappings[1].LocalPath);
    }

    [Fact]
    public void Validate_InvalidRepositoryMappingsAndClaudeSettings_ReturnsIndexedErrors()
    {
        var invalidChar = Path.GetInvalidPathChars()[0];
        var config = new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            ClaudeTerminalPreference = (ClaudeTerminalPreference)999,
            ClaudeCliCommand = "claude\n--bad",
            RepositoryMappings =
            [
                new RepositoryMapping { Name = " ", LocalPath = "relative/path" },
                new RepositoryMapping { Name = "Addor", LocalPath = @"C:\repos\addor" },
                new RepositoryMapping { Name = "addor", LocalPath = $"C:\\repos\\bad{invalidChar}" },
                new RepositoryMapping { Name = "EmptyPath", LocalPath = "   " }
            ]
        };

        var result = AppConfigValidator.Validate(config);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Field == nameof(AppConfig.ClaudeTerminalPreference));
        Assert.Contains(result.Errors, e => e.Field == nameof(AppConfig.ClaudeCliCommand));
        Assert.Contains(result.Errors, e => e.Field == "RepositoryMappings[0].Name");
        Assert.Contains(result.Errors, e => e.Field == "RepositoryMappings[0].LocalPath");
        Assert.Contains(result.Errors, e => e.Field == "RepositoryMappings[2].Name");
        Assert.Contains(result.Errors, e => e.Field == "RepositoryMappings[2].LocalPath");
        Assert.Contains(result.Errors, e => e.Field == "RepositoryMappings[3].LocalPath");
    }

    [Fact]
    public void JsonConfigService_RoundTripsRepositoryMappingsAndHandlesLegacyConfig()
    {
        Directory.CreateDirectory(_tempDir);
        const string legacyJson = """
            {
              "organizationUrl": "https://dev.azure.com/contoso",
              "projects": ["Core"]
            }
            """;
        File.WriteAllText(ConfigPath, legacyJson);

        var service = new JsonConfigService(ConfigPath);
        var legacyLoaded = service.Load();

        Assert.Empty(legacyLoaded.RepositoryMappings);
        Assert.Equal(ClaudeTerminalPreference.Auto, legacyLoaded.ClaudeTerminalPreference);
        Assert.Equal(AppConfig.DefaultClaudeCliCommand, legacyLoaded.ClaudeCliCommand);

        var updated = legacyLoaded with
        {
            ClaudeTerminalPreference = ClaudeTerminalPreference.WindowsTerminal,
            ClaudeCliCommand = "claude",
            RepositoryMappings =
            [
                new RepositoryMapping
                {
                    Name = "addor",
                    LocalPath = @"C:\repos\addor\",
                    Description = "Windows notification tray app"
                }
            ]
        };

        service.Save(updated);
        var reloaded = new JsonConfigService(ConfigPath).Load();

        Assert.Equal(ClaudeTerminalPreference.WindowsTerminal, reloaded.ClaudeTerminalPreference);
        Assert.Equal("claude", reloaded.ClaudeCliCommand);
        var mapping = Assert.Single(reloaded.RepositoryMappings);
        Assert.Equal("addor", mapping.Name);
        Assert.Equal(@"C:\repos\addor", mapping.LocalPath);
        Assert.Equal("Windows notification tray app", mapping.Description);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
