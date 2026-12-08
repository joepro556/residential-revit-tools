// =============================================================================
// CTR.App — Option Solver Dialog (Code-Behind)
// =============================================================================
// Hosts the OptionSolverViewModel and owns all Revit-side concerns:
//
//   • Validate     → TaskDialog summarising missing required options
//   • Preview      → ExternalEvent → TransactionGroup + committed inner
//                    Transaction (so the moved groups draw with normal view
//                    graphics, not an edit-pending highlight) → preview blocker
//                    (DispatcherFrame) → RollBack the group on close
//
// The dialog is MODELESS (see OptionSolverCommand). All model-mutating work is
// routed through an ExternalEvent so it executes in a fresh, valid Revit API
// context every time. This is what allows Preview to be run repeatedly — the
// previous modal flow ran the transaction directly and died on the second
// Preview with "Starting a transaction ... outside of API context", because
// the preview blocker pumps Revit's message loop and invalidates the command's
// original API context.
//   • Solve        → Save-As gate (warning prompt + file picker + Document.SaveAs)
//                    → confirmation TaskDialog → Transaction → feedback window
//   • Cancel       → closes the dialog
//
// The view-model raises events for each action; this code-behind translates
// them into Revit API calls so the VM stays pure UI state.
//
// Save-As gate: every Solve commits irreversible changes, so the active
// document is forcibly redirected to a new file BEFORE any model mutation.
// That way the master .rvt the user opened from is never touched and a
// stray Ctrl+S after the solve writes to the solved copy, not the master.
// =============================================================================

using System.IO;
using System.Windows;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.UI.ViewModels;
using CTR.Core.Common;
using CTR.Core.Solver;
using Path = System.IO.Path;   // disambiguate vs Autodesk.Revit.DB.Path (geometry)

namespace CTR.App.UI;

public partial class OptionSolverDialog : Window
{
    private readonly UIApplication _uiApp;
    private readonly ISolver _solver;
    private readonly OptionSolverViewModel _vm;

    // ExternalEvent plumbing: Preview / Solve hand their model work here so it
    // runs in a valid Revit API context (the dialog itself is modeless).
    private readonly DelegateExternalEventHandler _handler;
    private readonly ExternalEvent _externalEvent;

    /// <summary>True after a successful Solve commit. The hosting command can
    /// branch on this (e.g. to offer a post-solve Save-As).</summary>
    public bool SolveCommitted { get; private set; }

    public OptionSolverDialog(UIApplication uiApp, ISolver solver, OptionSolverViewModel vm)
    {
        InitializeComponent();

        _uiApp  = uiApp;
        _solver = solver;
        _vm     = vm;

        _handler       = new DelegateExternalEventHandler();
        _externalEvent = ExternalEvent.Create(_handler);
        Closed += (_, _) => _externalEvent.Dispose();

        _vm.ValidateRequested += OnValidate;
        _vm.PreviewRequested  += OnPreview;
        _vm.SolveRequested    += OnSolve;
        _vm.CancelRequested   += OnCancel;
        DataContext = _vm;
    }

    // -------------------------------------------------------------------------
    // Validate
    // -------------------------------------------------------------------------

    private void OnValidate(object? sender, EventArgs e)
    {
        var missing = _vm.GetMissingRequiredOptions();
        if (missing.Count > 0)
        {
            ShowMissingRequiredDialog(missing);
        }
        else
        {
            TaskDialog.Show(
                "CT | Revit — Validation OK",
                "All required options have selections.\nDependencies are satisfied.");
        }

        Activate();
    }

    private static void ShowMissingRequiredDialog(IReadOnlyList<string> missing)
    {
        string list = string.Join("\n", missing.Select(m => $"  • {m}"));
        var td = new TaskDialog("CT | Revit — Required Options Missing")
        {
            MainInstruction = "The following required options must have a selection:",
            MainContent     = list,
            CommonButtons   = TaskDialogCommonButtons.Close,
            DefaultButton   = TaskDialogResult.Close,
            MainIcon        = TaskDialogIcon.TaskDialogIconWarning
        };
        td.Show();
    }

    // -------------------------------------------------------------------------
    // Preview
    // -------------------------------------------------------------------------

    private void OnPreview(object? sender, EventArgs e)
    {
        var missing = _vm.GetMissingRequiredOptions();
        if (missing.Count > 0)
        {
            ShowMissingRequiredDialog(missing);
            return;
        }

        // The actual model work must run inside a Revit API context. Because
        // this dialog is modeless, the click handler has no ambient API context
        // of its own — and the preview blocker pumps Revit's message loop, which
        // would invalidate any context we tried to reuse. So we hand the work to
        // an ExternalEvent: Revit invokes the handler on the main thread during
        // idle with a FRESH, valid API context every time. That is what lets
        // Preview run repeatedly (the old modal flow died after the first run
        // with "outside of API context").
        var selected = _vm.GetSelectedKeys();
        _handler.Queue(app => RunPreviewInContext(app, selected));
        _externalEvent.Raise();
    }

    /// <summary>
    /// Runs inside the ExternalEvent's valid API context. Moves the selected
    /// option groups into Core, COMMITS that transaction (so the moved groups
    /// draw with the view's normal graphics instead of the selected/wireframe
    /// "edit-pending" highlight Revit gives uncommitted edits), blocks while the
    /// user inspects the model, then rolls the whole TransactionGroup back.
    /// </summary>
    private void RunPreviewInContext(UIApplication app, IReadOnlySet<OptionValueKey> selected)
    {
        Document doc = app.ActiveUIDocument.Document;

        // Hide the solver so it doesn't obscure the model during inspection.
        Hide();

        using var tg = new TransactionGroup(doc, "CT | Revit Preview Solve");
        try
        {
            tg.Start();

            using (var t = new Transaction(doc, "CT | Revit Preview Solve"))
            {
                t.Start();

                // Swallow warnings (e.g. "moving these elements will ungroup
                // them") — the whole preview is rolled back anyway, so there's
                // nothing for the user to act on. Real errors still surface.
                var failOpts = t.GetFailureHandlingOptions();
                failOpts.SetFailuresPreprocessor(new SilentFailuresPreprocessor());
                failOpts.SetClearAfterRollback(true);
                t.SetFailureHandlingOptions(failOpts);

                _solver.PreviewSolve(doc, selected);
                t.Commit();
            }

            // Block this handler while the user navigates the model. The nested
            // dispatcher frame keeps Revit responsive; we return once the
            // preview window closes, then roll the group back below.
            new OptionSolverPreviewWindow().BlockUntilClosed();
        }
        catch (Exception ex)
        {
            TaskDialog.Show("CT | Revit — Preview Failed", ex.Message);
        }
        finally
        {
            if (tg.HasStarted()) tg.RollBack();
            Show();
            Activate();
        }
    }

    // -------------------------------------------------------------------------
    // Solve
    // -------------------------------------------------------------------------

    private void OnSolve(object? sender, EventArgs e)
    {
        // All of the prompting below is plain Windows UI (TaskDialog /
        // SaveFileDialog) and reads only Document properties, so it needs no
        // Revit API context and can run directly in this modeless click handler.
        // The model-mutating work (Save, SaveAs, the solve transaction) is then
        // dispatched through the ExternalEvent so it runs in a valid API context.
        Document doc = _uiApp.ActiveUIDocument.Document;

        // --- Step 1: deal with any unsaved changes in the master first. ---
        // Unsaved tweaks would otherwise leak into the solved copy and be lost
        // from the master, so we surface them before anything else happens.
        // Skip when the doc has never been saved (no master file to update).
        bool saveMasterFirst = false;
        if (doc.IsModified && !string.IsNullOrEmpty(doc.PathName))
        {
            switch (PromptSaveUnsavedChanges())
            {
                case UnsavedChangesChoice.Cancel:
                    return;

                case UnsavedChangesChoice.Save:
                    saveMasterFirst = true;
                    break;

                case UnsavedChangesChoice.SkipSave:
                    // Proceed; unsaved changes will land in the solved copy only.
                    break;
            }
        }

        // --- Step 2: required-options validation (existing check). ---
        var missing = _vm.GetMissingRequiredOptions();
        if (missing.Count > 0)
        {
            ShowMissingRequiredDialog(missing);
            return;
        }

        // --- Save-As gate: protect the master file BEFORE any mutation. ---
        // Workshared models are handled inside TrySaveAs (saved as a new
        // independent central) — no separate guard needed.
        if (!PromptSaveAsRequired(doc)) return;

        string? newPath = PromptForSolvedFilePath(doc);
        if (newPath == null) return;

        // --- Existing confirmation + solve flow, now targeting the new file. ---
        // The confirmation lists the EFFECTIVE selection (picks + Fixed values
        // + required children + placed drawings) — what will really move.
        var selected = _vm.GetSelectedKeys();
        if (!ConfirmSolve(_vm.GetEffectiveKeys(), _vm.AllOptions)) return;

        // Hand the model work to Revit's API context.
        _handler.Queue(app => RunSolveInContext(app, selected, saveMasterFirst, newPath));
        _externalEvent.Raise();
    }

    /// <summary>
    /// Runs inside the ExternalEvent's valid API context: saves the master (if
    /// requested), redirects the document to the solved copy via SaveAs, then
    /// runs the solve transaction. On a save failure the dialog stays open; on a
    /// completed (or errored) solve the feedback window is shown and the dialog
    /// closes.
    /// </summary>
    private void RunSolveInContext(
        UIApplication app,
        IReadOnlySet<OptionValueKey> selected,
        bool saveMasterFirst,
        string newPath)
    {
        Document doc = app.ActiveUIDocument.Document;

        if (saveMasterFirst && !TrySaveMaster(doc, out string saveErr))
        {
            TaskDialog.Show("CT | Revit — Save Failed", saveErr);
            return; // leave the dialog open so the user can retry / cancel
        }

        if (!TrySaveAs(doc, newPath, out string saveError))
        {
            TaskDialog.Show("CT | Revit — Save Failed", saveError);
            return;
        }

        SolverResult result;
        var transaction = new Transaction(doc, "CT | Revit Option Solver");
        transaction.Start();

        // Swallow warnings (e.g. "moving these elements will ungroup them") so
        // the solve runs unattended. Errors still surface via the catch below
        // and land in the feedback window.
        var failOpts = transaction.GetFailureHandlingOptions();
        failOpts.SetFailuresPreprocessor(new SilentFailuresPreprocessor());
        transaction.SetFailureHandlingOptions(failOpts);

        try
        {
            result = _solver.Solve(doc, selected);
            transaction.Commit();
            SolveCommitted = true;
        }
        catch (Exception ex)
        {
            if (transaction.HasStarted()) transaction.RollBack();
            result = new SolverResult();
            result.Errors.Add($"Critical error during solve: {ex.Message}");
            result.Logs.Add("Transaction rolled back due to error.");
        }
        finally
        {
            transaction.Dispose();
        }

        // Defer closing until after this ExternalEvent.Execute unwinds: Close()
        // fires our Closed handler, which disposes the ExternalEvent we're
        // currently running inside. BeginInvoke runs the close + feedback once
        // control returns to the dispatcher, so the event isn't disposed mid-dispatch.
        var solveResult = result;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            Close();
            new OptionSolverFeedbackWindow(solveResult).ShowAsRevitDialog();
        }));
    }

    // -------------------------------------------------------------------------
    // Unsaved-changes prompt
    // -------------------------------------------------------------------------

    private enum UnsavedChangesChoice { Save, SkipSave, Cancel }

    private static UnsavedChangesChoice PromptSaveUnsavedChanges()
    {
        var td = new TaskDialog("CT | Revit — Unsaved Changes")
        {
            MainInstruction = "Save unsaved changes to the master file first?",
            MainContent =
                "The active model has unsaved changes. Save them to the master "
              + "before continuing with the solve?\n\n"
              + "• Yes — Save the master, then choose a name for the solved copy.\n"
              + "• No — Skip the master save; unsaved tweaks will persist only "
              +   "in the solved copy.\n"
              + "• Cancel — Abort the solve.",
            CommonButtons = TaskDialogCommonButtons.Yes
                          | TaskDialogCommonButtons.No
                          | TaskDialogCommonButtons.Cancel,
            DefaultButton = TaskDialogResult.Yes
        };

        return td.Show() switch
        {
            TaskDialogResult.Yes    => UnsavedChangesChoice.Save,
            TaskDialogResult.No     => UnsavedChangesChoice.SkipSave,
            _                       => UnsavedChangesChoice.Cancel
        };
    }

    private static bool TrySaveMaster(Document doc, out string error)
    {
        try
        {
            doc.Save();
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Could not save the master file:\n\n{ex.Message}";
            return false;
        }
    }

    // -------------------------------------------------------------------------
    // Save-As gate
    // -------------------------------------------------------------------------

    private static bool PromptSaveAsRequired(Document doc)
    {
        string worksharedNote = doc.IsWorkshared
            ? "\n\nThis model is workshared — the solved copy is saved as a new, "
            + "independent central model. The original central is not modified."
            : string.Empty;

        var td = new TaskDialog("CT | Revit — Save As Required")
        {
            MainInstruction = "Save the model as a separate file before solving.",
            MainContent =
                "The Option Solver commits irreversible changes (groups are "
              + "moved into Core and unselected option containers are deleted). "
              + "To protect the master, the document will be saved to a new "
              + "file first." + worksharedNote + "\n\n"
              + "Click OK to choose a name and location, or Cancel to abort.",
            CommonButtons = TaskDialogCommonButtons.Ok | TaskDialogCommonButtons.Cancel,
            DefaultButton = TaskDialogResult.Ok,
            MainIcon      = TaskDialogIcon.TaskDialogIconWarning
        };
        return td.Show() == TaskDialogResult.Ok;
    }

    private static string? PromptForSolvedFilePath(Document doc)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title           = "Save Solved Model As",
            Filter          = "Revit Project (*.rvt)|*.rvt",
            DefaultExt      = ".rvt",
            AddExtension    = true,
            OverwritePrompt = true,
            ValidateNames   = true,
            FileName        = BuildSuggestedFileName(doc),
            InitialDirectory = BuildInitialDirectory(doc)
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    private static string BuildSuggestedFileName(Document doc)
    {
        string baseName = !string.IsNullOrEmpty(doc.PathName)
            ? Path.GetFileNameWithoutExtension(doc.PathName)
            : (string.IsNullOrEmpty(doc.Title) ? "Project" : doc.Title);

        string stamp = DateTime.Now.ToString("yyyy-MM-dd");
        return $"{baseName} - Solved {stamp}.rvt";
    }

    private static string BuildInitialDirectory(Document doc)
    {
        if (!string.IsNullOrEmpty(doc.PathName))
        {
            try
            {
                string? dir = Path.GetDirectoryName(doc.PathName);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    return dir;
            }
            catch { /* fall through to Documents */ }
        }
        return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }

    /// <summary>
    /// Save the active document to <paramref name="newPath"/> via Document.SaveAs.
    /// SaveFileDialog has already confirmed any overwrite with the user, so
    /// OverwriteExistingFile is set to mirror that confirmation.
    ///
    /// For a workshared source, the copy is saved as a new central
    /// (WorksharingSaveAsOptions.SaveAsCentral) — this severs the link to the
    /// original central, so the subsequent solve mutates an independent file
    /// and the master/central is never touched. After SaveAs the active
    /// document IS the new file. Mirrors the Python CreateSolved tool.
    /// </summary>
    private static bool TrySaveAs(Document doc, string newPath, out string error)
    {
        try
        {
            var modelPath = ModelPathUtils.ConvertUserVisiblePathToModelPath(newPath);
            var options = new SaveAsOptions
            {
                OverwriteExistingFile = File.Exists(newPath),
                MaximumBackups        = 1,
            };

            if (doc.IsWorkshared)
            {
                options.SetWorksharingOptions(new WorksharingSaveAsOptions
                {
                    SaveAsCentral = true
                });
            }

            doc.SaveAs(modelPath, options);
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Could not save the model to '{newPath}':\n\n{ex.Message}";
            return false;
        }
    }

    private static bool ConfirmSolve(
        IReadOnlySet<OptionValueKey> effective,
        IReadOnlyDictionary<string, CTR.Core.Schema.OptionData> allOptions)
    {
        // Drawing / Fixed values are tagged so the user can tell them apart
        // from what they picked.
        static string Tag(string role) =>
            role == CTR.Core.Schema.OptionRoles.Drawing ? "  (drawing)"
          : role == CTR.Core.Schema.OptionRoles.Fixed   ? "  (fixed)"
          : string.Empty;

        string selectedList = effective.Count == 0
            ? "  (None)"
            : string.Join("\n", effective
                .Select(s => $"  • {ValueCodes.Make(s.OptionCode, s.ValueName)}"
                           + Tag(OptionRoleRules.RoleOf(allOptions, s.OptionCode)))
                .OrderBy(s => s, StringComparer.Ordinal));

        var td = new TaskDialog("CT | Revit — Confirm Solve")
        {
            MainInstruction = "Solve the model with the current selections?",
            MainContent =
                $"SELECTED (will be moved to Core):\n{selectedList}\n\n" +
                "Every other option container will be DELETED.\n\n" +
                "This operation cannot be undone.",
            CommonButtons = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No,
            DefaultButton = TaskDialogResult.No,
            MainIcon      = TaskDialogIcon.TaskDialogIconWarning
        };
        return td.Show() == TaskDialogResult.Yes;
    }

    // -------------------------------------------------------------------------
    // Cancel
    // -------------------------------------------------------------------------

    private void OnCancel(object? sender, EventArgs e) => Close();

    // -------------------------------------------------------------------------
    // Failure handling
    // -------------------------------------------------------------------------

    /// <summary>
    /// Deletes every warning Revit raises during the Preview and Solve moves
    /// (ungrouping, etc.) so the operation runs without prompting. Errors are
    /// left untouched so genuine failures still surface.
    /// </summary>
    private sealed class SilentFailuresPreprocessor : IFailuresPreprocessor
    {
        public FailureProcessingResult PreprocessFailures(FailuresAccessor a)
        {
            a.DeleteAllWarnings();
            return FailureProcessingResult.Continue;
        }
    }
}
