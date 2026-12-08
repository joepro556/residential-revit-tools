// =============================================================================
// CTR.Core — Container Naming Conventions
// =============================================================================
// Single source of truth for the magic strings that name CT | Revit containers
// and their associated Revit views. Every Container-aware tool reads these.
// Changing any of these is a breaking change to project files in the wild —
// version up, never edit.
// =============================================================================

namespace CTR.Core.Containers;

public static class ContainerNames
{
    /// <summary>The reserved value-code used by the Core container.</summary>
    public const string CoreCode = "_CORE_";

    /// <summary>The display name shown for the Core container's ValueName field.</summary>
    public const string CoreLabel = "Core";

    /// <summary>The Zone tag stored on the Core container.</summary>
    public const string CoreZone = "CORE";

    /// <summary>
    /// Master overview view name. Encompasses every container so users have
    /// one canvas to see the full container layout.
    /// </summary>
    public const string MasterViewName = "_OptionSets";

    /// <summary>
    /// Prefix applied to per-container view names. The full name is
    /// <c>OPT_{value_code}</c>, e.g. <c>OPT_str-grg-config__2-car-garage</c>.
    /// </summary>
    public const string OptViewPrefix = "OPT_";

    /// <summary>The "System Type" parameter value for organising container views in the Project Browser.</summary>
    public const string ViewSystemType = "_OPT";
}
