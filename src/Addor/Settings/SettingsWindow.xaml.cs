using Addor.Core.Settings;
using System.IO;
using Addor.Themes;
using Addor.Core.Themes;
using System.ComponentModel;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using OpenFolderDialog = Microsoft.Win32.OpenFolderDialog;
using RoutedEventArgs = System.Windows.RoutedEventArgs;
using Visibility = System.Windows.Visibility;
using Window = System.Windows.Window;

namespace Addor.Settings;

/// <summary>
/// DPI-aware WPF settings dialog wired to <see cref="SettingsViewModel"/>.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _viewModel;
    private readonly IThemeService? _themeService;
    private bool _isClosed;
    private bool _isSyncingTriageApiKey;

    public SettingsWindow(SettingsViewModel viewModel, IThemeService? themeService = null)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _themeService = themeService;

        InitializeComponent();

        DataContext = _viewModel;
        SyncTriageApiKeyToPasswordBox();
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.SaveSucceeded += OnSaveSucceeded;
        _viewModel.CancelRequested += OnCancelRequested;
        SourceInitialized += OnSourceInitialized;
        if (_themeService is not null)
        {
            _themeService.ThemeChanged += OnThemeChanged;
        }

        Closed += OnWindowClosed;
    }

    private void OnNavigationSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        ContentScrollViewer?.ScrollToTop();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        _viewModel.TrySave();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        _viewModel.Cancel();
    }

    internal const string SoundFileDialogFilter =
        "Audio Files (*.wav;*.mp3)|*.wav;*.mp3|WAV Audio Files (*.wav)|*.wav|MP3 Audio Files (*.mp3)|*.mp3|All Files (*.*)|*.*";

    private void OnBrowseSoundClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Select Notification Sound",
            Filter = SoundFileDialogFilter,
            CheckFileExists = true
        };

        if (!string.IsNullOrWhiteSpace(_viewModel.CustomSoundPath))
        {
            try
            {
                var directory = Path.GetDirectoryName(_viewModel.CustomSoundPath);
                if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
                {
                    dialog.InitialDirectory = directory;
                }

                var fileName = Path.GetFileName(_viewModel.CustomSoundPath);
                if (!string.IsNullOrEmpty(fileName))
                {
                    dialog.FileName = fileName;
                }
            }
            catch (ArgumentException)
            {
                // Ignore invalid path characters when seeding the file dialog.
            }
        }

        if (dialog.ShowDialog(this) == true)
        {
            _viewModel.CustomSoundPath = dialog.FileName;
        }
    }

    private void OnClearSoundClick(object sender, RoutedEventArgs e)
    {
        _viewModel.CustomSoundPath = string.Empty;
    }

    private async void OnLoadTenantsClick(object sender, RoutedEventArgs e)
    {
        await _viewModel.LoadTenantsAsync();
    }

    private void OnClearTenantClick(object sender, RoutedEventArgs e)
    {
        _viewModel.SelectedTenantOption = null;
        _viewModel.AzureTenant = string.Empty;
    }

    private async void OnTestTriageConnectionClick(object sender, RoutedEventArgs e)
    {
        await _viewModel.TestTriageConnectionAsync();
    }

    private async void OnRetriageAllItemsClick(object sender, RoutedEventArgs e)
    {
        await _viewModel.RetriageAllItemsAsync();
    }

    private void OnTriageApiKeyPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_isSyncingTriageApiKey)
        {
            return;
        }

        _isSyncingTriageApiKey = true;
        try
        {
            _viewModel.TriageApiKey = TriageApiKeyPasswordBox.Password;
        }
        finally
        {
            _isSyncingTriageApiKey = false;
        }
    }

    private void OnShowTriageApiKeyChanged(object sender, RoutedEventArgs e)
    {
        var showPlainText = ShowTriageApiKeyCheckBox.IsChecked == true;
        if (showPlainText)
        {
            TriageApiKeyPasswordBox.Visibility = Visibility.Collapsed;
            TriageApiKeyTextBox.Visibility = Visibility.Visible;
        }
        else
        {
            SyncTriageApiKeyToPasswordBox();
            TriageApiKeyTextBox.Visibility = Visibility.Collapsed;
            TriageApiKeyPasswordBox.Visibility = Visibility.Visible;
        }
    }

    private void OnBrowseTriageCliOutputDirectoryClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select Triage Markdown Output Folder"
        };

        if (!string.IsNullOrWhiteSpace(_viewModel.TriageCliOutputDirectory) &&
            Directory.Exists(_viewModel.TriageCliOutputDirectory))
        {
            dialog.InitialDirectory = _viewModel.TriageCliOutputDirectory;
        }

        if (dialog.ShowDialog(this) == true)
        {
            _viewModel.TriageCliOutputDirectory = dialog.FolderName;
        }
    }

    private void OnBrowseTriageCliWorkingDirectoryClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Select CLI Agent Starting Directory"
        };

        if (!string.IsNullOrWhiteSpace(_viewModel.TriageCliWorkingDirectory) &&
            Directory.Exists(_viewModel.TriageCliWorkingDirectory))
        {
            dialog.InitialDirectory = _viewModel.TriageCliWorkingDirectory;
        }

        if (dialog.ShowDialog(this) == true)
        {
            _viewModel.TriageCliWorkingDirectory = dialog.FolderName;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(SettingsViewModel.TriageApiKey), StringComparison.Ordinal))
        {
            SyncTriageApiKeyToPasswordBox();
        }
    }

    private void SyncTriageApiKeyToPasswordBox()
    {
        if (_isSyncingTriageApiKey || TriageApiKeyPasswordBox is null)
        {
            return;
        }

        var expected = _viewModel.TriageApiKey ?? string.Empty;
        if (string.Equals(TriageApiKeyPasswordBox.Password, expected, StringComparison.Ordinal))
        {
            return;
        }

        _isSyncingTriageApiKey = true;
        try
        {
            TriageApiKeyPasswordBox.Password = expected;
        }
        finally
        {
            _isSyncingTriageApiKey = false;
        }
    }

    private void OnAddRepositoryMappingClick(object sender, RoutedEventArgs e)
    {
        _viewModel.AddRepositoryMapping();
    }

    private void OnRemoveRepositoryMappingClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.FrameworkElement { Tag: RepositoryMappingEditorViewModel mapping })
        {
            _viewModel.RemoveRepositoryMapping(mapping);
        }
    }

    private void OnBrowseRepositoryFolderClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.FrameworkElement { Tag: RepositoryMappingEditorViewModel mapping })
        {
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "Select Repository Folder"
        };

        if (!string.IsNullOrWhiteSpace(mapping.LocalPath) && Directory.Exists(mapping.LocalPath))
        {
            dialog.InitialDirectory = mapping.LocalPath;
        }

        if (dialog.ShowDialog(this) == true)
        {
            mapping.LocalPath = dialog.FolderName;
            if (string.IsNullOrWhiteSpace(mapping.Name))
            {
                var folderName = Path.GetFileName(dialog.FolderName.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!string.IsNullOrWhiteSpace(folderName))
                {
                    mapping.Name = folderName;
                }
            }
        }
    }

    private void OnSaveSucceeded(object? sender, EventArgs e)
    {
        Close();
    }

    private void OnCancelRequested(object? sender, EventArgs e)
    {
        Close();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (_themeService is not null)
        {
            WindowTitleBarThemeHelper.TryApplyTitleBarTheme(this, _themeService.CurrentTheme);
        }
    }

    private void OnThemeChanged(object? sender, ThemeChangedEventArgs e)
    {
        if (_isClosed || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            WindowTitleBarThemeHelper.TryApplyTitleBarTheme(this, e.CurrentTheme);
            return;
        }

        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!_isClosed && !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                WindowTitleBarThemeHelper.TryApplyTitleBarTheme(this, e.CurrentTheme);
            }
        });
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.SaveSucceeded -= OnSaveSucceeded;
        _viewModel.CancelRequested -= OnCancelRequested;
        SourceInitialized -= OnSourceInitialized;
        if (_themeService is not null)
        {
            _themeService.ThemeChanged -= OnThemeChanged;
        }

        Closed -= OnWindowClosed;
    }
}
