// =============================================================================
// CT | Revit Action Recorder — Recording Dialog
// =============================================================================
// Small floating ToolWindow that coordinates the action recording workflow.
// Purely UI — no Revit API calls. All Revit work is done by
// RevitInteropHandler via events that LogicGraphWindow listens to.
//
// Workflow:
//   1. User clicks "Element(s) to Track" → TrackRequested fires
//   2. C# captures elements, isolates view → dialog updates count
//   3. User modifies elements in Revit using native tools
//   4. User clicks "Record for Solve" → RecordRequested fires
//   5. C# diffs before/after, reverts changes, returns actions → dialog closes
// =============================================================================

using System.Windows;

namespace CTR.App.LogicGraph.UI;

public partial class RecordingDialog : Window
{
    // Events that LogicGraphWindow subscribes to
    public event EventHandler? TrackRequested;
    public event EventHandler? RecordRequested;
    public event EventHandler? CancelRequested;

    private bool _cancelFired;

    public RecordingDialog()
    {
        InitializeComponent();
    }

    // -------------------------------------------------------------------------
    // Public methods (called by LogicGraphWindow from operation callbacks)
    // -------------------------------------------------------------------------

    public void UpdateStatus(string message)
    {
        Dispatcher.Invoke(() => txtStatus.Text = message);
    }

    public void SetTrackedCount(int count)
    {
        Dispatcher.Invoke(() =>
            txtTrackedCount.Text = $"Tracked: {count} element{(count != 1 ? "s" : "")}");
    }

    public void EnableRecordButton(bool enabled)
    {
        Dispatcher.Invoke(() => btnRecord.IsEnabled = enabled);
    }

    public void EnableTrackButton(bool enabled)
    {
        Dispatcher.Invoke(() => btnTrack.IsEnabled = enabled);
    }

    // -------------------------------------------------------------------------
    // Button click handlers
    // -------------------------------------------------------------------------

    private void BtnTrack_Click(object sender, RoutedEventArgs e)
    {
        btnTrack.IsEnabled = false;
        UpdateStatus("Pick elements in the Revit view...");
        TrackRequested?.Invoke(this, EventArgs.Empty);
    }

    private void BtnRecord_Click(object sender, RoutedEventArgs e)
    {
        btnRecord.IsEnabled = false;
        btnTrack.IsEnabled = false;
        UpdateStatus("Analyzing changes...");
        RecordRequested?.Invoke(this, EventArgs.Empty);
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        FireCancel();
    }

    // -------------------------------------------------------------------------
    // Window closing — treat as cancel if not already fired
    // -------------------------------------------------------------------------

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        FireCancel();
    }

    private void FireCancel()
    {
        if (_cancelFired) return;
        _cancelFired = true;
        CancelRequested?.Invoke(this, EventArgs.Empty);
    }
}
