using System.ComponentModel;

namespace Addor.Core.Settings;

/// <summary>
/// Identifies a navigable category section within the Settings dialog.
/// </summary>
public enum SettingsSectionId
{
    AzureDevOps,
    NotificationsAndAlerts,
    AppearanceAndStartup,
    LocalAiTriage,
    RepositoriesAndClaudeCode
}

/// <summary>
/// Represents a category navigation item in the Settings side menu along with its selection and validation summary state.
/// </summary>
public sealed class SettingsSectionItem : INotifyPropertyChanged
{
    private int _errorCount;
    private bool _isSelected;

    public SettingsSectionItem(SettingsSectionId id, string title, string description)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);

        Id = id;
        Title = title;
        Description = description;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public SettingsSectionId Id { get; }

    public string Title { get; }

    public string Description { get; }

    public int ErrorCount
    {
        get => _errorCount;
        internal set
        {
            if (_errorCount == value)
            {
                return;
            }

            var hadErrors = HasErrors;
            _errorCount = value;
            OnPropertyChanged(nameof(ErrorCount));

            if (hadErrors != HasErrors)
            {
                OnPropertyChanged(nameof(HasErrors));
            }
        }
    }

    public bool HasErrors => _errorCount > 0;

    public bool IsSelected
    {
        get => _isSelected;
        internal set
        {
            if (_isSelected == value)
            {
                return;
            }

            _isSelected = value;
            OnPropertyChanged(nameof(IsSelected));
        }
    }

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
