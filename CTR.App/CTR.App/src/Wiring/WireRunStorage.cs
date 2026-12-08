// =============================================================================
// CTR.App — A wiring run's identity (3D Wiring)
// =============================================================================
// Every conduit piece and bend that 3D Wiring (or Draw from Lines) creates
// carries the run it belongs to in extensible storage (one JSON field, like
// Wall Trim), so a re-run knows which pieces to replace and which to keep:
//
//   circuit / label / panel   the circuit it belongs to
//   kind                      Device | Homerun
//   from / to                 element ids of the device (and device or panel) at its ends
//   route                     how it runs (In wall, Above ceiling, …, Drawn)
//   manual                    drawn from lines — kept when 3D Wiring runs again
//                             (Wire.Edited on the pieces has the last word, see ConduitBuilder)
//
// Earlier builds stored the route's points here for their own editing tools;
// those fields are simply ignored now.
// =============================================================================

using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.ExtensibleStorage;
using CTR.Core.Storage;

namespace CTR.App.Wiring;

internal sealed class WireRunRecord
{
    public long   CircuitId { get; set; }
    public string Circuit   { get; set; } = "";
    public string Panel     { get; set; } = "";
    public string Kind      { get; set; } = "Device";
    public long   From      { get; set; }
    public long   To        { get; set; }
    public string FromName  { get; set; } = "";
    public string ToName    { get; set; } = "";
    public string Route     { get; set; } = "";
    public bool   Manual    { get; set; }

    /// <summary>The same homerun / run (circuit + ends, either direction).</summary>
    public bool SameRun(long circuitId, string kind, long from, long to)
        => CircuitId == circuitId
        && Kind == kind
        && ((From == from && To == to) || (From == to && To == from));

    /// <summary>A key shared by every piece of one run.</summary>
    public (long, string, long, long) Key => (CircuitId, Kind, Math.Min(From, To), Math.Max(From, To));
}

internal static class WireRunStorage
{
    /// <summary>New since the CTR rename (2026-12-08); runs drawn before it carry
    /// Compat.LegacyNames.WireRunSchemaGuid, read by <see cref="Load"/> and dropped by <see cref="Save"/>.</summary>
    public static readonly Guid SchemaGuid = new("816870cd-e057-4490-9d46-e3c9a02d0c32");

    /// <summary>True when the CTR or the legacy schema is loaded — i.e. some open model may hold runs.</summary>
    public static bool AnySchemaLoaded
        => Schema.Lookup(SchemaGuid) != null || CTR.Core.Compat.LegacyStorage.IsLoaded(CTR.Core.Compat.LegacyNames.WireRunSchemaGuid);
    private const string SchemaName = "CTRWireRun";
    private const string Field      = "Json";

    private static Schema GetOrCreateSchema()
    {
        var schema = Schema.Lookup(SchemaGuid);
        if (schema != null) return schema;

        var b = new SchemaBuilder(SchemaGuid);
        b.SetSchemaName(SchemaName);
        b.SetReadAccessLevel(AccessLevel.Public);
        b.SetWriteAccessLevel(AccessLevel.Public);
        b.SetVendorId(CTR.Core.Schema.SchemaConstants.VendorId);
        b.AddSimpleField(Field, typeof(string));
        return b.Finish();
    }

    public static void Save(Element el, WireRunRecord r)
    {
        var entity = new Entity(GetOrCreateSchema());
        entity.Set(Field, ToJson(r));
        el.SetEntity(entity);
        CTR.Core.Compat.LegacyStorage.Delete(el, CTR.Core.Compat.LegacyNames.WireRunSchemaGuid);
    }

    public static WireRunRecord? Load(Element el)
    {
        try
        {
            string? json = null;
            var schema = Schema.Lookup(SchemaGuid);
            if (schema != null)
            {
                var entity = el.GetEntity(schema);
                if (entity != null && entity.IsValid()) json = entity.Get<string>(Field);
            }
            if (string.IsNullOrEmpty(json))
                json = CTR.Core.Compat.LegacyStorage.ReadString(el, CTR.Core.Compat.LegacyNames.WireRunSchemaGuid, Field);
            return string.IsNullOrEmpty(json) ? null : FromJson(json);
        }
        catch
        {
            return null;
        }
    }

    private static string ToJson(WireRunRecord r) => new JsonObject
    {
        ["v"]        = 2,
        ["circuit"]  = r.CircuitId,
        ["label"]    = r.Circuit,
        ["panel"]    = r.Panel,
        ["kind"]     = r.Kind,
        ["from"]     = r.From,
        ["to"]       = r.To,
        ["fromName"] = r.FromName,
        ["toName"]   = r.ToName,
        ["route"]    = r.Route,
        ["manual"]   = r.Manual,
    }.ToCompactJson();

    private static WireRunRecord? FromJson(string json)
    {
        if (JsonNode.Parse(json) is not JsonObject o) return null;
        return new WireRunRecord
        {
            CircuitId = o["circuit"]?.GetValue<long>() ?? 0,
            Circuit   = o["label"]?.GetValue<string>() ?? "",
            Panel     = o["panel"]?.GetValue<string>() ?? "",
            Kind      = o["kind"]?.GetValue<string>() ?? "Device",
            From      = o["from"]?.GetValue<long>() ?? 0,
            To        = o["to"]?.GetValue<long>() ?? 0,
            FromName  = o["fromName"]?.GetValue<string>() ?? "",
            ToName    = o["toName"]?.GetValue<string>() ?? "",
            Route     = o["route"]?.GetValue<string>() ?? "",
            Manual    = o["manual"]?.GetValue<bool>() ?? false,
        };
    }
}
