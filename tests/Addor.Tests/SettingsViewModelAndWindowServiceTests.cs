using Addor.Core.Auth;
using Addor.Core.Configuration;
using Addor.Infrastructure;
using Addor.Core.Infrastructure;
using Addor.Settings;
using Addor.Core.Settings;
using Addor.Themes;
using Addor.Core.Themes;
using Addor.Tray;
using Addor.Core.Tray;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Addor.Tests;

public sealed class SettingsViewModelAndWindowServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-settings-tests-{Guid.NewGuid():N}");

    private string ConfigPath => Path.Combine(_tempDir, "config.json");

    [Fact]
    public void Constructor_LoadsAllFieldsFromCurrentConfigAndExposesNotificationModes()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            Projects = ["Platform", "WebApp"],
            PollIntervalSeconds = 90,
            NotificationMode = NotificationMode.NativeToast,
            ThemeMode = ThemeMode.Dark,
            SoundEnabled = false,
            CustomSoundPath = @"C:\Sounds\notify.wav",
            AlertOnNewReviewerAssignment = false,
            AlertOnOwnedPrComments = false,
            StartWithWindows = true
        });
        var startupService = new FakeStartupRegistrationService();

        var viewModel = new SettingsViewModel(configService, startupService, NullLogger<SettingsViewModel>.Instance);

        Assert.Equal("https://dev.azure.com/contoso", viewModel.OrganizationUrl);
        Assert.Equal("Platform, WebApp", viewModel.ProjectsText);
        Assert.Equal("90", viewModel.PollIntervalSecondsText);
        Assert.Equal(NotificationMode.NativeToast, viewModel.NotificationMode);
        Assert.Equal(ThemeMode.Dark, viewModel.ThemeMode);
        Assert.False(viewModel.SoundEnabled);
        Assert.Equal(@"C:\Sounds\notify.wav", viewModel.CustomSoundPath);
        Assert.False(viewModel.AlertOnNewReviewerAssignment);
        Assert.False(viewModel.AlertOnOwnedPrComments);
        Assert.True(viewModel.StartWithWindows);
        Assert.False(viewModel.HasChanges);

        Assert.Null(viewModel.OrganizationUrlError);
        Assert.Null(viewModel.PollIntervalError);
        Assert.Null(viewModel.NotificationModeError);
        Assert.Null(viewModel.ThemeModeError);
        Assert.Null(viewModel.CustomSoundPathError);
        Assert.Null(viewModel.StartupRegistrationWarning);
        Assert.Null(viewModel.GeneralError);
        Assert.False(viewModel.HasValidationErrors);

        Assert.Equal(
            [
                new NotificationModeOption(NotificationMode.Banner, "Banner popup"),
                new NotificationModeOption(NotificationMode.NativeToast, "Windows native toast"),
                new NotificationModeOption(NotificationMode.Silent, "Silent (no popup)")
            ],
            viewModel.NotificationModes);

        Assert.Equal(
            [
                new ThemeModeOption(ThemeMode.System, "System (follow Windows)"),
                new ThemeModeOption(ThemeMode.Light, "Light"),
                new ThemeModeOption(ThemeMode.Dark, "Dark")
            ],
            viewModel.ThemeModes);
    }

    [Fact]
    public void TrySave_WithValidInputs_PersistsConfigRaisesConfigChangedSyncsStartupAndRaisesSaveSucceeded()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Load();
        var startupService = new FakeStartupRegistrationService();
        var viewModel = new SettingsViewModel(configService, startupService, NullLogger<SettingsViewModel>.Instance);

        ConfigChangedEventArgs? configChangedArgs = null;
        configService.ConfigChanged += (_, e) => configChangedArgs = e;

        var saveSucceededCount = 0;
        viewModel.SaveSucceeded += (_, _) => saveSucceededCount++;

        viewModel.OrganizationUrl = "  https://dev.azure.com/fabrikam/  ";
        viewModel.ProjectsText = "Core; API\nCore, WebApp\r\n  ";
        viewModel.PollIntervalSecondsText = " 45 ";
        viewModel.NotificationMode = NotificationMode.Silent;
        viewModel.ThemeMode = ThemeMode.Light;
        viewModel.SoundEnabled = false;
        viewModel.CustomSoundPath = @"  C:\Sounds\custom.wav  ";
        viewModel.AlertOnNewReviewerAssignment = false;
        viewModel.AlertOnOwnedPrComments = false;
        Assert.True(viewModel.HasChanges);
        viewModel.StartWithWindows = true;

        var saved = viewModel.TrySave();

        Assert.True(saved);
        Assert.False(viewModel.HasChanges);
        Assert.False(viewModel.HasValidationErrors);
        Assert.Null(viewModel.StartupRegistrationWarning);
        Assert.Null(viewModel.GeneralError);
        Assert.Equal(1, saveSucceededCount);

        Assert.NotNull(configChangedArgs);
        Assert.Equal(string.Empty, configChangedArgs.OldConfig.OrganizationUrl);
        Assert.Equal("https://dev.azure.com/fabrikam", configChangedArgs.NewConfig.OrganizationUrl);

        Assert.Equal("https://dev.azure.com/fabrikam", configService.Current.OrganizationUrl);
        Assert.Equal(["Core", "API", "WebApp"], configService.Current.Projects);
        Assert.Equal(45, configService.Current.PollIntervalSeconds);
        Assert.Equal(NotificationMode.Silent, configService.Current.NotificationMode);
        Assert.Equal(ThemeMode.Light, configService.Current.ThemeMode);
        Assert.False(configService.Current.SoundEnabled);
        Assert.Equal(@"C:\Sounds\custom.wav", configService.Current.CustomSoundPath);
        Assert.False(configService.Current.AlertOnNewReviewerAssignment);
        Assert.False(configService.Current.AlertOnOwnedPrComments);
        Assert.True(configService.Current.StartWithWindows);

        Assert.Equal([true], startupService.SetEnabledCalls);

        var reloaded = new JsonConfigService(ConfigPath).Load();
        Assert.Equal(configService.Current, reloaded);
    }

    [Theory]
    [InlineData("", "invalid-int")]
    [InlineData("http://dev.azure.com/contoso", "14")]
    [InlineData("not-a-url", "3601")]
    public void TrySave_WithInvalidFields_ShowsInlineErrorsAndBlocksSaveAndStartupSync(
        string invalidOrgUrl,
        string invalidPollInterval)
    {
        var configService = new JsonConfigService(ConfigPath);
        var initial = configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/initial",
            PollIntervalSeconds = 60,
            StartWithWindows = false
        });
        var initialFileContent = File.ReadAllText(ConfigPath);

        var startupService = new FakeStartupRegistrationService();
        var viewModel = new SettingsViewModel(configService, startupService);

        var configChangedCount = 0;
        configService.ConfigChanged += (_, _) => configChangedCount++;
        var saveSucceededCount = 0;
        viewModel.SaveSucceeded += (_, _) => saveSucceededCount++;

        viewModel.OrganizationUrl = invalidOrgUrl;
        viewModel.PollIntervalSecondsText = invalidPollInterval;
        viewModel.CustomSoundPath = "bad\0sound.wav";
        viewModel.StartWithWindows = true;

        var saved = viewModel.TrySave();

        Assert.False(saved);
        Assert.True(viewModel.HasValidationErrors);
        Assert.False(string.IsNullOrWhiteSpace(viewModel.OrganizationUrlError));
        Assert.False(string.IsNullOrWhiteSpace(viewModel.PollIntervalError));
        Assert.False(string.IsNullOrWhiteSpace(viewModel.CustomSoundPathError));

        Assert.Equal(0, configChangedCount);
        Assert.Equal(0, saveSucceededCount);
        Assert.Empty(startupService.SetEnabledCalls);
        Assert.Equal(initial, configService.Current);
        Assert.Equal(initialFileContent, File.ReadAllText(ConfigPath));
    }

    [Fact]
    public void TrySave_AfterFixingValidationErrors_ClearsErrorsAndPersists()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Load();
        var startupService = new FakeStartupRegistrationService();
        var viewModel = new SettingsViewModel(configService, startupService);

        viewModel.OrganizationUrl = "http://insecure.example/org";
        viewModel.PollIntervalSecondsText = "abc";
        viewModel.CustomSoundPath = "bad\0path.wav";

        Assert.False(viewModel.TrySave());
        Assert.True(viewModel.HasValidationErrors);

        viewModel.OrganizationUrl = "https://dev.azure.com/fixed";
        viewModel.PollIntervalSecondsText = "30";
        viewModel.CustomSoundPath = string.Empty;

        var saved = viewModel.TrySave();

        Assert.True(saved);
        Assert.False(viewModel.HasValidationErrors);
        Assert.Null(viewModel.OrganizationUrlError);
        Assert.Null(viewModel.PollIntervalError);
        Assert.Null(viewModel.CustomSoundPathError);
        Assert.Null(viewModel.GeneralError);
        Assert.Equal("https://dev.azure.com/fixed", configService.Current.OrganizationUrl);
        Assert.Equal(30, configService.Current.PollIntervalSeconds);
        Assert.Null(configService.Current.CustomSoundPath);
    }

    [Fact]
    public void TrySave_WhenStartupRegistrationFails_SetsWarningAndStillPersistsConfig()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Load();
        var startupService = new FakeStartupRegistrationService
        {
            NextSetEnabledResult = false,
            NextLastError = "Registry access denied."
        };
        var viewModel = new SettingsViewModel(configService, startupService);

        var saveSucceededCount = 0;
        viewModel.SaveSucceeded += (_, _) => saveSucceededCount++;

        viewModel.OrganizationUrl = "https://dev.azure.com/contoso";
        viewModel.StartWithWindows = true;

        var saved = viewModel.TrySave();

        Assert.True(saved);
        Assert.Equal(1, saveSucceededCount);
        Assert.Equal("Registry access denied.", viewModel.StartupRegistrationWarning);
        Assert.Equal("https://dev.azure.com/contoso", configService.Current.OrganizationUrl);
        Assert.True(configService.Current.StartWithWindows);
    }

    [Fact]
    public void Cancel_RaisesCancelRequestedWithoutModifyingPersistedConfigOrStartupRegistration()
    {
        var configService = new JsonConfigService(ConfigPath);
        var initial = configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/original",
            Projects = ["Alpha"],
            PollIntervalSeconds = 120,
            StartWithWindows = false
        });
        var initialJson = File.ReadAllText(ConfigPath);
        var startupService = new FakeStartupRegistrationService();
        var viewModel = new SettingsViewModel(configService, startupService);

        var cancelCount = 0;
        viewModel.CancelRequested += (_, _) => cancelCount++;

        var configChangedCount = 0;
        configService.ConfigChanged += (_, _) => configChangedCount++;

        viewModel.OrganizationUrl = "https://dev.azure.com/modified";
        viewModel.ProjectsText = "Beta, Gamma";
        viewModel.PollIntervalSecondsText = "30";
        viewModel.StartWithWindows = true;

        viewModel.Cancel();

        Assert.Equal(1, cancelCount);
        Assert.Equal(0, configChangedCount);
        Assert.Empty(startupService.SetEnabledCalls);
        Assert.Equal(initial, configService.Current);
        Assert.Equal(initialJson, File.ReadAllText(ConfigPath));
    }

    [Fact]
    public void SettingsWindowService_ShowOrActivate_ReusesSingleWindowAndAllowsReopenAfterClose()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Load();
        var startupService = new FakeStartupRegistrationService();
        var dispatcher = new SyncUiThreadDispatcher();
        var createdHandles = new List<FakeSettingsWindowHandle>();

        var service = new SettingsWindowService(
            configService,
            startupService,
            dispatcher,
            NullLogger<SettingsWindowService>.Instance,
            NullLoggerFactory.Instance,
            vm =>
            {
                var handle = new FakeSettingsWindowHandle(vm);
                createdHandles.Add(handle);
                return handle;
            });

        Assert.False(service.IsOpen);

        service.ShowOrActivate();

        Assert.True(service.IsOpen);
        Assert.Single(createdHandles);
        Assert.Equal(1, createdHandles[0].ShowCount);
        Assert.Equal(0, createdHandles[0].FocusCount);

        service.ShowOrActivate();

        Assert.True(service.IsOpen);
        Assert.Single(createdHandles);
        Assert.Equal(1, createdHandles[0].ShowCount);
        Assert.Equal(1, createdHandles[0].FocusCount);

        createdHandles[0].SimulateClosed();

        Assert.False(service.IsOpen);

        service.ShowOrActivate();

        Assert.True(service.IsOpen);
        Assert.Equal(2, createdHandles.Count);
        Assert.Equal(1, createdHandles[1].ShowCount);
    }

    [Fact]
    public void SettingsWindowService_OpenIfFirstRun_OpensOnlyWhenOrganizationUrlIsEmpty()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Load();
        var startupService = new FakeStartupRegistrationService();
        var dispatcher = new SyncUiThreadDispatcher();
        var createdHandles = new List<FakeSettingsWindowHandle>();

        var service = new SettingsWindowService(
            configService,
            startupService,
            dispatcher,
            NullLogger<SettingsWindowService>.Instance,
            NullLoggerFactory.Instance,
            vm =>
            {
                var handle = new FakeSettingsWindowHandle(vm);
                createdHandles.Add(handle);
                return handle;
            });

        var openedOnEmpty = service.OpenIfFirstRun();

        Assert.True(openedOnEmpty);
        Assert.True(service.IsOpen);
        Assert.Single(createdHandles);

        createdHandles[0].SimulateClosed();
        configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/configured"
        });

        var openedWhenConfigured = service.OpenIfFirstRun();

        Assert.False(openedWhenConfigured);
        Assert.False(service.IsOpen);
        Assert.Single(createdHandles);
    }

    [Fact]
    public void SettingsWindowService_ShowOrActivate_ReloadsConfigFromDisk()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Load();

        File.WriteAllText(
            ConfigPath,
            """
            {
              "organizationUrl": "https://dev.azure.com/reloaded-org",
              "projects": ["Alpha", "Beta"],
              "pollIntervalSeconds": 120,
              "notificationMode": "NativeToast",
              "soundEnabled": false,
              "alertOnNewReviewerAssignment": false,
              "startWithWindows": true
            }
            """);

        var startupService = new FakeStartupRegistrationService();
        var dispatcher = new SyncUiThreadDispatcher();
        SettingsViewModel? capturedViewModel = null;

        var service = new SettingsWindowService(
            configService,
            startupService,
            dispatcher,
            NullLogger<SettingsWindowService>.Instance,
            NullLoggerFactory.Instance,
            vm =>
            {
                capturedViewModel = vm;
                return new FakeSettingsWindowHandle(vm);
            });

        service.ShowOrActivate();

        Assert.NotNull(capturedViewModel);
        Assert.Equal("https://dev.azure.com/reloaded-org", capturedViewModel!.OrganizationUrl);
        Assert.Equal("Alpha, Beta", capturedViewModel.ProjectsText);
        Assert.Equal("120", capturedViewModel.PollIntervalSecondsText);
        Assert.Equal(NotificationMode.NativeToast, capturedViewModel.NotificationMode);
        Assert.False(capturedViewModel.SoundEnabled);
        Assert.False(capturedViewModel.AlertOnNewReviewerAssignment);
        Assert.True(capturedViewModel.StartWithWindows);
    }

    [Fact]
    public async Task SettingsViewModel_LoadsAndSavesAzureTenantAndPopulatesDropdown()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            AzureTenant = "tenant-2"
        });

        var tenantService = new FakeAzureTenantService(
            new AzureTenantLookupResult(
                Succeeded: true,
                Tenants:
                [
                    new AzureTenantOption("tenant-1", "Personal", "personal.onmicrosoft.com"),
                    new AzureTenantOption("tenant-2", "Work", "work.onmicrosoft.com")
                ]));

        var viewModel = new SettingsViewModel(
            configService,
            new FakeStartupRegistrationService(),
            tenantService: tenantService);

        Assert.Equal("tenant-2", viewModel.AzureTenant);

        await viewModel.LoadTenantsAsync();

        Assert.True(viewModel.HasAvailableTenants);
        Assert.Equal(2, viewModel.AvailableTenants.Count);
        Assert.Equal("tenant-2", viewModel.SelectedTenantOption?.TenantId);

        viewModel.SelectedTenantOption = viewModel.AvailableTenants[0];
        Assert.Equal("tenant-1", viewModel.AzureTenant);
        Assert.True(viewModel.TrySave());
        Assert.Equal("tenant-1", configService.Current.AzureTenant);
    }

    [Fact]
    public void HasChanges_TracksDirtyStateAcrossThemeAndOtherFieldEditsRevertsLoadAndSave()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            ThemeMode = ThemeMode.System
        });

        var viewModel = new SettingsViewModel(configService, new FakeStartupRegistrationService());
        var changedProperties = new List<string?>();
        viewModel.PropertyChanged += (_, e) => changedProperties.Add(e.PropertyName);

        Assert.False(viewModel.HasChanges);

        viewModel.ThemeMode = ThemeMode.Dark;
        Assert.True(viewModel.HasChanges);
        Assert.Contains(nameof(SettingsViewModel.ThemeMode), changedProperties);
        Assert.Contains(nameof(SettingsViewModel.HasChanges), changedProperties);

        changedProperties.Clear();
        viewModel.ThemeMode = ThemeMode.System;
        Assert.False(viewModel.HasChanges);
        Assert.Contains(nameof(SettingsViewModel.HasChanges), changedProperties);

        viewModel.ThemeMode = ThemeMode.Light;
        viewModel.PollIntervalSecondsText = "120";
        Assert.True(viewModel.HasChanges);

        changedProperties.Clear();
        viewModel.LoadFromCurrentConfig();
        Assert.False(viewModel.HasChanges);
        Assert.Equal(ThemeMode.System, viewModel.ThemeMode);
        Assert.Contains(nameof(SettingsViewModel.HasChanges), changedProperties);

        viewModel.ThemeMode = ThemeMode.Dark;
        Assert.True(viewModel.HasChanges);

        changedProperties.Clear();
        Assert.True(viewModel.TrySave());
        Assert.False(viewModel.HasChanges);
        Assert.Contains(nameof(SettingsViewModel.HasChanges), changedProperties);
    }

    [Fact]
    public void TrySave_WithInvalidThemeMode_PopulatesThemeModeErrorAndBlocksSave()
    {
        var configService = new JsonConfigService(ConfigPath);
        var initial = configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            ThemeMode = ThemeMode.Light
        });
        var initialJson = File.ReadAllText(ConfigPath);
        var startupService = new FakeStartupRegistrationService();
        var viewModel = new SettingsViewModel(configService, startupService);

        viewModel.ThemeMode = (ThemeMode)99;

        var saved = viewModel.TrySave();

        Assert.False(saved);
        Assert.True(viewModel.HasValidationErrors);
        Assert.False(string.IsNullOrWhiteSpace(viewModel.ThemeModeError));
        Assert.True(viewModel.HasChanges);
        Assert.Empty(startupService.SetEnabledCalls);
        Assert.Equal(initial, configService.Current);
        Assert.Equal(initialJson, File.ReadAllText(ConfigPath));

        viewModel.ThemeMode = ThemeMode.Dark;
        Assert.True(viewModel.TrySave());
        Assert.False(viewModel.HasValidationErrors);
        Assert.Null(viewModel.ThemeModeError);
        Assert.False(viewModel.HasChanges);
        Assert.Equal(ThemeMode.Dark, configService.Current.ThemeMode);
    }

    [Fact]
    public void TrySave_WithValidThemeMode_PersistsRoundTripsAndTriggersLiveThemeServiceThemeChanged()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            ThemeMode = ThemeMode.System
        });

        var systemThemeProvider = new FakeSystemThemeProvider(EffectiveTheme.Light);
        using var themeService = new ThemeService(configService, systemThemeProvider, NullLogger<ThemeService>.Instance);

        var themeChanges = new List<ThemeChangedEventArgs>();
        themeService.ThemeChanged += (_, e) => themeChanges.Add(e);

        var viewModel = new SettingsViewModel(configService, new FakeStartupRegistrationService());
        viewModel.ThemeMode = ThemeMode.Dark;

        Assert.True(viewModel.TrySave());

        Assert.Equal(ThemeMode.Dark, configService.Current.ThemeMode);
        Assert.Equal(ThemeMode.Dark, new JsonConfigService(ConfigPath).Load().ThemeMode);
        Assert.Equal(EffectiveTheme.Dark, themeService.CurrentTheme);
        var darkChange = Assert.Single(themeChanges);
        Assert.Equal(EffectiveTheme.Light, darkChange.PreviousTheme);
        Assert.Equal(EffectiveTheme.Dark, darkChange.CurrentTheme);
        Assert.Equal(ThemeMode.Dark, darkChange.ConfiguredMode);

        viewModel.ThemeMode = ThemeMode.Light;
        Assert.True(viewModel.TrySave());

        Assert.Equal(ThemeMode.Light, new JsonConfigService(ConfigPath).Load().ThemeMode);
        Assert.Equal(EffectiveTheme.Light, themeService.CurrentTheme);
        Assert.Equal(2, themeChanges.Count);
        Assert.Equal(EffectiveTheme.Dark, themeChanges[1].PreviousTheme);
        Assert.Equal(EffectiveTheme.Light, themeChanges[1].CurrentTheme);
        Assert.Equal(ThemeMode.Light, themeChanges[1].ConfiguredMode);
    }

    [Fact]
    public void AlertOnOwnedPrComments_TracksHasChangesAndPersistsOnTrySave()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            AlertOnOwnedPrComments = true
        });

        var viewModel = new SettingsViewModel(configService, new FakeStartupRegistrationService());
        Assert.True(viewModel.AlertOnOwnedPrComments);
        Assert.False(viewModel.HasChanges);

        viewModel.AlertOnOwnedPrComments = false;
        Assert.True(viewModel.HasChanges);

        viewModel.AlertOnOwnedPrComments = true;
        Assert.False(viewModel.HasChanges);

        viewModel.AlertOnOwnedPrComments = false;
        Assert.True(viewModel.HasChanges);

        Assert.True(viewModel.TrySave());
        Assert.False(viewModel.HasChanges);
        Assert.False(configService.Current.AlertOnOwnedPrComments);
        Assert.False(new JsonConfigService(ConfigPath).Load().AlertOnOwnedPrComments);

        viewModel.AlertOnOwnedPrComments = true;
        Assert.True(viewModel.HasChanges);
        Assert.True(viewModel.TrySave());
        Assert.False(viewModel.HasChanges);
        Assert.True(configService.Current.AlertOnOwnedPrComments);
        Assert.True(new JsonConfigService(ConfigPath).Load().AlertOnOwnedPrComments);
    }

    [Fact]
    public void Sections_InitializesAllCategoriesWithAzureDevOpsSelectedAndZeroErrors()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Load();
        var viewModel = new SettingsViewModel(configService, new FakeStartupRegistrationService());

        Assert.Equal(
            [
                SettingsSectionId.AzureDevOps,
                SettingsSectionId.NotificationsAndAlerts,
                SettingsSectionId.AppearanceAndStartup,
                SettingsSectionId.LocalAiTriage,
                SettingsSectionId.RepositoriesAndClaudeCode
            ],
            viewModel.Sections.Select(section => section.Id).ToArray());

        Assert.Equal(SettingsSectionId.AzureDevOps, viewModel.SelectedSectionId);
        Assert.Same(viewModel.GetSection(SettingsSectionId.AzureDevOps), viewModel.SelectedSection);
        Assert.True(viewModel.IsAzureDevOpsSectionSelected);
        Assert.False(viewModel.IsNotificationsAndAlertsSectionSelected);
        Assert.False(viewModel.IsAppearanceAndStartupSectionSelected);
        Assert.False(viewModel.IsLocalAiTriageSectionSelected);
        Assert.False(viewModel.IsRepositoriesAndClaudeCodeSectionSelected);

        foreach (var section in viewModel.Sections)
        {
            Assert.Equal(section.Id == SettingsSectionId.AzureDevOps, section.IsSelected);
            Assert.Equal(0, section.ErrorCount);
            Assert.False(section.HasErrors);
        }

        Assert.False(viewModel.HasOffScreenValidationErrors);
        Assert.Null(viewModel.OffScreenValidationErrorSummary);
    }

    [Fact]
    public void SelectSection_SwitchesActiveSectionUpdatesFlagsAndDoesNotMarkDirty()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Load();
        var viewModel = new SettingsViewModel(configService, new FakeStartupRegistrationService());

        var changedProperties = new List<string?>();
        viewModel.PropertyChanged += (_, e) => changedProperties.Add(e.PropertyName);

        var sectionSelectionChanges = new Dictionary<SettingsSectionId, List<bool>>();
        foreach (var section in viewModel.Sections)
        {
            var recorded = new List<bool>();
            sectionSelectionChanges[section.Id] = recorded;
            section.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SettingsSectionItem.IsSelected))
                {
                    recorded.Add(section.IsSelected);
                }
            };
        }

        viewModel.SelectSection(SettingsSectionId.NotificationsAndAlerts);

        Assert.Equal(SettingsSectionId.NotificationsAndAlerts, viewModel.SelectedSectionId);
        Assert.False(viewModel.IsAzureDevOpsSectionSelected);
        Assert.True(viewModel.IsNotificationsAndAlertsSectionSelected);
        Assert.False(viewModel.IsAppearanceAndStartupSectionSelected);
        Assert.False(viewModel.IsLocalAiTriageSectionSelected);
        Assert.False(viewModel.HasChanges);
        Assert.Contains(nameof(SettingsViewModel.SelectedSection), changedProperties);
        Assert.Contains(nameof(SettingsViewModel.SelectedSectionId), changedProperties);
        Assert.Contains(nameof(SettingsViewModel.IsAzureDevOpsSectionSelected), changedProperties);
        Assert.Contains(nameof(SettingsViewModel.IsNotificationsAndAlertsSectionSelected), changedProperties);
        Assert.Equal([false], sectionSelectionChanges[SettingsSectionId.AzureDevOps]);
        Assert.Equal([true], sectionSelectionChanges[SettingsSectionId.NotificationsAndAlerts]);

        changedProperties.Clear();
        viewModel.SelectedSectionId = SettingsSectionId.AppearanceAndStartup;

        Assert.Equal(SettingsSectionId.AppearanceAndStartup, viewModel.SelectedSectionId);
        Assert.True(viewModel.IsAppearanceAndStartupSectionSelected);
        Assert.False(viewModel.IsNotificationsAndAlertsSectionSelected);
        Assert.False(viewModel.HasChanges);
        Assert.Equal([true, false], sectionSelectionChanges[SettingsSectionId.NotificationsAndAlerts]);
        Assert.Equal([true], sectionSelectionChanges[SettingsSectionId.AppearanceAndStartup]);

        changedProperties.Clear();
        var triageSection = viewModel.GetSection(SettingsSectionId.LocalAiTriage);
        viewModel.SelectedSection = triageSection;

        Assert.Same(triageSection, viewModel.SelectedSection);
        Assert.Equal(SettingsSectionId.LocalAiTriage, viewModel.SelectedSectionId);
        Assert.True(viewModel.IsLocalAiTriageSectionSelected);
        Assert.False(viewModel.IsAppearanceAndStartupSectionSelected);
        Assert.False(viewModel.HasChanges);
        Assert.True(triageSection.IsSelected);
        Assert.False(viewModel.GetSection(SettingsSectionId.AppearanceAndStartup).IsSelected);
        Assert.Contains(nameof(SettingsViewModel.IsLocalAiTriageSectionSelected), changedProperties);
    }

    [Fact]
    public void HasChanges_PreservesDirtyStateAcrossCategorySwitchesAndSavesAllCategories()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/initial",
            PollIntervalSeconds = 60,
            NotificationMode = NotificationMode.Banner,
            AlertOnOwnedPrComments = true,
            ThemeMode = ThemeMode.System,
            StartWithWindows = false,
            TriageEnabled = false,
            TriageTimeoutSeconds = 8
        });

        var startupService = new FakeStartupRegistrationService();
        var viewModel = new SettingsViewModel(configService, startupService);

        viewModel.OrganizationUrl = "https://dev.azure.com/updated";
        viewModel.PollIntervalSecondsText = "90";
        Assert.True(viewModel.HasChanges);

        viewModel.SelectSection(SettingsSectionId.NotificationsAndAlerts);
        Assert.True(viewModel.HasChanges);
        viewModel.NotificationMode = NotificationMode.NativeToast;
        viewModel.AlertOnOwnedPrComments = false;
        Assert.True(viewModel.HasChanges);

        viewModel.SelectSection(SettingsSectionId.AppearanceAndStartup);
        Assert.True(viewModel.HasChanges);
        viewModel.ThemeMode = ThemeMode.Dark;
        viewModel.StartWithWindows = true;
        Assert.True(viewModel.HasChanges);

        viewModel.SelectSection(SettingsSectionId.LocalAiTriage);
        Assert.True(viewModel.HasChanges);
        viewModel.TriageEnabled = true;
        viewModel.TriageTimeoutSecondsText = "12";
        Assert.True(viewModel.HasChanges);

        var saved = viewModel.TrySave();

        Assert.True(saved);
        Assert.False(viewModel.HasChanges);
        Assert.Equal("https://dev.azure.com/updated", configService.Current.OrganizationUrl);
        Assert.Equal(90, configService.Current.PollIntervalSeconds);
        Assert.Equal(NotificationMode.NativeToast, configService.Current.NotificationMode);
        Assert.False(configService.Current.AlertOnOwnedPrComments);
        Assert.Equal(ThemeMode.Dark, configService.Current.ThemeMode);
        Assert.True(configService.Current.StartWithWindows);
        Assert.True(configService.Current.TriageEnabled);
        Assert.Equal(12, configService.Current.TriageTimeoutSeconds);
        Assert.Equal([true], startupService.SetEnabledCalls);
    }

    [Fact]
    public void TrySave_WithErrorsInNonActiveCategories_SurfacesPerSectionCountsAndOffScreenSummary()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            PollIntervalSeconds = 60,
            TriageTimeoutSeconds = 8
        });

        var viewModel = new SettingsViewModel(configService, new FakeStartupRegistrationService());

        viewModel.OrganizationUrl = "http://insecure";
        viewModel.PollIntervalSecondsText = "5";

        viewModel.SelectSection(SettingsSectionId.LocalAiTriage);
        viewModel.TriageTimeoutSecondsText = "999";

        viewModel.SelectSection(SettingsSectionId.AppearanceAndStartup);

        var saved = viewModel.TrySave();

        Assert.False(saved);
        Assert.Equal(SettingsSectionId.AppearanceAndStartup, viewModel.SelectedSectionId);
        Assert.True(viewModel.HasValidationErrors);

        var azureSection = viewModel.GetSection(SettingsSectionId.AzureDevOps);
        var notificationsSection = viewModel.GetSection(SettingsSectionId.NotificationsAndAlerts);
        var appearanceSection = viewModel.GetSection(SettingsSectionId.AppearanceAndStartup);
        var triageSection = viewModel.GetSection(SettingsSectionId.LocalAiTriage);

        Assert.True(azureSection.HasErrors);
        Assert.Equal(2, azureSection.ErrorCount);
        Assert.True(triageSection.HasErrors);
        Assert.Equal(1, triageSection.ErrorCount);
        Assert.False(notificationsSection.HasErrors);
        Assert.Equal(0, notificationsSection.ErrorCount);
        Assert.False(appearanceSection.HasErrors);
        Assert.Equal(0, appearanceSection.ErrorCount);

        Assert.True(viewModel.HasOffScreenValidationErrors);
        Assert.NotNull(viewModel.OffScreenValidationErrorSummary);
        Assert.Contains("Azure DevOps", viewModel.OffScreenValidationErrorSummary);
        Assert.Contains("Local AI Triage", viewModel.OffScreenValidationErrorSummary);

        viewModel.SelectSection(SettingsSectionId.AzureDevOps);
        Assert.True(viewModel.HasOffScreenValidationErrors);
        Assert.NotNull(viewModel.OffScreenValidationErrorSummary);
        Assert.Contains("Local AI Triage", viewModel.OffScreenValidationErrorSummary);
        Assert.DoesNotContain("Azure DevOps", viewModel.OffScreenValidationErrorSummary);

        viewModel.OrganizationUrl = "https://dev.azure.com/contoso";
        viewModel.PollIntervalSecondsText = "60";
        viewModel.SelectSection(SettingsSectionId.LocalAiTriage);
        viewModel.TriageTimeoutSecondsText = "10";

        Assert.True(viewModel.TrySave());
        Assert.False(viewModel.HasValidationErrors);
        Assert.All(viewModel.Sections, section =>
        {
            Assert.Equal(0, section.ErrorCount);
            Assert.False(section.HasErrors);
        });
        Assert.False(viewModel.HasOffScreenValidationErrors);
        Assert.Null(viewModel.OffScreenValidationErrorSummary);
    }

    [Fact]
    public void Validate_MapsErrorsForNotificationsAndAppearanceCategoriesAndClearsOnReload()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso",
            ThemeMode = ThemeMode.System
        });

        var viewModel = new SettingsViewModel(configService, new FakeStartupRegistrationService());

        viewModel.CustomSoundPath = "bad\0sound.wav";
        viewModel.ThemeMode = (ThemeMode)99;

        Assert.Equal(SettingsSectionId.AzureDevOps, viewModel.SelectedSectionId);
        Assert.False(viewModel.Validate());
        Assert.True(viewModel.HasValidationErrors);

        Assert.Equal(0, viewModel.GetSection(SettingsSectionId.AzureDevOps).ErrorCount);
        Assert.Equal(1, viewModel.GetSection(SettingsSectionId.NotificationsAndAlerts).ErrorCount);
        Assert.True(viewModel.GetSection(SettingsSectionId.NotificationsAndAlerts).HasErrors);
        Assert.Equal(1, viewModel.GetSection(SettingsSectionId.AppearanceAndStartup).ErrorCount);
        Assert.True(viewModel.GetSection(SettingsSectionId.AppearanceAndStartup).HasErrors);
        Assert.Equal(0, viewModel.GetSection(SettingsSectionId.LocalAiTriage).ErrorCount);
        Assert.True(viewModel.HasOffScreenValidationErrors);
        Assert.NotNull(viewModel.OffScreenValidationErrorSummary);
        Assert.Contains("Notifications & Alerts", viewModel.OffScreenValidationErrorSummary);
        Assert.Contains("Appearance & Startup", viewModel.OffScreenValidationErrorSummary);

        viewModel.LoadFromCurrentConfig();

        Assert.False(viewModel.HasValidationErrors);
        Assert.All(viewModel.Sections, section =>
        {
            Assert.Equal(0, section.ErrorCount);
            Assert.False(section.HasErrors);
        });
        Assert.False(viewModel.HasOffScreenValidationErrors);
        Assert.Null(viewModel.OffScreenValidationErrorSummary);
    }

    [Fact]
    public void SettingsWindowXaml_WiresSideMenuNavigationCategoryPanelsAndErrorBadges()
    {
        var repoRoot = FindRepositoryRoot();
        var xamlPath = Path.Combine(repoRoot, "src", "Addor", "Settings", "SettingsWindow.xaml");
        var xaml = File.ReadAllText(xamlPath);

        Assert.Contains("NavigationListBox", xaml);
        Assert.Contains("SelectedSection", xaml);
        Assert.Contains("AzureDevOpsSectionPanel", xaml);
        Assert.Contains("NotificationsAndAlertsSectionPanel", xaml);
        Assert.Contains("AppearanceAndStartupSectionPanel", xaml);
        Assert.Contains("LocalAiTriageSectionPanel", xaml);
        Assert.Contains("RepositoriesAndClaudeCodeSectionPanel", xaml);
        Assert.Contains("HasErrors", xaml);
        Assert.Contains("ErrorCount", xaml);
        Assert.Contains("OffScreenValidationErrorSummary", xaml);
    }

    [Fact]
    public void RepositoriesAndClaudeCodeSection_SelectAddEditRemoveAndSave_PersistsChanges()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso"
        });

        var viewModel = new SettingsViewModel(configService, new FakeStartupRegistrationService());
        var raisedProperties = new List<string>();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                raisedProperties.Add(e.PropertyName);
            }
        };

        viewModel.SelectSection(SettingsSectionId.RepositoriesAndClaudeCode);
        Assert.True(viewModel.IsRepositoriesAndClaudeCodeSectionSelected);
        Assert.Contains(nameof(SettingsViewModel.IsRepositoriesAndClaudeCodeSectionSelected), raisedProperties);

        var row1 = viewModel.AddRepositoryMapping("addor", @"C:\repos\addor", "WPF tray app");
        var row2 = viewModel.AddRepositoryMapping("temp", @"C:\repos\temp", "Remove me");
        Assert.True(viewModel.HasChanges);

        viewModel.RemoveRepositoryMapping(row2);
        row1.Description = "Updated description";
        viewModel.ClaudeTerminalPreference = ClaudeTerminalPreference.WindowsTerminal;
        viewModel.ClaudeCliCommand = "claude-dev";

        Assert.True(viewModel.TrySave());
        Assert.False(viewModel.HasChanges);

        var saved = configService.Current;
        Assert.Equal(ClaudeTerminalPreference.WindowsTerminal, saved.ClaudeTerminalPreference);
        Assert.Equal("claude-dev", saved.ClaudeCliCommand);
        var savedMapping = Assert.Single(saved.RepositoryMappings);
        Assert.Equal("addor", savedMapping.Name);
        Assert.Equal(@"C:\repos\addor", savedMapping.LocalPath);
        Assert.Equal("Updated description", savedMapping.Description);
    }

    [Fact]
    public void RepositoriesAndClaudeCodeSection_ValidationErrorsRouteToRowsAndSectionBadge()
    {
        var configService = new JsonConfigService(ConfigPath);
        configService.Save(new AppConfig
        {
            OrganizationUrl = "https://dev.azure.com/contoso"
        });

        var viewModel = new SettingsViewModel(configService, new FakeStartupRegistrationService());
        var badRow = viewModel.AddRepositoryMapping("", "relative/path", "Bad");
        var dup1 = viewModel.AddRepositoryMapping("Addor", @"C:\repos\addor", "First");
        var dup2 = viewModel.AddRepositoryMapping("addor", @"C:\repos\addor2", "Dup");
        viewModel.ClaudeCliCommand = "claude\nbad";

        Assert.False(viewModel.TrySave());
        Assert.True(viewModel.HasValidationErrors);
        Assert.False(string.IsNullOrEmpty(badRow.NameError));
        Assert.False(string.IsNullOrEmpty(badRow.LocalPathError));
        Assert.True(badRow.HasErrors);
        Assert.Null(dup1.NameError);
        Assert.False(string.IsNullOrEmpty(dup2.NameError));
        Assert.False(string.IsNullOrEmpty(viewModel.ClaudeCliCommandError));

        var section = viewModel.GetSection(SettingsSectionId.RepositoriesAndClaudeCode);
        Assert.Equal(4, section.ErrorCount);
        Assert.True(section.HasErrors);
        Assert.True(viewModel.HasOffScreenValidationErrors);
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

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class FakeStartupRegistrationService : IStartupRegistrationService
    {
        public List<bool> SetEnabledCalls { get; } = [];

        public bool NextSetEnabledResult { get; set; } = true;

        public string? NextLastError { get; set; }

        public string? LastError { get; private set; }

        public bool IsEnabled() => SetEnabledCalls.Count > 0 && SetEnabledCalls[^1];

        public bool SetEnabled(bool enabled)
        {
            SetEnabledCalls.Add(enabled);
            LastError = NextSetEnabledResult ? null : NextLastError;
            return NextSetEnabledResult;
        }

        public bool Reconcile(bool startWithWindows) => SetEnabled(startWithWindows);
    }

    private sealed class FakeSettingsWindowHandle(SettingsViewModel viewModel) : ISettingsWindowHandle
    {
        public SettingsViewModel ViewModel { get; } = viewModel;

        public int ShowCount { get; private set; }

        public int FocusCount { get; private set; }

        public int CloseCount { get; private set; }

        public event EventHandler? Closed;

        public void Show() => ShowCount++;

        public void FocusAndActivate() => FocusCount++;

        public void Close()
        {
            CloseCount++;
            SimulateClosed();
        }

        public void SimulateClosed() => Closed?.Invoke(this, EventArgs.Empty);
    }

    private sealed class SyncUiThreadDispatcher : IUiThreadDispatcher
    {
        public bool CheckAccess() => true;

        public void Invoke(Action action) => action();

        public void BeginInvoke(Action action) => action();
    }

    private sealed class FakeAzureTenantService(AzureTenantLookupResult result) : IAzureTenantService
    {
        public Task<AzureTenantLookupResult> ListTenantsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(result);
    }

    private sealed class FakeSystemThemeProvider(EffectiveTheme initialTheme) : ISystemThemeProvider
    {
        public EffectiveTheme CurrentSystemTheme { get; set; } = initialTheme;

        event EventHandler? ISystemThemeProvider.SystemThemeChanged
        {
            add { }
            remove { }
        }

        public EffectiveTheme GetSystemTheme() => CurrentSystemTheme;
    }
}
