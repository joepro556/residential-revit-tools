// =============================================================================
// CTR.Core — Low-Level ExtensibleStorage I/O
// =============================================================================
// Owns the CTRLogicGraphStorage Schema and the CTR_LogicGraph
// DataStorage element. Every CT | Revit tool MUST read and write through this
// type — never instantiate Schema/DataStorage directly elsewhere.
//
// This class deals only in raw JSON strings. The typed CRUD layer
// (ILogicGraphStorage) sits on top of this.
//
// LEGACY STORE (before the CTR rename, 2026-12-08): models written by earlier
// builds hold the same JSON under the old schema GUID in the old DataStorage
// element (Compat.LegacyNames). LoadRaw falls back to it when the model has no
// CTR store yet; the first SaveRaw writes the CTR store and deletes the old
// DataStorage, so a model converts on its first save and never holds both.
// The JSON itself is unchanged, so no other migration is needed.
//
// Ported from the original Logic Graph add-in's LogicGraphStorageManager;
// kept identical so the JSON written by the existing add-in can be read here
// without any migration.
// =============================================================================

using System;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using CTR.Core.Compat;
using CTR.Core.Schema;

namespace CTR.Core.Storage;

public static class ExtensibleStorageManager
{
    // -------------------------------------------------------------------------
    // Schema lifecycle
    // -------------------------------------------------------------------------

    /// <summary>Returns the existing schema or builds it. Idempotent.</summary>
    public static Autodesk.Revit.DB.ExtensibleStorage.Schema GetOrCreateSchema()
    {
        var schema = Autodesk.Revit.DB.ExtensibleStorage.Schema.Lookup(SchemaConstants.SchemaGuid);
        if (schema != null)
            return schema;

        var builder = new SchemaBuilder(SchemaConstants.SchemaGuid);
        builder.SetSchemaName(SchemaConstants.SchemaName);
        builder.SetReadAccessLevel(AccessLevel.Public);
        builder.SetWriteAccessLevel(AccessLevel.Public);
        builder.SetVendorId(SchemaConstants.VendorId);

        builder.AddSimpleField(SchemaConstants.FieldName, typeof(string));

        return builder.Finish();
    }

    // -------------------------------------------------------------------------
    // Read (no transaction required)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Reads the raw JSON blob from ExtensibleStorage — the CTR store, else the
    /// legacy store of a model not saved since the rename. Returns null if no
    /// schema, no DataStorage, or no entity has been written yet.
    /// </summary>
    public static string? LoadRaw(Document doc)
        => ReadStore(doc, SchemaConstants.SchemaGuid, SchemaConstants.DataStorageName)
        ?? ReadStore(doc, LegacyNames.LogicGraphSchemaGuid, LegacyNames.LogicGraphDataStorageName);

    /// <summary>True iff a DataStorage with our entity (CTR or legacy) exists in this document.</summary>
    public static bool HasData(Document doc) => LoadRaw(doc) != null;

    /// <summary>True while the model still holds only the legacy store (it converts on the next save).</summary>
    public static bool HasLegacyStoreOnly(Document doc)
        => ReadStore(doc, SchemaConstants.SchemaGuid, SchemaConstants.DataStorageName) == null
        && ReadStore(doc, LegacyNames.LogicGraphSchemaGuid, LegacyNames.LogicGraphDataStorageName) != null;

    // -------------------------------------------------------------------------
    // Write (transaction REQUIRED)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Writes the raw JSON blob to ExtensibleStorage. Creates the
    /// DataStorage element if it does not yet exist, and removes the legacy
    /// store once its data lives in the CTR one.
    /// MUST be called inside an active transaction.
    /// </summary>
    public static void SaveRaw(Document doc, string jsonData)
    {
        var schema = GetOrCreateSchema();

        var ds = FindDataStorage(doc, SchemaConstants.DataStorageName);
        if (ds == null)
        {
            ds = DataStorage.Create(doc);
            ds.Name = SchemaConstants.DataStorageName;
        }

        var entity = new Entity(schema);
        entity.Set<string>(SchemaConstants.FieldName, jsonData);
        ds.SetEntity(entity);

        var legacy = FindDataStorage(doc, LegacyNames.LogicGraphDataStorageName);
        if (legacy != null)
            doc.Delete(legacy.Id);
    }

    /// <summary>
    /// Removes the DataStorage element entirely (the legacy one too). Returns
    /// true if something was deleted. MUST be called inside an active transaction.
    /// </summary>
    public static bool Delete(Document doc)
    {
        bool deleted = false;
        foreach (string name in new[] { SchemaConstants.DataStorageName, LegacyNames.LogicGraphDataStorageName })
        {
            var ds = FindDataStorage(doc, name);
            if (ds == null) continue;
            doc.Delete(ds.Id);
            deleted = true;
        }
        return deleted;
    }

    // -------------------------------------------------------------------------
    // Internals
    // -------------------------------------------------------------------------

    private static string? ReadStore(Document doc, Guid schemaGuid, string dataStorageName)
    {
        var schema = Autodesk.Revit.DB.ExtensibleStorage.Schema.Lookup(schemaGuid);
        if (schema == null)
            return null;

        var ds = FindDataStorage(doc, dataStorageName);
        if (ds == null)
            return null;

        Entity entity = ds.GetEntity(schema);
        if (!entity.IsValid())
            return null;

        string json = entity.Get<string>(SchemaConstants.FieldName);
        return string.IsNullOrWhiteSpace(json) ? null : json;
    }

    private static DataStorage? FindDataStorage(Document doc, string name)
    {
        var collector = new FilteredElementCollector(doc).OfClass(typeof(DataStorage));
        foreach (DataStorage ds in collector)
        {
            if (ds.Name == name)
                return ds;
        }
        return null;
    }
}
