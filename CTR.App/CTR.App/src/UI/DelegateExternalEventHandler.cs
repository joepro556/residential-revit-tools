// =============================================================================
// CTR.App — Delegate External Event Handler
// =============================================================================
// A tiny IExternalEventHandler that runs a queued Action<UIApplication> on
// Revit's main thread inside a valid API context. Modeless windows use this to
// perform model mutations: queue the work, Raise() the ExternalEvent, and Revit
// invokes Execute() during idle with a fresh API context — which is exactly
// what lets the same operation (e.g. Solve Preview) run repeatedly without the
// "outside of API context" error that a reused context throws.
//
// It also covers UI operations that need an API context, notably
// Selection.PickObject — see FamilySwapDialog.
//
// FIFO since 2026-09-01: the original held ONE pending action, so two Queue()
// calls before Revit's next idle dispatch silently dropped the first — the
// classic "clicked but nothing happened" failure in modeless tools. Now every
// queued action runs, in order; one Execute drains everything queued so far.
// =============================================================================

using System.Collections.Concurrent;
using Autodesk.Revit.UI;

namespace CTR.App.UI;

internal sealed class DelegateExternalEventHandler : IExternalEventHandler
{
    private readonly string _name;
    private readonly ConcurrentQueue<Action<UIApplication>> _queue = new();

    /// <param name="name">Shown in Revit's event list and in the error dialog title.</param>
    public DelegateExternalEventHandler(string name = "CT | Revit Option Solver")
        => _name = name;

    /// <summary>Queue work to run on the next ExternalEvent dispatch. Every
    /// queued action runs (FIFO) — remember to Raise() the event after.</summary>
    public void Queue(Action<UIApplication> action) => _queue.Enqueue(action);

    public void Execute(UIApplication app)
    {
        // Drain everything queued so far. An action that queues more work and
        // Raises again is fine — TryDequeue picks it up either this pass or on
        // the follow-up dispatch. One failing action must not starve the rest.
        while (_queue.TryDequeue(out var action))
        {
            try
            {
                action(app);
            }
            catch (Exception ex)
            {
                TaskDialog.Show(_name, $"Unexpected error:\n\n{ex.Message}");
            }
        }
    }

    public string GetName() => _name;
}
