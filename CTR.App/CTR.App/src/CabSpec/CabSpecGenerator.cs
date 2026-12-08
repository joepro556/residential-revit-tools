// =============================================================================
// CTR.App — CabSpec generator (plan → .rfa with one type per size)
// =============================================================================
// Opens a temp COPY of the master, then:
//   1. configure — size parameters the master has as instance are made type
//      parameters (one family, many types needs them per type), and the shared
//      values (type layout, style, components, overrides) go on the current type;
//   2. one transaction PER SIZE — NewType copies the configured type, the size
//      values are set; a size Revit refuses (too narrow for its drawers, say) is
//      rolled back and reported while the others carry on;
//   3. the master's own types are deleted, the family is saved as
//      <FamilyName>.rfa (+ a type catalog .txt) and/or loaded into a project.
// The failure preprocessor deletes warnings and rolls back on any error —
// in a family document Revit "resolves" a part that can't regenerate by
// DELETING it, which must never be committed (see NestedParameterCopier).
// Log: %APPDATA%\CTR\Revit\CabSpec.log, overwritten per run.
// =============================================================================

using System.Globalization;
using System.IO;
using System.Text;
using Autodesk.Revit.DB;
using CTR.App.UI;
using RevitApp = Autodesk.Revit.ApplicationServices.Application;

namespace CTR.App.CabSpec;

public sealed class CabSpecResult
{
    public string?      Error        { get; set; }
    public string?      SavedPath    { get; set; }
    public string?      CatalogPath  { get; set; }
    public string?      LoadedInto   { get; set; }
    public string       FamilyName   { get; set; } = "";
    public List<string> TypesCreated { get; } = new();
    public List<string> TypesFailed  { get; } = new();
    public List<string> MadeType     { get; } = new();
    public List<string> Skipped      { get; } = new();
    public List<string> Notes        { get; } = new();
}

public static class CabSpecGenerator
{
    public static string LogPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "CTR", "Revit", "CabSpec.log");

    /// <summary>Where "Generate in Project" saves the family before loading it.</summary>
    public static string ProjectStagingFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "CTR", "Revit", "TempFams", "CabSpec");

    public static CabSpecResult Run(RevitApp app, GenerationPlan plan, CabSpecRequest req, Document? targetProject)
    {
        var log = new StringBuilder();
        log.AppendLine($"CT | Revit — CabSpec  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        log.AppendLine($"Master: {plan.MasterPath}");
        log.AppendLine($"Family: {plan.FamilyName}   output: {req.Output}   folder: {req.OutputFolder}   catalog: {req.TypeCatalog}");
        var result = new CabSpecResult { FamilyName = plan.FamilyName };
        try
        {
            RunCore(app, plan, req, targetProject, result, log);
        }
        catch (Exception ex)
        {
            result.Error ??= ex.Message;
            log.AppendLine("EXCEPTION: " + ex);
        }
        if (result.Error != null) log.AppendLine("ERROR: " + result.Error);
        WriteLog(log);
        return result;
    }

    private static void RunCore(RevitApp app, GenerationPlan plan, CabSpecRequest req, Document? targetProject,
                                CabSpecResult result, StringBuilder log)
    {
        if (plan.Errors.Count > 0) { result.Error = string.Join("\n", plan.Errors); return; }
        if (!File.Exists(plan.MasterPath)) { result.Error = $"The master family was not found:\n{plan.MasterPath}"; return; }
        if (req.Output == CabSpecOutput.Project && targetProject == null)
        {
            result.Error = "No open project to load the family into.";
            return;
        }

        string folder = req.Output == CabSpecOutput.Project ? ProjectStagingFolder : (req.OutputFolder ?? "");
        if (string.IsNullOrWhiteSpace(folder)) { result.Error = "Pick a folder for the family."; return; }
        Directory.CreateDirectory(folder);
        string outPath = Path.Combine(folder, plan.FamilyName + ".rfa");
        if (app.Documents.Cast<Document>().Any(d => SamePath(d.PathName, outPath)))
        {
            result.Error = $"{Path.GetFileName(outPath)} is open in Revit — close it and generate again.";
            return;
        }

        string? copy = null;
        Document? doc = null;
        try
        {
            copy = MasterInventoryReader.CopyToTemp(plan.MasterPath);
            doc  = app.OpenDocumentFile(copy);
            if (!doc.IsFamilyDocument) { result.Error = "The master is not a family file."; return; }
            var fm = doc.FamilyManager;

            // ---- check -------------------------------------------------------------
            var inv    = MasterInventoryReader.Inventory(doc, plan.MasterPath, File.GetLastWriteTimeUtc(plan.MasterPath));
            var checks = CabSpecPlanner.Check(plan, inv);
            log.AppendLine($"Master types: {string.Join(", ", inv.TypeNames)}   parameters: {inv.Params.Count}");
            foreach (var c in checks) log.AppendLine($"  {c.Value.Name} = {c.Value.Value}  [{c.Value.Source}] -> {c.Status}: {c.Note}");
            var blocking = checks.Where(c => c.Blocking).ToList();
            if (blocking.Count > 0)
            {
                result.Error = "The master can't take these values, so nothing was generated:\n"
                             + string.Join("\n", blocking.Select(c => $"• {c.Value.Name}: {c.Note}"));
                return;
            }
            foreach (var c in checks.Where(c => c.Status is CheckStatus.MissingOptional or CheckStatus.Formula or CheckStatus.Reporting))
                result.Skipped.Add($"{c.Value.Name}: {c.Note}");
            var settable = new HashSet<string>(
                checks.Where(c => c.Status is CheckStatus.Ok or CheckStatus.BecomesType or CheckStatus.InstanceDefault)
                      .Select(c => c.Value.Name), StringComparer.Ordinal);

            var originalTypes = new List<string>(inv.TypeNames);

            // ---- 1. configure ------------------------------------------------------
            log.AppendLine("CONFIGURE");
            var gate = new FailureGate();
            using (var t = Start(doc, "CabSpec — configure", gate))
            {
                EnsureType(doc, fm, plan.FamilyName, log);
                foreach (var c in checks.Where(c => c.Status == CheckStatus.BecomesType))
                {
                    var fp = Find(fm, c.Value.Name);
                    if (fp == null) continue;
                    try
                    {
                        fm.MakeType(fp);
                        result.MadeType.Add(c.Value.Name);
                        log.AppendLine($"  {c.Value.Name}: made a type parameter");
                    }
                    catch (Exception ex)
                    {
                        result.Error = $"{c.Value.Name} is an instance parameter in the master and could not be made a type "
                                     + $"parameter ({ex.Message}), so its sizes can't live in separate types.";
                        t.RollBack();
                        return;
                    }
                }
                foreach (var v in plan.Shared.Where(v => settable.Contains(v.Name)))
                    SetValue(doc, fm, v, result, log);
                if (!Commit(t, gate, log, out var why))
                {
                    result.Error = "Revit could not regenerate the family with these settings, so nothing was generated:\n" + why;
                    return;
                }
            }

            // ---- 2. one type per size ---------------------------------------------
            log.AppendLine("TYPES");
            foreach (var pt in plan.Types)
            {
                gate = new FailureGate();
                using var t = Start(doc, "CabSpec — " + pt.Name, gate);
                try
                {
                    var existing = fm.Types.Cast<FamilyType>().FirstOrDefault(x => x != null && x.Name == pt.Name);
                    fm.CurrentType = existing ?? fm.NewType(pt.Name);
                    // NewType copies the configured type; a master type reused by name was never configured.
                    if (existing != null)
                        foreach (var v in plan.Shared.Where(v => settable.Contains(v.Name)))
                            SetValue(doc, fm, v, result, log);
                    foreach (var v in pt.Values.Where(v => settable.Contains(v.Name)))
                        SetValue(doc, fm, v, result, log);
                }
                catch (Exception ex)
                {
                    if (t.GetStatus() == TransactionStatus.Started) t.RollBack();
                    result.TypesFailed.Add($"{pt.Name}: {ex.Message}");
                    log.AppendLine($"  {pt.Name}: FAILED {ex.Message}");
                    continue;
                }
                if (Commit(t, gate, log, out var why))
                {
                    result.TypesCreated.Add(pt.Name);
                    log.AppendLine($"  {pt.Name}: ok");
                }
                else
                {
                    result.TypesFailed.Add($"{pt.Name}: {why}");
                    log.AppendLine($"  {pt.Name}: ROLLED BACK {why}");
                }
            }
            if (result.TypesCreated.Count == 0)
            {
                result.Error = "Revit refused every size, so nothing was generated:\n"
                             + string.Join("\n", result.TypesFailed.Select(f => "• " + f));
                return;
            }

            // ---- 3. tidy: drop the master's own types ------------------------------
            gate = new FailureGate();
            using (var t = Start(doc, "CabSpec — tidy", gate))
            {
                var keep = new HashSet<string>(result.TypesCreated, StringComparer.Ordinal);
                foreach (var name in originalTypes.Where(n => !keep.Contains(n)))
                {
                    try
                    {
                        var type = fm.Types.Cast<FamilyType>().FirstOrDefault(x => x != null && x.Name == name);
                        if (type == null) continue;
                        fm.CurrentType = type;
                        fm.DeleteCurrentType();
                        log.AppendLine($"  master type \"{name}\" deleted");
                    }
                    catch (Exception ex) { result.Notes.Add($"The master's type \"{name}\" could not be removed ({ex.Message})."); }
                }
                try
                {
                    var first = fm.Types.Cast<FamilyType>().FirstOrDefault(x => x != null && x.Name == result.TypesCreated[0]);
                    if (first != null) fm.CurrentType = first;
                }
                catch { }
                if (!Commit(t, gate, log, out var why))
                    result.Notes.Add("The master's own types were kept (" + why + ").");
            }

            // ---- 4. save, catalog, load -------------------------------------------
            try
            {
                doc.SaveAs(outPath, new SaveAsOptions { OverwriteExistingFile = true, MaximumBackups = 1 });
            }
            catch (Exception ex)
            {
                result.Error = $"Saving {Path.GetFileName(outPath)} failed: {ex.Message}";
                return;
            }
            result.SavedPath = outPath;
            log.AppendLine("SAVED " + outPath);

            if (req.TypeCatalog && req.Output == CabSpecOutput.LoadableFamily)
            {
                try
                {
                    result.CatalogPath = WriteTypeCatalog(doc, outPath, plan, req, result, log);
                }
                catch (Exception ex) { result.Notes.Add("The type catalog could not be written: " + ex.Message); }
            }
            else
            {
                // A stale catalog beside a re-generated family would offer types that no longer exist.
                string stale = Path.ChangeExtension(outPath, ".txt");
                if (req.Output == CabSpecOutput.Project && File.Exists(stale)) { try { File.Delete(stale); } catch { } }
            }

            if (req.Output == CabSpecOutput.Project && targetProject != null)
            {
                try
                {
                    var fam = doc.LoadFamily(targetProject, new OverwriteFamilyLoadOptions());
                    result.LoadedInto = targetProject.Title;
                    log.AppendLine($"LOADED into {targetProject.Title}: {(fam != null ? fam.Name : "(no family returned)")}");
                }
                catch (Exception ex)
                {
                    result.Error = $"The family was built ({outPath}) but loading it into {targetProject.Title} failed: {ex.Message}";
                }
            }
        }
        finally
        {
            try { doc?.Close(false); } catch { }
            MasterInventoryReader.DeleteQuietly(copy);
        }
    }

    // -------------------------------------------------------------------------
    // Values
    // -------------------------------------------------------------------------

    private static FamilyParameter? Find(FamilyManager fm, string name)
    {
        try { return fm.get_Parameter(name); } catch { }
        foreach (FamilyParameter fp in fm.Parameters)
        {
            try { if (fp.Definition.Name == name) return fp; } catch { }
        }
        return null;
    }

    private static void EnsureType(Document doc, FamilyManager fm, string name, StringBuilder log)
    {
        bool has = false;
        try { has = fm.Types.Cast<FamilyType>().Any(t => t != null) || fm.CurrentType != null; } catch { }
        if (has) return;
        // A family with NO types has CurrentType null and fm.Set stores nothing (2026-10-14).
        var type = fm.NewType(name + " (master)");
        fm.CurrentType = type;
        log.AppendLine("  master had no types: created one to hold the values");
    }

    private static void SetValue(Document doc, FamilyManager fm, PlannedValue v, CabSpecResult result, StringBuilder log)
    {
        var fp = Find(fm, v.Name);
        if (fp == null) return;
        try
        {
            if (fp.IsDeterminedByFormula || fp.IsReporting) return;
            string text = v.Value.Trim();
            string kind = MasterInventoryReader.DataTypeLabel(fp);
            switch (fp.StorageType)
            {
                case StorageType.Double:
                    double d = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
                    fm.Set(fp, kind == "Length" ? d / 12.0 : d);
                    break;
                case StorageType.Integer:
                    fm.Set(fp, kind == "YesNo" ? (IsYes(text) ? 1 : 0)
                                               : int.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture));
                    break;
                case StorageType.String:
                    fm.Set(fp, text);
                    break;
                case StorageType.ElementId when kind == "Material":
                    var mat = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>()
                        .FirstOrDefault(m => string.Equals(m.Name, text, StringComparison.OrdinalIgnoreCase));
                    if (mat == null) { result.Skipped.Add($"{v.Name}: no material \"{text}\" in the master"); return; }
                    fm.Set(fp, mat.Id);
                    break;
                default:
                    result.Skipped.Add($"{v.Name}: this kind of parameter can't be set by CabSpec");
                    return;
            }
            string? back = fm.CurrentType == null ? null : MasterInventoryReader.FormatValue(fm.CurrentType, fp);
            log.AppendLine($"    {v.Name} = {text} -> reads {back}");
        }
        catch (Exception ex)
        {
            result.Skipped.Add($"{v.Name}: not set ({ex.Message})");
            log.AppendLine($"    {v.Name} = {v.Value} -> NOT SET {ex.Message}");
        }
    }

    private static bool IsYes(string s) =>
        s == "1" || s.Equals("yes", StringComparison.OrdinalIgnoreCase) || s.Equals("true", StringComparison.OrdinalIgnoreCase);

    // -------------------------------------------------------------------------
    // Type catalog
    // -------------------------------------------------------------------------

    private static string? WriteTypeCatalog(Document doc, string rfaPath, GenerationPlan plan, CabSpecRequest req,
                                            CabSpecResult result, StringBuilder log)
    {
        var fm = doc.FamilyManager;
        var columns = new List<FamilyParameter>();
        foreach (var name in plan.AllNames.Select(v => v.Name).Distinct().Where(req.CatalogParams.Contains))
        {
            var fp = Find(fm, name);
            if (fp == null) continue;
            if (fp.IsInstance) { result.Notes.Add($"{name} is an instance parameter, so it is not in the type catalog."); continue; }
            if (fp.StorageType == StorageType.ElementId) continue;
            columns.Add(fp);
        }
        if (columns.Count == 0) { result.Notes.Add("No type parameters were picked for the type catalog, so none was written."); return null; }

        var sb = new StringBuilder();
        sb.Append(',').AppendLine(string.Join(",", columns.Select(fp =>
            fp.Definition.Name + (MasterInventoryReader.DataTypeLabel(fp) == "Length" ? "##LENGTH##INCHES" : "##OTHER##"))));
        foreach (var name in result.TypesCreated)
        {
            var type = fm.Types.Cast<FamilyType>().FirstOrDefault(t => t != null && t.Name == name);
            if (type == null) continue;
            var cells = new List<string> { Csv(name) };
            foreach (var fp in columns) cells.Add(Csv(CatalogValue(type, fp)));
            sb.AppendLine(string.Join(",", cells));
        }
        string path = Path.ChangeExtension(rfaPath, ".txt");
        // UTF-16 LE with BOM — what Revit's own Export Family Types writes.
        File.WriteAllText(path, sb.ToString(), new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
        log.AppendLine("CATALOG " + path + " columns: " + string.Join(", ", columns.Select(c => c.Definition.Name)));
        return path;
    }

    private static string CatalogValue(FamilyType type, FamilyParameter fp)
    {
        try
        {
            if (!type.HasValue(fp)) return "";
            return fp.StorageType switch
            {
                StorageType.Double  => MasterInventoryReader.DataTypeLabel(fp) == "Length"
                                       ? CabSpecPlanner.Num((type.AsDouble(fp) ?? 0) * 12)
                                       : (type.AsDouble(fp) ?? 0).ToString("0.####", CultureInfo.InvariantCulture),
                StorageType.Integer => (type.AsInteger(fp) ?? 0).ToString(CultureInfo.InvariantCulture),
                StorageType.String  => type.AsString(fp) ?? "",
                _                   => "",
            };
        }
        catch { return ""; }
    }

    private static string Csv(string s) =>
        s.IndexOfAny(new[] { ',', '"' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    // -------------------------------------------------------------------------
    // Transactions
    // -------------------------------------------------------------------------

    private static Transaction Start(Document doc, string name, FailureGate gate)
    {
        var t = new Transaction(doc, name);
        var fho = t.GetFailureHandlingOptions();
        fho.SetFailuresPreprocessor(gate);
        fho.SetClearAfterRollback(true);
        fho.SetForcedModalHandling(false);
        t.SetFailureHandlingOptions(fho);
        t.Start();
        return t;
    }

    private static bool Commit(Transaction t, FailureGate gate, StringBuilder log, out string why)
    {
        why = "";
        TransactionStatus status;
        try { status = t.Commit(); }
        catch (Exception ex)
        {
            if (t.GetStatus() == TransactionStatus.Started) t.RollBack();
            why = ex.Message;
            log.AppendLine("  commit threw: " + ex.Message);
            return false;
        }
        if (status == TransactionStatus.Committed) return true;
        var errors = gate.Errors.Distinct().ToList();
        why = errors.Count > 0 ? string.Join("; ", errors) : "Revit refused the change (" + status + ")";
        log.AppendLine("  commit -> " + status + (errors.Count > 0 ? ": " + why : ""));
        return false;
    }

    /// <summary>Warnings are deleted; any error rolls the transaction back instead of letting Revit delete parts.</summary>
    private sealed class FailureGate : IFailuresPreprocessor
    {
        public List<string> Errors { get; } = new();

        public FailureProcessingResult PreprocessFailures(FailuresAccessor accessor)
        {
            bool error = false;
            foreach (var f in accessor.GetFailureMessages())
            {
                FailureSeverity severity;
                try { severity = f.GetSeverity(); } catch { continue; }
                if (severity == FailureSeverity.Warning)
                {
                    try { accessor.DeleteWarning(f); } catch { }
                    continue;
                }
                if (severity != FailureSeverity.Error && severity != FailureSeverity.DocumentCorruption) continue;
                error = true;
                try { Errors.Add(f.GetDescriptionText()); } catch { Errors.Add("(unreadable failure)"); }
            }
            return error ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }

    // -------------------------------------------------------------------------

    private static bool SamePath(string? a, string b)
    {
        if (string.IsNullOrEmpty(a)) return false;
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    private static void WriteLog(StringBuilder log)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.WriteAllText(LogPath, log.ToString(), new UTF8Encoding(false));
        }
        catch { /* not worth failing over */ }
    }
}
