using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace KasaSync.BranchApp.ViewModels;

public sealed class BranchMainViewModel : INotifyPropertyChanged
{
    private bool _isInspectorVisible;

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsInspectorVisible
    {
        get => _isInspectorVisible;
        set
        {
            if (_isInspectorVisible == value)
                return;
            _isInspectorVisible = value;
            OnPropertyChanged();
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
