// =============================================================================
// CTR.App — Contextual Command Bridge
// =============================================================================
// Glue for invoking CT | Revit IExternalCommands from cloned ribbon buttons that
// live on Revit-owned contextual tabs (Modify | Model Groups, etc.).
//
// Why this exists: when a Revit PushButton is added to a custom tab via
// PushButtonData, Revit wires the underlying AdWindows.RibbonButton with a
// CommandHandler whose CanExecute() does an internal "is the click coming
// from a button that lives on a tab THIS command was registered on?" check.
// Cloning the PushButton's CommandHandler onto a button on a different tab
// — even another tab we own — fails that check, so the clone renders as
// permanently grayed-out.
//
// Solution: don't try to share the CommandHandler. Hand the clone a custom
// ICommand that on Execute raises an ExternalEvent. The handler runs in a
// real Revit API context (just like an IExternalCommand) and calls a
// static method on the original command class that contains the actual
// work. CanExecute reports true as long as we have a UIApplication — the
// command's own logic decides whether the click is meaningful (e.g. "select
// a group first") and surfaces that via TaskDialog.
// =============================================================================

using System;
using Autodesk.Revit.UI;

namespace CTR.App.UI;

/// <summary>
/// IExternalEventHandler that runs an Action&lt;UIApplication&gt; on the Revit
/// UI thread inside an API context. Created once per command we mirror to a
/// contextual tab; the same instance is reused for every click of the
/// corresponding clone button.
/// </summary>
internal sealed class ActionEventHandler : IExternalEventHandler
{
    private readonly Action<UIApplication> _action;
    private readonly string                _name;

    public ActionEventHandler(string name, Action<UIApplication> action)
    {
        _name   = name;
        _action = action;
    }

    public void Execute(UIApplication app)
    {
        try { _action(app); }
        catch (Exception ex)
        {
            // Surface unexpected failures so a contextual-button click
            // doesn't silently swallow errors the CT | Revit-tab equivalent
            // would have shown via Revit's standard error dialog.
            TaskDialog.Show("CT | Revit", "Command failed:\n\n" + ex.Message);
        }
    }

    public string GetName() => _name;
}

/// <summary>
/// ICommand adapter that, on Execute, raises an ExternalEvent — which then
/// dispatches the wrapped action on the Revit UI thread. Hand this to the
/// AdWindows.RibbonButton.CommandHandler property in place of Revit's own
/// (context-locked) CommandHandler.
/// </summary>
internal sealed class RaiseExternalEventCommand : System.Windows.Input.ICommand
{
    private readonly ExternalEvent _event;

    public RaiseExternalEventCommand(ExternalEvent ev)
    {
        _event = ev;
    }

    // Always available — the wrapped command's own logic surfaces
    // "nothing-to-do" cases (e.g. "Please select a group first.").
    public bool CanExecute(object? parameter) => true;

    public void Execute(object? parameter)
    {
        try { _event.Raise(); }
        catch { /* event in odd state — next click reschedules */ }
    }

    // No CanExecute change notifications — we always return true.
    public event EventHandler? CanExecuteChanged { add { } remove { } }
}
