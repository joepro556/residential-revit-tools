// =============================================================================
// CTR.App — Option Solver Feedback Window
// =============================================================================
// Tabbed read-only summary of a completed Solve. The initial tab is chosen
// by content priority: errors win, then results; the log is always available
// but never auto-selected.
// =============================================================================

using System.Windows;
using CTR.Core.Solver;

namespace CTR.App.UI;

public partial class OptionSolverFeedbackWindow : Window
{
    public OptionSolverFeedbackWindow(SolverResult result)
    {
        InitializeComponent();

        ErrorsList .ItemsSource = result.Errors;
        ResultsList.ItemsSource = result.Results;
        LogList    .ItemsSource = result.Logs;

        if (result.Errors.Count > 0) ResultsTab.SelectedIndex = 0;
        else if (result.Results.Count > 0) ResultsTab.SelectedIndex = 1;
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();
}
