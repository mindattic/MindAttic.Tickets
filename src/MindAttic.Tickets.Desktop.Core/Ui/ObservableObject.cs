using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MindAttic.Tickets.Desktop.Ui;

/// <summary>A view model base that needs no WPF, the same as MindAttic.Components.Wpf's: <see cref="Set{T}"/> stores a field and
/// raises <see cref="PropertyChanged"/> only when the value changed; <see cref="Raise"/> announces a computed property.</summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>False, and no event, when the value is unchanged.</summary>
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }

    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
