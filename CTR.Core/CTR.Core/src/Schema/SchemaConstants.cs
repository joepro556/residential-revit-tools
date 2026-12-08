// =============================================================================
// CTR.Core — Schema Constants
// =============================================================================
// Single source of truth for the CTR ExtensibleStorage schema identifiers
// and well-known string values shared across all tools. Changing any of these
// is a breaking change to project files in the wild — version up, never edit.
// =============================================================================

using System;

namespace CTR.Core.Schema;

public static class SchemaConstants
{
    // -------------------------------------------------------------------------
    // ExtensibleStorage identifiers — must NEVER change without migration.
    // New GUID since the CTR rename (2026-12-08): the schema name and vendor
    // changed, and Revit refuses a changed definition under an existing GUID.
    // Models written before then carry Compat.LegacyNames.LogicGraphSchemaGuid;
    // ExtensibleStorageManager reads that and moves it on the first save.
    // -------------------------------------------------------------------------
    public static readonly Guid SchemaGuid =
        new("5a491012-a678-4a88-ba3f-1209c91d916a");

    public const string SchemaName      = "CTRLogicGraphStorage";
    public const string DataStorageName = "CTR_LogicGraph";
    public const string FieldName       = "LogicGraphDataJson";
    public const string VendorId        = "CTR";

    // -------------------------------------------------------------------------
    // Top-level JSON section keys
    // -------------------------------------------------------------------------
    public const string SectionOptions           = "Options";
    public const string SectionSubOptions        = "SubOptions";
    public const string SectionGroups            = "Groups";
    public const string SectionGraphLayout       = "GraphLayout";
    public const string SectionContainers        = "Containers";
    public const string SectionContainerSettings = "ContainerSettings";
    public const string SectionActions           = "Actions";
    public const string SectionSettings          = "Settings";
    public const string SectionWallTypeMappings  = "WallTypeMappings";

    // -------------------------------------------------------------------------
    // Schema version — bump when changing the JSON shape in a non-additive way
    // -------------------------------------------------------------------------
    public const int SchemaVersion = 5;
}
