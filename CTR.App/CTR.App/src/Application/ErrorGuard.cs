// =============================================================================
// CTR.App — Error guard
// =============================================================================
// An exception escaping a WPF event handler of one of our windows would end
// Revit ("unrecoverable error"). This hooks the UI thread's dispatcher: when
// the exception's stack runs through CT | Revit it is marked handled (Revit
// keeps running, the handler that threw is simply abandoned) and the user is
// told once, in a TaskDialog, what failed. Anyone else's exception is left
// alone.
//
// What is left of the crash capture after the bug-report tools were removed
// (2026-12-08): nothing is recorded, written to disk or sent anywhere.
// =============================================================================


using System.Windows.Threading;
using Autodesk.Revit.UI;

namespace CTR.App.Application;

internal static class ErrorGuard
{
    private static Dispatcher? _dispatcher;
    private static bool _prompting;
    private static DateTime _lastPrompt = DateTime.MinValue;

    /// <summary>Call from OnStartup (Revit's UI thread). Never throws.</summary>
    public static void Install()
    {
        try
        {
            if (_dispatcher != null) return;
            _dispatcher = Dispatcher.CurrentDispatcher;
            _dispatcher.UnhandledException += OnDispatcherUnhandled;
        }
        catch { }
    }

    public static void Shutdown()
    {
        try { if (_dispatcher != null) _dispatcher.UnhandledException -= OnDispatcherUnhandled; }
        catch { }
        _dispatcher = null;
    }

    private static void OnDispatcherUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            var ex = e.Exception;
            if (!IsOurs(ex)) return;   // someone else's — Revit deals with it as before

            e.Handled = true;
            if (_prompting || DateTime.UtcNow - _lastPrompt < TimeSpan.FromSeconds(10)) return;
            _lastPrompt = DateTime.UtcNow;
            string summary = ex.GetType().Name + ": " + ex.Message;
            string detail = SafeToString(ex);
            _dispatcher?.BeginInvoke(DispatcherPriority.Background, new Action(() => Tell(summary, detail)));
        }
        catch { /* a guard that throws would be the crash */ }
    }

    private static void Tell(string summary, string detail)
    {
        if (_prompting) return;
        _prompting = true;
        try
        {
            new TaskDialog("CT | Revit")
            {
                MainInstruction = "CT | Revit ran into an error",
                MainContent     = "A CT | Revit tool hit an unexpected error and was stopped so Revit could keep running. "
                                + "Anything it was in the middle of may be incomplete — check the model and undo if needed.\n\n"
                                + summary,
                ExpandedContent = detail,
                TitleAutoPrefix = false,
            }.Show();
        }
        catch { }
        finally { _prompting = false; }
    }

    /// <summary>Does the exception's stack (any inner) run through this add-in?</summary>
    private static bool IsOurs(Exception ex)
    {
        try
        {
            for (Exception? e = ex; e != null; e = e.InnerException)
            {
                string st = e.StackTrace ?? "";
                if (st.IndexOf("CTR.App.", StringComparison.Ordinal) >= 0
                    || st.IndexOf("CTR.Core.", StringComparison.Ordinal) >= 0) return true;
                if (e.TargetSite?.DeclaringType?.Assembly == typeof(ErrorGuard).Assembly) return true;
            }
            return false;
        }
        catch { return false; }
    }

    private static string SafeToString(Exception ex)
    {
        try { return ex.ToString(); }
        catch { return ex.GetType().FullName + ": " + ex.Message; }
    }
}
