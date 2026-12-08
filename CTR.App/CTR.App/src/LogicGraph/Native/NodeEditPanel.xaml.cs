// =============================================================================
// CTR.App — Native Logic Graph (Nodify) — edit flyout code-behind
// =============================================================================
// Thin: the form is bound to a NodeEditVm; the buttons raise events that
// GraphPanel turns into session operations (save / duplicate / delete /
// catalogue dialogs). Nothing here touches Revit.
// =============================================================================

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace CTR.App.LogicGraph.Native;

public partial class NodeEditPanel : UserControl
{
    public NodeEditPanel()
    {
        InitializeComponent();
    }

    internal event Action? SaveRequested;
    internal event Action? DuplicateRequested;
    internal event Action? CancelRequested;
    internal event Action? DeleteRequested;
    internal event Action? CategoriesRequested;
    internal event Action? LocationsRequested;

    internal NodeEditVm? Form => DataContext as NodeEditVm;

    /// <summary>Web openEditModal: focus + select the ID field.</summary>
    public void FocusCode()
    {
        try { txtCode.Focus(); txtCode.SelectAll(); }
        catch { /* cosmetic */ }
    }

    private void Save_Click(object sender, RoutedEventArgs e) => SaveRequested?.Invoke();
    private void Duplicate_Click(object sender, RoutedEventArgs e) => DuplicateRequested?.Invoke();
    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke();
    private void Delete_Click(object sender, RoutedEventArgs e) => DeleteRequested?.Invoke();
    private void Categories_Click(object sender, RoutedEventArgs e) => CategoriesRequested?.Invoke();
    private void Locations_Click(object sender, RoutedEventArgs e) => LocationsRequested?.Invoke();

    /// <summary>Escape inside a field only blurs it (web rule); the host handles
    /// Escape elsewhere as Cancel.</summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && e.OriginalSource is TextBox tb)
        {
            e.Handled = true;
            Keyboard.ClearFocus();
            // Push the pending text so the VM sees it.
            tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            return;
        }
        base.OnPreviewKeyDown(e);
    }
}

internal sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is bool b ? !b : true;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is bool b ? !b : false;
}

internal sealed class GroupDeleteLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? "Delete this group (nodes stay)" : "Delete this node";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
