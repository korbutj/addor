using System.Windows;
using System.Windows.Controls;
using Addor.Core.Configuration;
using Addor.Core.Infrastructure;
using Addor.Core.Settings;
using Addor.Core.Themes;
using Addor.Settings;
using Addor.Themes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using WpfCheckBox = System.Windows.Controls.CheckBox;
using WpfComboBox = System.Windows.Controls.ComboBox;

namespace Addor.Tests;

public sealed class SettingsWindowAutoRetargetTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"addor-settings-autoretarget-{Guid.NewGuid():N}");

    [Fact]
    public void SettingsWindow_BindsAutoRetargetControlsAndCascadesEnablementInLightAndDarkThemes()
    {
        RunOnStaThread(() =>
        {
            Directory.CreateDirectory(_tempDir);
            var configService = new JsonConfigService(Path.Combine(_tempDir, "config.json"), NullLogger<JsonConfigService>.Instance);
            configService.Load();

            var viewModel = new SettingsViewModel(configService, new StubStartupRegistrationService(), NullLogger<SettingsViewModel>.Instance);
            viewModel.SelectSection(SettingsSectionId.RepositoriesAndClaudeCode);

            foreach (var theme in new[] { EffectiveTheme.Dark, EffectiveTheme.Light })
            {
                var window = new SettingsWindow(viewModel)
                {
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -10000,
                    Top = -10000
                };
                WpfThemeApplicator.ApplyTheme(window.Resources, theme);
                window.Show();
                try
                {
                    var enabledBox = Assert.IsType<WpfCheckBox>(window.FindName("AutoRetargetEnabledCheckBox"));
                    var optionsPanel = Assert.IsType<StackPanel>(window.FindName("AutoRetargetOptionsPanel"));
                    var p0Box = Assert.IsType<WpfCheckBox>(window.FindName("AutoRetargetP0CheckBox"));
                    var p1Box = Assert.IsType<WpfCheckBox>(window.FindName("AutoRetargetP1CheckBox"));
                    var p2Box = Assert.IsType<WpfCheckBox>(window.FindName("AutoRetargetP2CheckBox"));
                    var p3Box = Assert.IsType<WpfCheckBox>(window.FindName("AutoRetargetP3CheckBox"));
                    var modelCombo = Assert.IsType<WpfComboBox>(window.FindName("AutoRetargetDefaultModelComboBox"));
                    var strategyCombo = Assert.IsType<WpfComboBox>(window.FindName("AutoRetargetModelSelectionModeComboBox"));
                    var permissionCombo = Assert.IsType<WpfComboBox>(window.FindName("AutoRetargetPermissionModeComboBox"));
                    var autoCommitBox = Assert.IsType<WpfCheckBox>(window.FindName("AutoRetargetAutoCommitCheckBox"));
                    var autoPushBox = Assert.IsType<WpfCheckBox>(window.FindName("AutoRetargetAutoPushCheckBox"));
                    var autoRespondBox = Assert.IsType<WpfCheckBox>(window.FindName("AutoRetargetAutoRespondCheckBox"));
                    var summaryText = Assert.IsType<TextBlock>(window.FindName("AutoRetargetAutonomySummaryText"));

                    Assert.False(enabledBox.IsChecked);
                    Assert.False(optionsPanel.IsEnabled);
                    Assert.False(p0Box.IsChecked);
                    Assert.False(p1Box.IsChecked);
                    Assert.True(p2Box.IsChecked);
                    Assert.True(p3Box.IsChecked);
                    Assert.True(modelCombo.IsEditable);
                    Assert.NotNull(strategyCombo.ItemsSource);
                    Assert.NotNull(permissionCombo.ItemsSource);
                    Assert.False(autoPushBox.IsEnabled);

                    viewModel.AutoRetargetEnabled = true;
                    Assert.True(optionsPanel.IsEnabled);
                    Assert.False(autoPushBox.IsEnabled);

                    viewModel.AutoRetargetAutoCommit = true;
                    Assert.True(autoCommitBox.IsChecked);
                    Assert.True(autoPushBox.IsEnabled);

                    viewModel.AutoRetargetAutoPush = true;
                    viewModel.AutoRetargetAutoRespondToPrComment = true;
                    Assert.True(autoPushBox.IsChecked);
                    Assert.True(autoRespondBox.IsChecked);
                    Assert.Contains("High autonomy", summaryText.Text, StringComparison.Ordinal);

                    // Reset for second theme iteration
                    viewModel.AutoRetargetEnabled = false;
                    viewModel.AutoRetargetAutoCommit = false;
                    viewModel.AutoRetargetAutoRespondToPrComment = false;
                }
                finally
                {
                    window.Close();
                }
            }
        });
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static void RunOnStaThread(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (captured is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }

    private sealed class StubStartupRegistrationService : IStartupRegistrationService
    {
        public string? LastError => null;
        public bool IsEnabled() => false;
        public bool SetEnabled(bool enabled) => true;
        public bool Reconcile(bool startWithWindows) => true;
    }
}
