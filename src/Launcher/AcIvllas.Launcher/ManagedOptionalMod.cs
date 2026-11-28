using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace AcIvllas.Launcher;

public sealed class ManagedOptionalMod(Guid id, string displayName, bool isSelected) : INotifyPropertyChanged
{
    private bool _isSelected = isSelected;
    public Guid Id { get; } = id;
    public string DisplayName { get; } = displayName;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
