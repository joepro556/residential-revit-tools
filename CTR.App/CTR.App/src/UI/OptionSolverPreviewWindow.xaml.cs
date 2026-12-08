// =============================================================================
// CTR.App — Preview Solve Blocker Window
// =============================================================================
// Non-modal Topmost window that uses a nested Dispatcher frame to block the
// caller while leaving Revit's main window fully responsive. The user can
// orbit, pan, switch views, and inspect the preview before clicking Restore.
//
// Closing the window (Restore button or X) sets the frame's Continue flag
// to false, which unblocks the calling code so it can roll back its
// TransactionGroup.
// =============================================================================

using System.Windows;
using System.Windows.Threading;

namespace CTR.App.UI;

public partial class OptionSolverPreviewWindow : Window
{
    private readonly DispatcherFrame _frame = new();

    public OptionSolverPreviewWindow()
    {
        InitializeComponent();
        Closed += (_, _) => _frame.Continue = false;
    }

    /// <summary>
    /// Shows the window non-modally then pushes a nested dispatcher frame to
    /// block the caller. Returns when the window is closed.
    /// </summary>
    public void BlockUntilClosed()
    {
        Show();
        Dispatcher.PushFrame(_frame);
    }

    private void RestoreClick(object sender, RoutedEventArgs e) => Close();
}
