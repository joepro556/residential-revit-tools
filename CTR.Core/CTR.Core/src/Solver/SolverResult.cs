// =============================================================================
// CTR.Core — Solver Result Type
// =============================================================================
// Mirrors the (results, errors, logs) tuple returned by
// ActionExecutor.execute_actions_for_selected in Python. Kept as a discrete
// type so callers can pattern-match on success/failure without parsing tuples.
// =============================================================================

using System.Collections.Generic;

namespace CTR.Core.Solver;

public sealed class SolverResult
{
    public List<string> Results { get; } = new();   // human-readable summary lines
    public List<string> Errors  { get; } = new();   // failure messages, one per failed action
    public List<string> Logs    { get; } = new();   // verbose diagnostic trail

    public bool HasErrors => Errors.Count > 0;
    public bool HasResults => Results.Count > 0;
}
