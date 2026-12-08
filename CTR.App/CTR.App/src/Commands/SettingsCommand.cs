// =============================================================================
// CTR.App — Settings Command
// =============================================================================
// Opens the Settings dialog. On Save & Close, writes the user's choices to
// ExtensibleStorage inside a single transaction.
//
// Native Worksets round trip: the dialog's "…" button can't open Revit's
// Worksets dialog while Settings is up (posted commands only run after the
// active command returns), so the flow is: Settings closes carrying its
// unsaved workset edits → PostCommand(Worksets) → a DispatcherTimer watches
// for the native dialog window to open and close (Idling alone is NOT safe —
// it can fire before the posted command runs; see BeginNativeWorksetsRoundTrip)
// → a one-shot Idling then diffs the project's user worksets against a
// pre-dialog snapshot (by WorksetId, so renames are tracked precisely) →
// Settings reopens on Project Standards with renames / additions / deletions
// merged into the still-unsaved list.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using System.Windows.Threading;
using CTR.App.UI;
using CTR.App.Worksets;
using CTR.Core.Settings;
using CTR.Core.Storage;

namespace CTR.App.Commands;

[Transaction(TransactionMode.Manual)]
public sealed class SettingsCommand : IExternalCommand
{
    public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
    {
        var uiApp = commandData.Application;
        var doc   = uiApp.ActiveUIDocument?.Document;
        if (doc == null)
        {
            TaskDialog.Show("CT | Revit Settings", "No active document.");
            return Result.Cancelled;
        }

        return RunSettingsDialog(uiApp, doc, pendingWorksets: null)
            ? Result.Succeeded
            : Result.Cancelled;
    }

    /// <summary>
    /// Show the Settings dialog (optionally seeded with unsaved workset state
    /// from a native-dialog round trip) and commit on Save & Close. Returns
    /// false when the dialog was cancelled or the save failed.
    /// </summary>
    private static bool RunSettingsDialog(
        UIApplication uiApp, Document doc, WorksetStandardsData? pendingWorksets)
    {
        var storage  = new LogicGraphStorage();
        var settings = new SettingsService(storage);

        var dialog = pendingWorksets == null
            ? new SettingsDialog(doc, settings)
            : new SettingsDialog(doc, settings, pendingWorksets, SettingTabs.ProjectStandards);
        bool? ok = dialog.ShowAsRevitDialog();

        // "…" was clicked — hand off to the native Worksets dialog and reopen
        // afterwards. The current dialog result is irrelevant in this path.
        if (dialog.OpenNativeWorksetsRequested && dialog.PendingWorksetState != null)
        {
            BeginNativeWorksetsRoundTrip(uiApp, doc, dialog.PendingWorksetState);
            return true;
        }

        if (ok != true || dialog.Result == null)
            return false;

        using var t = new Transaction(doc, "CT | Revit: Update Settings");
        t.Start();
        try
        {
            storage.SetSettings(doc, dialog.Result);
            t.Commit();
        }
        catch (Exception ex)
        {
            t.RollBack();
            TaskDialog.Show("CT | Revit Settings", $"Failed to save settings:\n\n{ex.Message}");
            return false;
        }

        return true;
    }

    // -------------------------------------------------------------------------
    // Native Worksets dialog round trip
    // -------------------------------------------------------------------------

    private static void BeginNativeWorksetsRoundTrip(
        UIApplication uiApp, Document doc, WorksetStandardsData pending)
    {
        // Snapshot Id → Name so the reopen pass can tell a rename (same id,
        // new name) from a delete + add.
        var before = SnapshotUserWorksets(doc);

        try
        {
            uiApp.PostCommand(RevitCommandId.LookupPostableCommandId(PostableCommand.Worksets));
        }
        catch (Exception ex)
        {
            TaskDialog.Show("Worksets",
                "Could not open Revit's Worksets dialog:\n\n" + ex.Message);
            RunSettingsDialog(uiApp, doc, pending);   // reopen, edits intact
            return;
        }

        // Idling can fire BEFORE the posted command executes (field-verified
        // 2026-08-19): reopening a modal Settings dialog from that first
        // Idling starves the queued Worksets command forever, and the next
        // "…" click then throws "more than one command posted". So instead a
        // DispatcherTimer — which keeps ticking while a native modal dialog
        // pumps messages — watches for the Worksets window to OPEN and then
        // CLOSE, and only then arms a one-shot Idling to do the API work
        // (diff + reopen). If the window never appears within 90s (e.g. the
        // posted command was silently swallowed), give up waiting and reopen.
        bool seenOpen = false;
        var  started  = DateTime.UtcNow;
        var  timer    = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(300),
        };
        timer.Tick += (_, _) =>
        {
            try
            {
                if (IsWorksetsWindowOpen()) { seenOpen = true; return; }
                if (!seenOpen && (DateTime.UtcNow - started).TotalSeconds < 90) return;

                timer.Stop();

                EventHandler<IdlingEventArgs>? handler = null;
                handler = (_, _) =>
                {
                    uiApp.Idling -= handler;
                    try
                    {
                        var after = SnapshotUserWorksets(doc);
                        MergeProjectWorksetChanges(pending, before, after);
                        RunSettingsDialog(uiApp, doc, pending);
                    }
                    catch
                    {
                        // Never throw out of Idling — worst case the user
                        // reopens Settings by hand, just without the sync.
                    }
                };
                uiApp.Idling += handler;
            }
            catch
            {
                timer.Stop();   // never tick-loop on a repeating exception
            }
        };
        timer.Start();
    }

    /// <summary>True while Revit's native "Worksets" dialog window is up.</summary>
    private static bool IsWorksetsWindowOpen()
        => FindWindow(null, "Worksets") != IntPtr.Zero;

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    private static Dictionary<int, string> SnapshotUserWorksets(Document doc)
    {
        var map = new Dictionary<int, string>();
        if (!doc.IsWorkshared) return map;
        foreach (var ws in new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset))
            map[ws.Id.IntegerValue] = ws.Name;
        return map;
    }

    /// <summary>
    /// Mirror what the user did in the native dialog into the (unsaved)
    /// CATEGORY MAP only: renames follow by workset id, deletions clear any
    /// category rows pointing at the gone workset. The standards LIST is
    /// deliberately untouched — it feeds only the Create Worksets button and
    /// is independent of any one project's worksets. Additions need no merge:
    /// the reopened dialog reads the project's worksets fresh for the
    /// dropdowns.
    /// </summary>
    private static void MergeProjectWorksetChanges(
        WorksetStandardsData pending,
        Dictionary<int, string> before,
        Dictionary<int, string> after)
    {
        // Renames: same id, different name.
        foreach (var (id, oldName) in before)
        {
            if (!after.TryGetValue(id, out var newName)
                || string.Equals(oldName, newName, StringComparison.Ordinal))
                continue;

            foreach (var key in pending.CategoryWorksets
                         .Where(kv => string.Equals(kv.Value, oldName, StringComparison.OrdinalIgnoreCase))
                         .Select(kv => kv.Key).ToList())
                pending.CategoryWorksets[key] = newName;
        }

        // Deletions: ids that are gone.
        foreach (var (id, name) in before)
        {
            if (after.ContainsKey(id)) continue;
            foreach (var key in pending.CategoryWorksets
                         .Where(kv => string.Equals(kv.Value, name, StringComparison.OrdinalIgnoreCase))
                         .Select(kv => kv.Key).ToList())
                pending.CategoryWorksets.Remove(key);
        }
    }
}
