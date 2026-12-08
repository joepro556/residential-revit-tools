// =============================================================================
// CTR.App — Generic List Picker Dialog
// =============================================================================
// Small one-shot picker used by the OptionSetsBrowser's context menu when a
// container has multiple candidate groups (e.g. "which group should I
// replace?" / "which groups should I move to Core?"). Caller hands in a list
// of labels and gets back the selected label (or null on cancel).
// =============================================================================

using System.Collections.Generic;
using System.Windows;

namespace CTR.App.UI;

public partial class ListPickerDialog : Window
{
    public string? SelectedLabel { get; private set; }

    public ListPickerDialog(string title, string prompt, IEnumerable<string> choices)
    {
        InitializeComponent();

        Title           = title;
        PromptText.Text = prompt;

        foreach (var label in choices)
            Items.Items.Add(label);

        if (Items.Items.Count > 0)
            Items.SelectedIndex = 0;
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        SelectedLabel = Items.SelectedItem as string;
        DialogResult  = SelectedLabel != null;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Items_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (Items.SelectedItem != null)
            Ok_Click(sender, e);
    }
}
