// =============================================================================
// CTR.App — View-Model Base
// =============================================================================
// Minimal INotifyPropertyChanged base. The Set helper compares, assigns, and
// raises PropertyChanged in one call so derived classes don't repeat that
// boilerplate per property.
// =============================================================================

using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace CTR.App.UI.ViewModels;

public abstract class ViewModelBase : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }

    protected void Raise([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
