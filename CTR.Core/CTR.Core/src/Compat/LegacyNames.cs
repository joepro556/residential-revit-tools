// =============================================================================
// CTR.Core — Legacy names (the brand before the CTR rename of 2026-12-08)
// =============================================================================
// Earlier builds wrote these names into models (ExtensibleStorage schemas,
// element stamps, a generated family and view) and onto users' disks
// (settings folders, the add-in folder). The add-in still READS every one of
// them so old models and settings keep working, and moves or rewrites them to
// the CTR names as it meets them. It never WRITES a legacy name.
//
// This is the ONE place in the C# code that spells the old brand. Do not add
// another; put a new legacy name here. (The installer script and the
// DeployToRevit target in CTR.App.csproj spell the old add-in folder and
// manifest too, because they remove them.)
// =============================================================================

using System;

namespace CTR.Core.Compat;

public static class LegacyNames
{
    /// <summary>The old brand, exactly as it was stored.</summary>
    public const string Brand = "BIMaire";

    // -------------------------------------------------------------------------
    // ExtensibleStorage schemas — GUIDs are fixed forever; the CTR schemas use
    // NEW GUIDs because Revit refuses a schema whose name or vendor changes
    // under an existing GUID.
    // -------------------------------------------------------------------------

    /// <summary>Logic Graph store: schema GUID of the old single-string-field schema.</summary>
    public static readonly Guid LogicGraphSchemaGuid = new("F1E2D3C4-B5A6-4789-9ABC-DEF012345678");
    /// <summary>Name of the DataStorage element that held the Logic Graph.</summary>
    public const string LogicGraphDataStorageName = Brand + "_LogicGraph";

    /// <summary>Crown Molding DirectShape records (field "Json").</summary>
    public static readonly Guid CrownMoldingSchemaGuid = new("9d2c7a54-1e8b-4c3f-a6d0-5b7e2f9c4a21");
    /// <summary>3D Wiring conduit / fitting records (field "Json").</summary>
    public static readonly Guid WireRunSchemaGuid = new("5c2a9e71-3d84-4b6f-9e10-7a4c2d8f1b63");

    // -------------------------------------------------------------------------
    // Element stamps
    // -------------------------------------------------------------------------

    /// <summary>DirectShape.ApplicationId of crown molding, flex duct skins, LumberLineup and wiring shapes.</summary>
    public const string ApplicationId = Brand;

    /// <summary>
    /// Comments prefix of every tool stamp ("&lt;prefix&gt;TrimFamily.&lt;mode&gt; lines:…",
    /// "&lt;prefix&gt;Container=&lt;code&gt;", "&lt;prefix&gt;PackageContext", …).
    /// </summary>
    public const string CommentPrefix = Brand + ".";

    /// <summary>The same stamp with the CTR prefix swapped for the legacy one ("CTR.TrimLine" → the old spelling).</summary>
    public static string Stamp(string ctrStamp)
        => ctrStamp.StartsWith("CTR.", StringComparison.Ordinal) ? CommentPrefix + ctrStamp.Substring(4) : ctrStamp;

    /// <summary>Comments value on dimensions placed by Auto Dimensions.</summary>
    public const string AutoDimMarker = Brand + " AutoDim";

    /// <summary>Generated keynote-row Generic Annotation family.</summary>
    public const string KeynoteRowFamily = Brand + "_KeynoteRow";
    /// <summary>Hidden drafting view that hosts the keynote rows.</summary>
    public const string KeynoteDataView = Brand + " Keynote Data (do not delete)";
    /// <summary>Group created in the office shared parameter file for Key.Sheet.</summary>
    public const string KeynoteParameterGroup = Brand + " Keynotes";

    // -------------------------------------------------------------------------
    // Files and folders
    // -------------------------------------------------------------------------

    /// <summary>
    /// Folder under %APPDATA% (…\&lt;folder&gt;\Revit), under
    /// %APPDATA%\Autodesk\Revit\Addins\&lt;version&gt;\ (the add-in folder) and %TEMP%.
    /// </summary>
    public const string Folder = Brand;
    /// <summary>The add-in manifest an old install left in Addins\&lt;version&gt;\.</summary>
    public const string AddinManifest = Brand + ".App.addin";
    /// <summary>Per-install settings sidecar in the add-in folder.</summary>
    public static readonly string LocalSettingsFile = Brand.ToLowerInvariant() + "_local_settings.json";
    /// <summary>The add-in's own shared parameter scratch file in the settings folder.</summary>
    public const string SharedParameterFile = Brand + "_SharedParameters.txt";
    /// <summary>Schema-template folder under the family library.</summary>
    public const string SchemaTemplateFolder = "_" + Brand;
    /// <summary>Drafts folder the Family Templates tab saves new families / projects in.</summary>
    public const string DraftsFolder = Brand + " Drafts";
}
