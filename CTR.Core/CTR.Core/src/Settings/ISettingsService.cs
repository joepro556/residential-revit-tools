// =============================================================================
// CTR.Core — Settings Service Interface
// =============================================================================
// Resolves CtrSettings by merging:
//   1) hard-coded defaults
//   2) values stored in the Revit model (per project)
//   3) optional machine-local override JSON file (per machine)
//
// Mirrors lib/ctr_settings.py. The local override path is stored in a
// JSON sidecar next to the host (so it travels with the install, not the
// model).
// =============================================================================

using System.Collections.Generic;
using Autodesk.Revit.DB;
using CTR.Core.Schema;

namespace CTR.Core.Settings;

public interface ISettingsService
{
    /// <summary>Final resolved settings (model + local overrides).</summary>
    CtrSettings Resolve(Document doc);

    /// <summary>Set of setting keys currently overridden by the local file.</summary>
    IReadOnlySet<string> GetOverriddenKeys();

    /// <summary>Path to the active local override file, or null if not configured.</summary>
    string? GetOverridePath();

    /// <summary>Configure (or clear with null) the local override path.</summary>
    void SetOverridePath(string? path);
}
