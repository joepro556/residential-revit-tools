// =============================================================================
// CTR.App — Revit keystrokes
// =============================================================================
// Revit has no API to end the active placement tool (Model Line, Wall, …);
// the accepted workaround is to post Esc to Revit's main window, which is
// exactly what the user would press. PostMessage needs no API context, so
// this can run straight from a WPF handler.
//
// GOTCHA (field, 2026-09-15): WPF pre-processes keyboard messages from the
// thread's queue for whichever WPF window has focus, regardless of the HWND
// they were posted to — so with our modeless dialog focused, the Esc landed
// on ITS Cancel button and closed it. Revit's window must be given focus
// first; the caller re-activates the dialog afterwards.
// =============================================================================

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CTR.App.UI;

internal static class RevitKeys
{
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_KEYUP   = 0x0101;
    private const int  VK_ESCAPE  = 0x1B;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    public static IntPtr MainWindow()
    {
        IntPtr hwnd = IntPtr.Zero;
        try { hwnd = Autodesk.Windows.ComponentManager.ApplicationWindow; } catch { /* fall back */ }
        if (hwnd == IntPtr.Zero)
            hwnd = Process.GetCurrentProcess().MainWindowHandle;
        return hwnd;
    }

    /// <summary>
    /// Focus Revit's main window and post Esc <paramref name="times"/> times
    /// (two leave any drawing tool). The calling window loses focus — call
    /// its Activate() afterwards, deferred until the queue has drained.
    /// </summary>
    public static void SendEscape(int times = 2)
    {
        var hwnd = MainWindow();
        if (hwnd == IntPtr.Zero) return;

        SetForegroundWindow(hwnd);
        SetFocus(hwnd);
        for (int i = 0; i < times; i++)
        {
            PostMessage(hwnd, WM_KEYDOWN, (IntPtr)VK_ESCAPE, IntPtr.Zero);
            PostMessage(hwnd, WM_KEYUP,   (IntPtr)VK_ESCAPE, IntPtr.Zero);
        }
    }
}
