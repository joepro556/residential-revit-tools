// =============================================================================
// CTR.App — Setting Definition Catalogue
// =============================================================================
// Declarative description of every user-facing setting in the Settings dialog.
// The dialog walks this list to render the Settings tab and persist values
// back to CtrSettings.
//
// To add a new setting:
//   1) Add the property to CTR.Core.Schema.CtrSettings
//   2) Add an entry below with a Get/Set lambda pair
//   3) That's it — the dialog auto-renders it.
// =============================================================================

using System;
using System.Collections.Generic;
using CTR.Core.Schema;

namespace CTR.App.UI;

/// <summary>Sidebar tab a setting renders under.</summary>
public static class SettingTabs
{
    public const string General           = "Settings";
    public const string ContainerSettings = "Container Settings";
    public const string ProjectStandards  = "Project Standards";
    public const string Keynotes          = "Keynotes";
    public const string WallTrim          = "Wall Trim";
    public const string ImportExport      = "Import/Export";
}

/// <summary>
/// One settable option. Get/Set delegate over CtrSettings so the
/// dialog binds without knowing the field names.
/// </summary>
public sealed class SettingDefinition
{
    public required string Key         { get; init; }
    public required string Label       { get; init; }
    public required string Description { get; init; }
    public required string TrueLabel   { get; init; }   // e.g. "Enable", "Yes"
    public required string FalseLabel  { get; init; }   // e.g. "Disable", "No"

    /// <summary>Sidebar tab this setting renders under. See <see cref="SettingTabs"/>.</summary>
    public required string Tab         { get; init; }

    public required Func<CtrSettings, bool> Get { get; init; }
    public required Action<CtrSettings, bool> Set { get; init; }
}

public static class SettingDefinitions
{
    /// <summary>All defined settings, in display order within their tab.</summary>
    public static readonly IReadOnlyList<SettingDefinition> All = new List<SettingDefinition>
    {
        new()
        {
            Key      = "GenerateViewForNewLevels",
            Label    = "Generate Plan Views for New Levels",
            Tab      = SettingTabs.General,
            Description =
                "When enabled, the 'Generate Plan View' checkbox will be "
              + "checked by default for newly created levels in the Level "
              + "Manager. When disabled, the checkbox will be unchecked and "
              + "plan views must be opted-in per level.",
            TrueLabel  = "Yes",
            FalseLabel = "No",
            Get = s => s.GenerateViewForNewLevels,
            Set = (s, v) => s.GenerateViewForNewLevels = v
        },
        new()
        {
            Key      = "PreserveElementIDsInGroups",
            Label    = "Preserve Element IDs in Groups",
            Tab      = SettingTabs.ContainerSettings,
            Description =
                "Enable only if using Action Builder tools with Options. When "
              + "Enabled, option Groups are moved to preserve Element IDs for "
              + "Action Builder functionality. This may cause undesired "
              + "results for connected elements.\n\n"
              + "When Disabled (default), option Groups are copied/deleted "
              + "in-order to break connections between elements. This is the "
              + "default process for Assigning Options to Containers.",
            TrueLabel  = "Enable",
            FalseLabel = "Disable",
            Get = s => s.PreserveElementIDsInGroups,
            Set = (s, v) => s.PreserveElementIDsInGroups = v
        },
    };

    public static IEnumerable<SettingDefinition> ForTab(string tab)
    {
        foreach (var d in All)
            if (d.Tab == tab)
                yield return d;
    }
}
