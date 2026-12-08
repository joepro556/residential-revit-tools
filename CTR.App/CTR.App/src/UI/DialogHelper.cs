// =============================================================================
// CTR.App — Dialog Helper
// =============================================================================
// Bridges WPF Window dialogs into Revit's main-window context so they appear
// modal-on-top. Always use ShowAsRevitDialog() instead of Window.ShowDialog()
// in command code — otherwise dialogs can hide behind Revit on multi-monitor
// setups or steal focus weirdly.
// =============================================================================

using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;

namespace CTR.App.UI;

public static class DialogHelper
{
    /// <summary>
    /// Revit's actual main-frame HWND. ComponentManager.ApplicationWindow is
    /// authoritative; Process.MainWindowHandle is a Windows heuristic ("first
    /// visible top-level window") that can pick the wrong window — a modal
    /// dialog owned by the wrong HWND can fall behind Revit while WPF has all
    /// of Revit's windows disabled, freezing the whole UI (the Options
    /// Browser "Move to Core" lockup).
    /// </summary>
    private static System.IntPtr RevitMainWindowHandle()
    {
        var hwnd = Autodesk.Windows.ComponentManager.ApplicationWindow;
        return hwnd != System.IntPtr.Zero ? hwnd : Process.GetCurrentProcess().MainWindowHandle;
    }

    /// <summary>
    /// Show <paramref name="window"/> modally with Revit's main window as its
    /// owner. Returns Window.ShowDialog()'s nullable bool result.
    /// </summary>
    public static bool? ShowAsRevitDialog(this Window window)
    {
        new WindowInteropHelper(window).Owner = RevitMainWindowHandle();
        return window.ShowDialog();
    }

    /// <summary>
    /// Show <paramref name="window"/> modelessly, owned by Revit's main window so
    /// it stays on top of Revit without blocking interaction with the model. Use
    /// for long-lived windows that drive model changes through an ExternalEvent.
    /// </summary>
    public static void ShowAsRevitModeless(this Window window)
    {
        new WindowInteropHelper(window).Owner = RevitMainWindowHandle();
        window.Show();
    }
}
