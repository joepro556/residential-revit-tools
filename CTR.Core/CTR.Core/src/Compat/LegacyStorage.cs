// =============================================================================
// CTR.Core — reading ExtensibleStorage written under the legacy schemas
// =============================================================================
// The old schemas (LegacyNames.*SchemaGuid) each hold one string field. Revit
// only knows a schema while a document that contains it is open, so a null
// Schema.Lookup simply means "nothing legacy to read".
// =============================================================================

using System;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;

namespace CTR.Core.Compat;

public static class LegacyStorage
{
    /// <summary>True when the legacy schema is loaded (some open document holds it).</summary>
    public static bool IsLoaded(Guid legacySchemaGuid)
        => Autodesk.Revit.DB.ExtensibleStorage.Schema.Lookup(legacySchemaGuid) != null;

    /// <summary>The string field of the element's legacy entity, or null when it has none.</summary>
    public static string? ReadString(Element el, Guid legacySchemaGuid, string field)
    {
        try
        {
            var schema = Autodesk.Revit.DB.ExtensibleStorage.Schema.Lookup(legacySchemaGuid);
            if (schema == null || schema.GetField(field) == null) return null;
            Entity entity = el.GetEntity(schema);
            if (entity == null || !entity.IsValid()) return null;
            string value = entity.Get<string>(field);
            return string.IsNullOrEmpty(value) ? null : value;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Removes the element's legacy entity (inside a transaction). True when one was removed.</summary>
    public static bool Delete(Element el, Guid legacySchemaGuid)
    {
        try
        {
            var schema = Autodesk.Revit.DB.ExtensibleStorage.Schema.Lookup(legacySchemaGuid);
            if (schema == null) return false;
            Entity entity = el.GetEntity(schema);
            if (entity == null || !entity.IsValid()) return false;
            return el.DeleteEntity(schema);
        }
        catch
        {
            return false;
        }
    }
}
