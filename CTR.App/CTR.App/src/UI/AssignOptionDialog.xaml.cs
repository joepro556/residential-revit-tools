// =============================================================================
// CTR.App — Assign Option Dialog (code-behind)
// =============================================================================
// Categorised radio-button picker. Caller hands in a flat list of OptionEntry
// rows; the dialog groups them by category (in canonical OptionCategories
// order), renders one radio button per row, and exposes the chosen entry +
// "preserve copy" flag on close.
// =============================================================================

using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using CTR.Core.Schema;

namespace CTR.App.UI;

public partial class AssignOptionDialog : Window
{
    private readonly List<RadioButton> _radioButtons = new();

    /// <summary>Selected entry, or null on cancel.</summary>
    public OptionEntry? SelectedOption { get; private set; }

    /// <summary>True when the user ticked "Preserve copy in original location".</summary>
    public bool PreserveOriginal { get; private set; }

    /// <summary>
    /// Final state of the "Is Base Option" checkbox for the selected entry.
    /// The checkbox tracks the selected radio's current flag, so the caller
    /// compares this against <see cref="OptionEntry.IsBase"/> to decide
    /// whether to set or clear the flag (unchanged = leave storage alone).
    /// </summary>
    public bool IsBaseOption { get; private set; }

    public AssignOptionDialog(IEnumerable<OptionEntry> entries)
    {
        InitializeComponent();
        BuildOptionsPanel(entries);
    }

    // -------------------------------------------------------------------------
    // Panel construction
    // -------------------------------------------------------------------------

    private void BuildOptionsPanel(IEnumerable<OptionEntry> entries)
    {
        // Group by category, preserving canonical category order. Any unknown
        // category falls under "Other" via OptionCategories.Normalize, so the
        // ordering loop covers everything.
        var byCategory = entries
            .GroupBy(e => OptionCategories.Normalize(e.Category))
            .ToDictionary(g => g.Key, g => g.ToList());

        RadioButton? firstRadio = null;

        foreach (var category in OptionCategories.Order)
        {
            if (!byCategory.TryGetValue(category, out var rows) || rows.Count == 0)
                continue;

            // Category header
            OptionsPanel.Children.Add(new TextBlock
            {
                Text       = OptionCategories.DisplayName(category),
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.DarkBlue,
                Margin     = new Thickness(0, 10, 0, 4)
            });

            OptionsPanel.Children.Add(new Separator
            {
                Margin = new Thickness(0, 0, 0, 4)
            });

            // Radio buttons
            foreach (var entry in rows)
            {
                var rb = new RadioButton
                {
                    GroupName = "options",
                    Content   = entry.Label,
                    Tag       = entry,
                    Margin    = new Thickness(10, 2, 0, 2)
                };

                // Keep the "Is Base Option" checkbox mirroring the selected
                // entry's current flag, so checking sets and unchecking
                // clears — without touching the flags of unselected entries.
                rb.Checked += (_, _) => BaseCheck.IsChecked = ((OptionEntry)rb.Tag!).IsBase;

                _radioButtons.Add(rb);
                OptionsPanel.Children.Add(rb);

                firstRadio ??= rb;
            }
        }

        // Default to the first option so OK works without an explicit click.
        if (firstRadio != null)
            firstRadio.IsChecked = true;
    }

    // -------------------------------------------------------------------------
    // Buttons
    // -------------------------------------------------------------------------

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var selected = _radioButtons.FirstOrDefault(r => r.IsChecked == true);
        if (selected != null)
            SelectedOption = (OptionEntry?)selected.Tag;

        PreserveOriginal = PreserveCheck.IsChecked == true;
        IsBaseOption     = BaseCheck.IsChecked == true;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
