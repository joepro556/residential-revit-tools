// =============================================================================
// CTR.App — Keyboard Message Guard
// =============================================================================
// A modeless WPF window in Revit has no message pump of its own — Revit's main
// loop retrieves every thread message and PRE-TRANSLATES it against Revit's
// keyboard shortcuts before dispatching, so keys like Delete or Esc pressed
// with the add-in window focused fire REVIT commands (Delete activates Revit's
// Delete tool and drops the window behind Revit; Esc closes the window).
//
// While installed, this WH_GETMESSAGE thread hook watches for keyboard
// messages addressed to the guarded window's HWND, translates + dispatches
// them straight to the window itself, and rewrites the original message to
// WM_NULL so Revit's pump finds nothing to steal. Messages for every other
// window (Revit's own, modal dialogs, message boxes — each has its own HWND)
// pass through untouched, so Revit shortcuts behave normally the moment focus
// leaves the guarded window.
//
// Install after the HWND exists (OnSourceInitialized / Loaded), Dispose on
// close. The hook delegate is kept in a field so the GC can't collect it while
// the hook is live (the classic SetWindowsHookEx pitfall).
// =============================================================================

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace CTR.App.UI;

public sealed class KeyboardMessageGuard : IDisposable
{
    private const int WH_GETMESSAGE = 3;
    private const int PM_REMOVE     = 0x0001;
    private const uint WM_NULL      = 0x0000;
    private const uint WM_KEYFIRST  = 0x0100;   // WM_KEYDOWN
    private const uint WM_KEYLAST   = 0x0109;   // WM_UNICHAR (covers KEYUP/CHAR/SYSKEY*)

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr hwnd;
        public uint   message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint   time;
        public int    ptX;
        public int    ptY;
    }

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);
    [DllImport("user32.dll")] private static extern bool   UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool   TranslateMessage(ref NativeMessage msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref NativeMessage msg);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    private readonly HookProc _proc;    // rooted for the hook's lifetime
    private readonly IntPtr _hwnd;
    private IntPtr _hook;

    /// <summary>True when the hook actually installed.</summary>
    public bool IsInstalled => _hook != IntPtr.Zero;

    /// <summary>Guards <paramref name="window"/>, whose HWND must already
    /// exist (call from OnSourceInitialized or later).</summary>
    public KeyboardMessageGuard(Window window)
    {
        _hwnd = new WindowInteropHelper(window).Handle;
        _proc = Hook;
        if (_hwnd != IntPtr.Zero)
            _hook = SetWindowsHookEx(WH_GETMESSAGE, _proc, IntPtr.Zero, GetCurrentThreadId());
    }

    private IntPtr Hook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        // Only act when the message is being REMOVED from the queue — Revit's
        // pump also peeks with PM_NOREMOVE during idle processing, and acting
        // on a peek would dispatch the same key twice.
        if (nCode >= 0 && wParam == (IntPtr)PM_REMOVE)
        {
            try
            {
                var msg = Marshal.PtrToStructure<NativeMessage>(lParam);
                if (msg.hwnd == _hwnd && msg.message >= WM_KEYFIRST && msg.message <= WM_KEYLAST)
                {
                    var copy = msg;
                    TranslateMessage(ref copy);     // queue the WM_CHAR a key-down produces
                    DispatchMessage(ref copy);      // deliver straight to the WPF window proc
                    msg.message = WM_NULL;          // Revit's pump sees a no-op
                    msg.wParam  = IntPtr.Zero;
                    msg.lParam  = IntPtr.Zero;
                    Marshal.StructureToPtr(msg, lParam, fDeleteOld: false);
                }
            }
            catch { /* never let an exception escape a hook */ }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hook == IntPtr.Zero) return;
        try { UnhookWindowsHookEx(_hook); } catch { }
        _hook = IntPtr.Zero;
    }
}
