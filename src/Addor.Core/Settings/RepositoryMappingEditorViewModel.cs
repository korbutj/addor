using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using Addor.Core.Configuration;

namespace Addor.Core.Settings;

/// <summary>
/// Editable row view model for a single <see cref="RepositoryMapping"/> in Settings.
/// </summary>
public sealed class RepositoryMappingEditorViewModel : INotifyPropertyChanged
{
    private readonly Action? _onChanged;
    private string _name = string.Empty;
    private string _localPath = string.Empty;
    private string _description = string.Empty;
    private string? _nameError;
    private string? _localPathError;
    private string? _pathWarning;

    public RepositoryMappingEditorViewModel(
        RepositoryMapping? mapping = null,
        Action? onChanged = null)
    {
        _onChanged = onChanged;
        if (mapping is not null)
        {
            _name = mapping.Name ?? string.Empty;
            _localPath = mapping.LocalPath ?? string.Empty;
            _description = mapping.Description ?? string.Empty;
        }

        UpdatePathWarning();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name
    {
        get => _name;
        set
        {
            if (SetProperty(ref _name, value ?? string.Empty))
            {
                _onChanged?.Invoke();
            }
        }
    }

    public string LocalPath
    {
        get => _localPath;
        set
        {
            if (SetProperty(ref _localPath, value ?? string.Empty))
            {
                UpdatePathWarning();
                _onChanged?.Invoke();
            }
        }
    }

    public string Description
    {
        get => _description;
        set
        {
            if (SetProperty(ref _description, value ?? string.Empty))
            {
                _onChanged?.Invoke();
            }
        }
    }

    public string? NameError
    {
        get => _nameError;
        internal set
        {
            if (SetProperty(ref _nameError, value))
            {
                OnPropertyChanged(nameof(HasErrors));
            }
        }
    }

    public string? LocalPathError
    {
        get => _localPathError;
        internal set
        {
            if (SetProperty(ref _localPathError, value))
            {
                OnPropertyChanged(nameof(HasErrors));
            }
        }
    }

    public string? PathWarning
    {
        get => _pathWarning;
        private set => SetProperty(ref _pathWarning, value);
    }

    public bool HasErrors =>
        !string.IsNullOrEmpty(NameError) ||
        !string.IsNullOrEmpty(LocalPathError);

    public RepositoryMapping ToModel() => new()
    {
        Name = Name,
        LocalPath = LocalPath,
        Description = Description
    };

    private void UpdatePathWarning()
    {
        var trimmed = _localPath.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            PathWarning = null;
            return;
        }

        if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !Path.IsPathFullyQualified(trimmed))
        {
            PathWarning = null;
            return;
        }

        PathWarning = Directory.Exists(trimmed)
            ? null
            : "Directory does not currently exist on disk.";
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName!);
        return true;
    }

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
