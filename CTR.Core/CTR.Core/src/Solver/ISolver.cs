// =============================================================================
// CTR.Core — Solver Interface
// =============================================================================
// Top-level entry point for running the Option Solver against a model. The
// caller supplies the set of currently-selected option values (typically
// gathered from the OptionSolver dialog) and the solver:
//
//   1) Expands required-by-parent connections (auto-selects forced children).
//   2) Validates ancestor chains (force-deselects orphans).
//   3) Moves selected option containers to Core.
//   4) Deletes groups in unselected option containers.
//   5) Applies Width/Height to host element instances.
//   6) Executes recorded actions (Add / Move / Trim / Change / Swap / Remove)
//      for the selected values.
//   7) Regenerates the document.
//
// Caller is responsible for the surrounding Transaction (Solve) or
// TransactionGroup + inner Transaction (PreviewSolve, expected to roll back).
// =============================================================================

using Autodesk.Revit.DB;

namespace CTR.Core.Solver;

/// <summary>(OptionCode, ValueName) tuple identifying one selected value.</summary>
public readonly record struct OptionValueKey(string OptionCode, string ValueName);

public interface ISolver
{
    /// <summary>
    /// Run the full solve pipeline. Must be called inside an active transaction.
    /// </summary>
    SolverResult Solve(Document doc, IReadOnlySet<OptionValueKey> selected);

    /// <summary>
    /// Run the preview-solve pipeline: the move-to-Core, host sizing, and
    /// action execution steps run, but the unselected-container delete step
    /// is skipped. Intended to be wrapped in a TransactionGroup that the
    /// caller rolls back after the user closes the preview UI.
    /// </summary>
    SolverResult PreviewSolve(Document doc, IReadOnlySet<OptionValueKey> selected);
}
