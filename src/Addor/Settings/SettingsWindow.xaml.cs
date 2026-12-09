using Addor.Core.Settings;
using System.IO;
using Addor.Themes;
using Addor.Core.Themes;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using OpenFolderDialog = Microsoft.Win32.OpenFolderDialog;
using RoutedEventArgs = System.Windows.RoutedEventArgs;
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

    public SettingsWindow(SettingsViewModel viewModel, IThemeService? themeService = null)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _themeService = themeService;

        InitializeComponent();

        DataContext = _viewModel;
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
