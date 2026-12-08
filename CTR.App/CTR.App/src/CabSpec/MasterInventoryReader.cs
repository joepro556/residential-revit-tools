// =============================================================================
// CTR.App — CabSpec: read a master family's parameters
// =============================================================================
// Opens a COPY of the master (so the master is never touched and a copy the
// user already has open in Revit doesn't block it), lists every family
// parameter — instance/type, data type, formula, the current type's value —
// and closes it. Feeds the OVERRIDES tab's "master value" hints and the
// REVIEW tab's check. Must run in an API context (the wizard is modal inside
// CabSpecCommand.Execute, so its handlers qualify).
// =============================================================================

using System.Globalization;
using System.IO;
using Autodesk.Revit.DB;
using RevitApp = Autodesk.Revit.ApplicationServices.Application;

namespace CTR.App.CabSpec;

public static class MasterInventoryReader
{
    private static readonly Dictionary<string, MasterInventory> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Cached per path + file stamp; a re-saved master is read again.</summary>
    public static MasterInventory Read(RevitApp app, string masterPath)
    {
        DateTime stamp;
        try { stamp = File.GetLastWriteTimeUtc(masterPath); }
        catch { stamp = DateTime.MinValue; }
        if (Cache.TryGetValue(masterPath, out var hit) && hit.Stamp == stamp && hit.Error == null) return hit;

        var inv = ReadCore(app, masterPath, stamp);
        Cache[masterPath] = inv;
        return inv;
    }

    private static MasterInventory ReadCore(RevitApp app, string masterPath, DateTime stamp)
    {
        if (!File.Exists(masterPath))
            return new MasterInventory { Path = masterPath, Stamp = stamp, Error = "The master family file was not found." };

        string? copy = null;
        Document? doc = null;
        try
        {
            copy = CopyToTemp(masterPath);
            doc  = app.OpenDocumentFile(copy);
            if (!doc.IsFamilyDocument)
                return new MasterInventory { Path = masterPath, Stamp = stamp, Error = "That file is not a family." };
            return Inventory(doc, masterPath, stamp);
        }
        catch (Exception ex)
        {
            return new MasterInventory { Path = masterPath, Stamp = stamp, Error = "Revit could not open the master: " + ex.Message };
        }
        finally
        {
            try { doc?.Close(false); } catch { }
            DeleteQuietly(copy);
        }
    }

    /// <summary>The parameters of an open family document (also used by the generator's log).</summary>
    public static MasterInventory Inventory(Document doc, string masterPath, DateTime stamp)
    {
        var fm = doc.FamilyManager;
        var inv = new MasterInventory
        {
            Path       = masterPath,
            Stamp      = stamp,
            FamilyName = Path.GetFileNameWithoutExtension(masterPath),
            Category   = SafeCategory(doc),
        };
        foreach (FamilyType t in fm.Types)
        {
            try { if (t != null) inv.TypeNames.Add(t.Name); } catch { }
        }
        FamilyType? current = null;
        try { current = fm.CurrentType; } catch { }

        foreach (FamilyParameter fp in fm.Parameters)
        {
            string name;
            try { name = fp.Definition.Name; } catch { continue; }
            if (inv.Params.ContainsKey(name)) continue;
            string? formula = null;
            try { if (fp.IsDeterminedByFormula) formula = fp.Formula; } catch { }
            inv.Params[name] = new MasterParam
            {
                Name        = name,
                IsInstance  = Try(() => fp.IsInstance),
                IsShared    = Try(() => fp.IsShared),
                IsReporting = Try(() => fp.IsReporting),
                Formula     = formula,
                DataType    = DataTypeLabel(fp),
                Value       = current == null ? null : FormatValue(current, fp),
            };
        }
        return inv;
    }

    public static string DataTypeLabel(FamilyParameter fp)
    {
        ForgeTypeId? dt = null;
        try { dt = fp.Definition.GetDataType(); } catch { }
        if (dt != null)
        {
            if (dt == SpecTypeId.Length)               return "Length";
            if (dt == SpecTypeId.Boolean.YesNo)        return "YesNo";
            if (dt == SpecTypeId.Int.Integer)          return "Integer";
            if (dt == SpecTypeId.String.Text)          return "Text";
            if (dt == SpecTypeId.Reference.Material)   return "Material";
            if (dt == SpecTypeId.Number)               return "Number";
        }
        return fp.StorageType switch
        {
            StorageType.Double  => "Number",
            StorageType.Integer => "Integer",
            StorageType.String  => "Text",
            _                   => "Other",
        };
    }

    public static string? FormatValue(FamilyType type, FamilyParameter fp)
    {
        try
        {
            if (!type.HasValue(fp)) return null;
            switch (fp.StorageType)
            {
                case StorageType.Double:
                    double d = type.AsDouble(fp) ?? 0;
                    return DataTypeLabel(fp) == "Length"
                        ? CabSpecPlanner.Num(d * 12) + "\""
                        : d.ToString("0.####", CultureInfo.InvariantCulture);
                case StorageType.Integer:
                    int i = type.AsInteger(fp) ?? 0;
                    return DataTypeLabel(fp) == "YesNo" ? (i != 0 ? "Yes" : "No") : i.ToString(CultureInfo.InvariantCulture);
                case StorageType.String:
                    return type.AsString(fp);
                case StorageType.ElementId:
                    var id = type.AsElementId(fp);
                    return id == null || id == ElementId.InvalidElementId ? null : $"#{id.Value}";
            }
        }
        catch { }
        return null;
    }

    internal static string CopyToTemp(string masterPath)
    {
        string dir = Path.Combine(Path.GetTempPath(), "CTR_CabSpec", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        string copy = Path.Combine(dir, Path.GetFileName(masterPath));
        File.Copy(masterPath, copy, overwrite: true);
        return copy;
    }

    internal static void DeleteQuietly(string? copy)
    {
        if (copy == null) return;
        try
        {
            var dir = Path.GetDirectoryName(copy);
            if (dir != null && Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch { /* temp — Windows cleans it up eventually */ }
    }

    private static string SafeCategory(Document doc)
    {
        try { return doc.OwnerFamily?.FamilyCategory?.Name ?? ""; } catch { return ""; }
    }

    private static bool Try(Func<bool> f)
    {
        try { return f(); } catch { return false; }
    }
}
