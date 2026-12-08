// =============================================================================
// CTR.App — Text Prompt Dialog
// =============================================================================
// Minimal single-line text-input dialog (WPF has no built-in equivalent).
// Used for quick name entry — e.g. naming a new map profile in Settings.
//
//   var dlg = new TextPromptDialog("New Profile", "Profile name:") { Owner = this };
//   if (dlg.ShowDialog() == true) { var name = dlg.Value; ... }
// =============================================================================

using System.Windows;

namespace CTR.App.UI;

public partial class TextPromptDialog : Window
{
    /// <summary>The entered text, trimmed. Empty when the dialog was cancelled.</summary>
    public string Value { get; private set; } = string.Empty;

    public TextPromptDialog(string title, string prompt, string initialValue = "")
    {
        InitializeComponent();
        Title           = title;
        PromptText.Text = prompt;
        InputBox.Text   = initialValue;
        Loaded += (_, _) => { InputBox.Focus(); InputBox.SelectAll(); };
    }

    /// <summary>
    /// Optional validation hook. Return null to accept, or an error message
    /// to reject and keep the dialog open (shown beneath the textbox).
    /// </summary>
    public System.Func<string, string?>? Validator { get; set; }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        string entered = (InputBox.Text ?? string.Empty).Trim();

        if (Validator is not null)
        {
            string? error = Validator(entered);
            if (error is not null)
            {
                ErrorText.Text       = error;
                ErrorText.Visibility = Visibility.Visible;
                return;
            }
        }

        Value        = entered;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
