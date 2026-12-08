// =============================================================================
// CTR.App — Nested Parameter Copier
// =============================================================================
// The write side of Parameter Copy. Given the parameters the user chose from
// a nested family (NestedParameterReader output), it
//
//   1. widens the set to every parameter the chosen formulas reference (a
//      formula only parses when each name it uses exists in the parent);
//   2. reads the values the nested elements ACTUALLY carry in the parent (the
//      nested family's own file holds defaults, usually 0) — the snapshot;
//   3. OPTIONALLY clears those parameters' formulas inside the NESTED family
//      and reloads it — Revit refuses to link a nested parameter that is
//      driven by a formula, so when the user wants the link ("Priority: Map")
//      the formula has to move up: it is dropped from the nested family and
//      recreated on the parent parameter, which then drives the nested one
//      through the association. The reload KEEPS the nested types' values
//      (overwriteParameterValues = false): overwriting them would push the
//      file's defaults into the parent and break nested geometry before the
//      parent transaction even starts (field, 2026-10-14). Runs OUTSIDE the
//      parent transaction (LoadFamily is not allowed inside one);
//   4. in ONE parent transaction creates the parameters (reusing same-named
//      ones of the same data type), makes a family type when the family has
//      none (FamilyManager.Set needs a CurrentType; a fresh family has no
//      types and every value would silently stay 0), copies the snapshot
//      values into every parent type, writes the snapshot back onto any nested element that
//      lost it, sets the formulas, and associates each nested element's
//      matching parameter to the parent parameter.
//
// Steps 3 and 4 sit in one TransactionGroup so the whole copy is one undo
// step and a refused parent transaction also undoes the nested reload. The
// parent transaction's failure preprocessor ROLLS BACK on any error-severity
// failure: in a family document Revit "automatically resolves" a nested part
// that cannot regenerate by DELETING it (elements, instances, whole types) —
// the broken families the field reported — so an error must never commit.
//
// Nothing is ever deleted by this code. A parameter that already exists in
// the parent with a DIFFERENT data type is reported and left alone. A parent
// parameter that already carries its own formula keeps it. Every decision is
// written to %APPDATA%\CTR\Revit\ParameterCopy.log (overwritten per run).
// =============================================================================

using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using CTR.App.Casework;
using RevitExceptions = Autodesk.Revit.Exceptions;

namespace CTR.App.FamilyParams;

public sealed class ParameterCopyRequest
{
    public required Family                        Nested          { get; init; }
    public required IReadOnlyList<NestedParamInfo> All            { get; init; }
    public required IReadOnlyList<NestedParamInfo> Chosen         { get; init; }
    public bool IncludeFormulas    { get; init; } = true;
    public bool MapParameters      { get; init; } = true;
    /// <summary>Priority = Map: a nested formula is cleared so the link can be
    /// made (the formula lives on in the parent). False = Priority = Formula:
    /// the nested formula stays and that parameter is simply not linked.</summary>
    public bool MapWinsOverFormula { get; init; } = true;
}

public sealed class ParameterCopyResult
{
    public int Created               { get; set; }
    public int Reused                { get; set; }
    public int DependenciesAdded     { get; set; }
    /// <summary>Parent parameters that received a value (counted per parameter, not per type).</summary>
    public int ValuesSet             { get; set; }
    /// <summary>Nested element parameters written back to their snapshot value.</summary>
    public int NestedValuesRestored  { get; set; }
    public int FormulasSet           { get; set; }
    public int NestedFormulasCleared { get; set; }
    public int Linked                { get; set; }
    public int AlreadyLinked         { get; set; }
    /// <summary>Linked nested parameters that read the parent's value after the commit.</summary>
    public int Verified              { get; set; }
    public int VerifyMismatches      { get; set; }
    public List<string> Skipped { get; } = new();
    public List<string> Notes   { get; } = new();
    public string? Error   { get; set; }
    public string? LogPath { get; set; }
    /// <summary>Name of the family type created because the family had none.</summary>
    public string? TypeCreated { get; set; }

    /// <summary>Parameters now present in the parent out of the ones asked for.</summary>
    public int Copied => Created + Reused;

    public string Summary()
    {
        var lines = new List<string>
        {
            $"Parameters created: {Created}",
            $"Already in the parent (reused): {Reused}",
        };
        if (DependenciesAdded > 0)    lines.Add($"Added because a formula needs them: {DependenciesAdded}");
        if (TypeCreated != null)      lines.Add($"Family type created (the family had none): \"{TypeCreated}\"");
        lines.Add($"Values copied from the placed nested elements: {ValuesSet}");
        if (NestedValuesRestored > 0) lines.Add($"Nested values written back: {NestedValuesRestored}");
        lines.Add($"Formulas set: {FormulasSet}");
        if (NestedFormulasCleared > 0) lines.Add($"Formulas moved out of the nested family: {NestedFormulasCleared}");
        lines.Add($"Nested parameters linked: {Linked}" + (AlreadyLinked > 0 ? $" (already linked: {AlreadyLinked})" : string.Empty));
        if (Verified + VerifyMismatches > 0)
        {
            lines.Add(VerifyMismatches == 0
                ? $"Checked after linking: all {Verified} nested value(s) read the parent's value"
                : $"Checked after linking: {Verified} nested value(s) match, {VerifyMismatches} DO NOT (see the notes)");
        }
        return string.Join("\n", lines);
    }
}

public static class NestedParameterCopier
{
    public const string TransactionName = "CT | Revit — Parameter Copy";

    public static string LogPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "CTR", "Revit", "ParameterCopy.log");

    public static ParameterCopyResult Run(Document parentDoc, ParameterCopyRequest request)
    {
        var result = new ParameterCopyResult();
        var log    = new Log();
        log.Line($"CT | Revit — Parameter Copy  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        try
        {
            RunCore(parentDoc, request, result, log);
        }
        catch (Exception ex)
        {
            result.Error = ex.Message;
            log.Line("EXCEPTION: " + ex);
        }
        finally
        {
            log.Line(string.Empty);
            log.Line("RESULT");
            foreach (var l in result.Summary().Split('\n')) log.Line("  " + l);
            foreach (var s in result.Skipped) log.Line("  skipped: " + s);
            foreach (var n in result.Notes)   log.Line("  note: " + n);
            if (result.Error != null)         log.Line("  ERROR: " + result.Error);
            result.LogPath = log.Save();
        }
        return result;
    }

    private static void RunCore(Document parentDoc, ParameterCopyRequest request, ParameterCopyResult result, Log log)
    {
        if (!parentDoc.IsFamilyDocument)
        {
            result.Error = "The active document is not a family.";
            return;
        }

        var needed = Closure(request, result);
        if (needed.Count == 0)
        {
            result.Error = "No parameters chosen.";
            return;
        }

        var fm        = parentDoc.FamilyManager;
        var instances = NestedInstances(parentDoc, request.Nested.Id);

        log.Line($"Parent family: {parentDoc.Title}");
        log.Line($"Nested family: {request.Nested.Name}  ({instances.Count} placed instance(s))");
        log.Line($"Options: include formulas = {request.IncludeFormulas}, map = {request.MapParameters}, map wins over formula = {request.MapWinsOverFormula}");
        try
        {
            log.Line("Parent types: " + string.Join(", ", fm.Types.Cast<FamilyType>().Select(t => "\"" + t.Name + "\"")));
        }
        catch { }
        log.Line("Requested: " + string.Join(", ", needed.Select(p => p.Name)));

        // ---- plan: which parent parameter each nested one maps onto ----------
        var plan = new List<PlanItem>();
        foreach (var p in needed)
        {
            var existing = FindExisting(fm, p);
            if (existing != null && !SameType(existing.Definition.GetDataType(), p.DataType))
            {
                string have = TypeLabel(existing.Definition.GetDataType());
                string want = TypeLabel(p.DataType);
                result.Skipped.Add($"{p.Name} — already in the parent as {have}, the nested one is {want}; left alone, not linked.");
                continue;
            }
            plan.Add(new PlanItem(p, existing));
        }
        if (plan.Count == 0) return;

        // ---- snapshot the values the nested elements ACTUALLY have in the
        //      parent, before anything changes. The nested family's own file is
        //      the wrong source: its instance parameters sit at their defaults
        //      (usually 0) and its current type may not be the one placed here.
        //      Linking pushes the parent value onto the nested element, so the
        //      parent must start from the placed values or they are lost.
        SnapshotPlacedValues(plan, instances, result, log);

        bool willLink = request.MapParameters && instances.Count > 0;

        // One group around the nested reload and the parent transaction: one
        // undo step, and a refused parent transaction undoes the reload too.
        using var group = new TransactionGroup(parentDoc, TransactionName);
        bool grouped = StartGroup(group, log);
        try
        {
            // ---- phase 1: move formulas out of the nested family when the link must win
            if (willLink && request.IncludeFormulas && request.MapWinsOverFormula)
            {
                var toClear = plan.Where(i => i.Info.HasFormula && !i.Info.IsReporting)
                                  .Select(i => i.Info.Name)
                                  .ToList();
                if (toClear.Count > 0)
                {
                    log.Line(string.Empty);
                    log.Line("PHASE 1 — clear formulas in the nested family: " + string.Join(", ", toClear));
                    bool ok = ClearNestedFormulas(parentDoc, request.Nested, toClear, result, log, out var failure);
                    if (!ok && grouped && failure is RevitExceptions.InvalidOperationException)
                    {
                        // Belt and braces: should EditFamily/LoadFamily refuse to
                        // run inside a transaction group, do phase 1 outside it.
                        log.Line($"  phase 1 refused inside the transaction group ({failure.Message}); retrying outside it");
                        group.RollBack();
                        grouped = false;
                        ok = ClearNestedFormulas(parentDoc, request.Nested, toClear, result, log, out failure);
                    }
                    if (!ok)
                        result.Notes.Add($"Moving formulas out of the nested family failed: {failure?.Message}. Formula-driven parameters stay unlinked.");
                }
            }
            else if (willLink && request.IncludeFormulas && plan.Any(i => i.Info.HasFormula))
            {
                result.Notes.Add("Priority is Formula: nested parameters that carry a formula keep it and are not linked.");
            }
            else if (willLink && !request.IncludeFormulas && plan.Any(i => i.Info.HasFormula))
            {
                result.Notes.Add("Formulas are not included, so nested parameters that carry a formula keep it and are not linked.");
            }

            // ---- phase 2: the parent transaction ------------------------------
            log.Line(string.Empty);
            log.Line("PHASE 2 — parent transaction");
            var gate = new FailureGate();
            using (var t = new Transaction(parentDoc, TransactionName))
            {
                var fho = t.GetFailureHandlingOptions();
                fho.SetFailuresPreprocessor(gate);
                fho.SetClearAfterRollback(true);
                t.SetFailureHandlingOptions(fho);
                t.Start();
                try
                {
                    CreateParameters(parentDoc, fm, plan, result, log);
                    EnsureType(parentDoc, fm, result, log);
                    CopyValues(fm, plan, result, log);
                    RestoreNestedValues(plan, instances, result, log);
                    if (request.IncludeFormulas) SetFormulas(fm, plan, result, log);
                    if (willLink) Link(fm, plan, instances, result, log);

                    var status = t.Commit();
                    if (status != TransactionStatus.Committed)
                    {
                        var errors = gate.Errors.Distinct().ToList();
                        result.Error = errors.Count > 0
                            ? "Revit could not regenerate the family with these values, so nothing was changed:\n"
                              + string.Join("\n", errors.Select(e => "• " + e))
                            : "Revit refused to commit the changes; nothing was changed.";
                        if (!grouped && result.NestedFormulasCleared > 0)
                            result.Error += "\nThe nested family's formulas had already been moved out — one Undo restores them.";
                        log.Line($"  COMMIT -> {status}");
                        foreach (var e in errors) log.Line("  failure: " + e);
                        if (grouped) group.RollBack();
                        return;
                    }
                    log.Line("  committed");
                }
                catch
                {
                    if (t.GetStatus() == TransactionStatus.Started) t.RollBack();
                    throw;
                }
            }
            if (grouped) group.Assimilate();
        }
        catch
        {
            if (grouped && group.GetStatus() == TransactionStatus.Started) group.RollBack();
            throw;
        }

        if (willLink) Verify(fm, plan, instances, result, log);
    }

    private static bool StartGroup(TransactionGroup group, Log log)
    {
        try
        {
            group.Start();
            return true;
        }
        catch (Exception ex)
        {
            log.Line($"transaction group could not start ({ex.Message}); running without one");
            return false;
        }
    }

    // -------------------------------------------------------------------------
    // Closure: chosen + what their formulas reference
    // -------------------------------------------------------------------------

    private static List<NestedParamInfo> Closure(ParameterCopyRequest request, ParameterCopyResult result)
    {
        var byName  = request.All.GroupBy(p => p.Name).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var ordered = new List<NestedParamInfo>();
        var seen    = new HashSet<string>(StringComparer.Ordinal);
        var queue   = new Queue<(NestedParamInfo p, bool dep)>(request.Chosen.Select(p => (p, false)));

        while (queue.Count > 0)
        {
            var (p, dep) = queue.Dequeue();
            if (!seen.Add(p.Name)) continue;
            ordered.Add(p);
            if (dep)
            {
                result.DependenciesAdded++;
                result.Notes.Add($"{p.Name} was added because a copied formula uses it.");
            }

            if (!request.IncludeFormulas || !p.HasFormula) continue;
            foreach (var name in ReferencedNames(p.Formula!, byName.Keys))
            {
                if (name == p.Name || seen.Contains(name)) continue;
                queue.Enqueue((byName[name], true));
            }
        }
        return ordered;
    }

    /// <summary>
    /// Parameter names used by <paramref name="formula"/>. Longest names are
    /// matched first and blanked, so "Width" is not reported when the formula
    /// only uses "Width 2".
    /// </summary>
    internal static List<string> ReferencedNames(string formula, IEnumerable<string> candidates)
    {
        var found = new List<string>();
        string work = formula;
        foreach (var name in candidates.OrderByDescending(n => n.Length).ThenBy(n => n, StringComparer.Ordinal))
        {
            if (name.Length == 0) continue;
            var rx = new Regex(@"(?<![\w.])" + Regex.Escape(name) + @"(?![\w.])");
            if (!rx.IsMatch(work)) continue;
            found.Add(name);
            work = rx.Replace(work, m => new string('§', m.Length));
        }
        return found;
    }

    // -------------------------------------------------------------------------
    // Snapshot: what the nested elements carry in the parent right now
    // -------------------------------------------------------------------------

    private static void SnapshotPlacedValues(List<PlanItem> plan, List<FamilyInstance> instances,
                                             ParameterCopyResult result, Log log)
    {
        log.Line(string.Empty);
        log.Line("SNAPSHOT — values on the placed nested elements");
        if (instances.Count == 0)
        {
            log.Line("  no placed instances: values come from the nested family's own file");
            result.Notes.Add("The nested family is not placed in this family, so the values come from its own file (often defaults).");
            return;
        }

        foreach (var item in plan)
        {
            var p = item.Info;
            log.Line($"  {p.Name} ({p.KindText}, {p.Storage}, file value {Fmt(p.Value, p.DataType)}{(p.HasFormula ? ", formula \"" + p.Formula + "\"" : string.Empty)})");
            if (p.Storage == StorageType.None)
            {
                log.Line("    not copied: no storage");
                continue;
            }

            var values = new List<object>();
            foreach (var el in ElementsFor(item, instances))
            {
                var ep = FindElementParameter(el, p);
                if (ep == null)
                {
                    log.Line($"    {Label(el)}: parameter not found on the element");
                    continue;
                }
                bool hasValue = false, readOnly = false;
                try { hasValue = ep.HasValue; } catch { }
                try { readOnly = ep.IsReadOnly; } catch { }
                var v = ReadValue(ep);
                log.Line($"    {Label(el)}: reads {Fmt(v, p.DataType, el.Document)}  (HasValue {hasValue}, read-only {readOnly})");
                if (v != null) values.Add(v);
            }
            if (values.Count == 0)
            {
                log.Line("    -> nothing readable; the file value will be used");
                continue;
            }

            item.PlacedValue = values[0];
            log.Line($"    -> snapshot {Fmt(item.PlacedValue, p.DataType)}");
            if (values.Skip(1).Any(v => !SameValue(v, values[0])))
            {
                string what = p.IsInstance ? "instances" : "types";
                result.Notes.Add($"{p.Name}: the placed nested {what} have different values; the first one's was copied "
                               + (p.IsInstance && item.Target == null ? "and, once linked, all of them take it." : "."));
            }
        }
    }

    // -------------------------------------------------------------------------
    // Phase 1: nested family
    // -------------------------------------------------------------------------

    /// <summary>
    /// Open the nested family, drop the formulas of <paramref name="names"/>
    /// and reload it over the parent's copy, keeping the nested types' values.
    /// False with <paramref name="failure"/> set when something threw; true
    /// when it worked or there was nothing to do.
    /// </summary>
    private static bool ClearNestedFormulas(Document parentDoc, Family nested, List<string> names,
                                            ParameterCopyResult result, Log log, out Exception? failure)
    {
        failure = null;
        Document? famDoc = null;
        try
        {
            famDoc = parentDoc.EditFamily(nested);
            if (famDoc == null)
            {
                log.Line("  could not open the nested family");
                result.Notes.Add("Could not open the nested family to move its formulas; formula-driven parameters stay unlinked.");
                return true;
            }

            int cleared = 0;
            using (var t = new Transaction(famDoc, "Move formulas to the parent family"))
            {
                t.Start();
                var nfm = famDoc.FamilyManager;
                foreach (var name in names)
                {
                    var fp = nfm.get_Parameter(name);
                    if (fp == null) { log.Line($"  {name}: not found in the nested family"); continue; }
                    string? f = null;
                    try { f = fp.Formula; } catch { }
                    if (string.IsNullOrWhiteSpace(f)) { log.Line($"  {name}: carries no formula"); continue; }
                    try
                    {
                        try { nfm.SetFormula(fp, null); }
                        catch { nfm.SetFormula(fp, string.Empty); }
                        cleared++;
                        log.Line($"  {name}: formula \"{f}\" cleared");
                    }
                    catch (Exception ex)
                    {
                        log.Line($"  {name}: formula could not be cleared ({ex.Message})");
                        result.Skipped.Add($"{name} — its formula could not be removed from the nested family ({ex.Message}); not linked.");
                    }
                }

                if (cleared == 0) { t.RollBack(); log.Line("  nothing cleared, no reload"); return true; }
                t.Commit();
            }

            // Keep the parent-side values: with overwriteParameterValues the
            // nested types would take the file's values (formula results
            // computed from the file's defaults, often 0) and the regeneration
            // during the reload would already break the nested geometry.
            var reloaded = famDoc.LoadFamily(parentDoc, new ReloadKeepingValues());
            if (reloaded == null)
            {
                log.Line("  reload returned nothing");
                result.Notes.Add("The nested family did not reload after its formulas were removed; formula-driven parameters may stay unlinked.");
                return true;
            }
            result.NestedFormulasCleared = cleared;
            log.Line($"  reloaded into the parent, {cleared} formula(s) moved up, nested values kept");
            return true;
        }
        catch (Exception ex)
        {
            failure = ex;
            log.Line("  phase 1 threw: " + ex.Message);
            return false;
        }
        finally
        {
            try { famDoc?.Close(false); } catch { /* already closed */ }
        }
    }

    /// <summary>Overwrite the family definition but keep the host's parameter values.</summary>
    private sealed class ReloadKeepingValues : IFamilyLoadOptions
    {
        public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
        {
            overwriteParameterValues = false;
            return true;
        }

        public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse,
                                        out FamilySource source, out bool overwriteParameterValues)
        {
            source                   = FamilySource.Family;
            overwriteParameterValues = false;
            return true;
        }
    }

    // -------------------------------------------------------------------------
    // Phase 2 pieces (inside the parent transaction)
    // -------------------------------------------------------------------------

    private static void CreateParameters(Document doc, FamilyManager fm, List<PlanItem> plan,
                                         ParameterCopyResult result, Log log)
    {
        foreach (var item in plan)
        {
            if (item.Target != null)
            {
                result.Reused++;
                log.Line($"  {item.Info.Name}: already in the parent, reused");
                continue;
            }
            var p = item.Info;
            try
            {
                item.Target  = Create(doc, fm, p, out string? note);
                item.Created = item.Target != null;
                if (note != null) result.Notes.Add(note);
                if (item.Target != null)
                {
                    result.Created++;
                    log.Line($"  {p.Name}: created ({p.KindText}{(p.IsShared ? ", shared" : string.Empty)})");
                }
                else
                {
                    result.Skipped.Add($"{p.Name} — Revit did not create it.");
                    log.Line($"  {p.Name}: Revit did not create it");
                }
            }
            catch (Exception ex)
            {
                result.Skipped.Add($"{p.Name} — could not be created ({ex.Message}).");
                log.Line($"  {p.Name}: could not be created ({ex.Message})");
            }
        }
        plan.RemoveAll(i => i.Target == null);
    }

    private static FamilyParameter? Create(Document doc, FamilyManager fm, NestedParamInfo p, out string? note)
    {
        note = null;
        if (p.IsReporting)
            note = $"{p.Name} is a reporting parameter in the nested family; it was created as an ordinary parameter.";

        if (p.IsShared)
        {
            var def = CrownMoldingParameters.ExternalDefinitionFor(
                doc.Application, p.Name, p.SharedGuid, p.DataType,
                "Copied from a nested family by CT | Revit Parameter Copy.", out string? err);
            if (def == null) throw new InvalidOperationException(err ?? "shared parameter definition unavailable");
            return AddWithGroupFallback(() => fm.AddParameter(def, p.Group, p.IsInstance),
                                        () => fm.AddParameter(def, GroupTypeId.General, p.IsInstance));
        }

        if (p.IsFamilyTypeParam)
        {
            var cat = Category.GetCategory(doc, Category.GetBuiltInCategory(p.DataType));
            if (cat == null) throw new InvalidOperationException("its family-type category is not available here");
            return AddWithGroupFallback(() => fm.AddParameter(p.Name, p.Group, cat, p.IsInstance),
                                        () => fm.AddParameter(p.Name, GroupTypeId.General, cat, p.IsInstance));
        }

        return AddWithGroupFallback(() => fm.AddParameter(p.Name, p.Group, p.DataType, p.IsInstance),
                                    () => fm.AddParameter(p.Name, GroupTypeId.General, p.DataType, p.IsInstance));
    }

    private static FamilyParameter AddWithGroupFallback(Func<FamilyParameter> add, Func<FamilyParameter> addGeneral)
    {
        try { return add(); }
        catch (RevitExceptions.ArgumentException) { return addGeneral(); }
    }

    /// <summary>
    /// A family with no family types has no CurrentType, and FamilyManager.Set
    /// needs one — without it every value silently stays at Revit's default
    /// (field, 2026-10-14: a fresh family from a template). Revit itself gives
    /// such a family a type named after it when it is loaded, so do the same.
    /// </summary>
    private static void EnsureType(Document doc, FamilyManager fm, ParameterCopyResult result, Log log)
    {
        bool hasType = false;
        try { hasType = fm.Types.Cast<FamilyType>().Any(t => t != null); } catch { }
        if (!hasType) { try { hasType = fm.CurrentType != null; } catch { } }
        if (hasType) return;

        string name;
        try { name = doc.Title ?? string.Empty; } catch { name = string.Empty; }
        if (name.EndsWith(".rfa", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (string.IsNullOrWhiteSpace(name)) name = "Default";

        try
        {
            var type = fm.NewType(name);
            try { fm.CurrentType = type; } catch { }
            result.TypeCreated = name;
            result.Notes.Add($"This family had no family types, so the type \"{name}\" was created to hold the parameter values (see Family Types).");
            log.Line($"  no family types: created type \"{name}\" to hold the values");
        }
        catch (Exception ex)
        {
            result.Notes.Add($"This family has no family types and one could not be created ({ex.Message}); values cannot be stored, so the parameters are created but NOT linked.");
            log.Line($"  no family types and NewType failed: {ex.Message}");
        }
    }

    /// <summary>Give every parameter created in this run its snapshot value on every parent type.</summary>
    private static void CopyValues(FamilyManager fm, List<PlanItem> plan, ParameterCopyResult result, Log log)
    {
        log.Line("  values:");
        foreach (var item in plan.Where(i => i.Created))
        {
            var value = item.SourceValue;
            if (value == null)
            {
                log.Line($"    {item.Info.Name}: no value to copy (nothing readable on the nested elements or in the file)");
                result.Notes.Add($"{item.Info.Name}: no value could be read for it; the parent parameter starts at Revit's default.");
                continue;
            }
            log.Line($"    {item.Info.Name}: {Fmt(value, item.Info.DataType)} from {(item.PlacedValue != null ? "the placed nested element" : "the nested file")}");
            if (SetOnAllTypes(fm, item.Target!, value, item.Info, result, log) > 0)
            {
                result.ValuesSet++;
                item.ParentValueSet = true;
            }
        }
    }

    /// <summary>Set <paramref name="value"/> on <paramref name="fp"/> for every family type; returns how many types took it.</summary>
    private static int SetOnAllTypes(FamilyManager fm, FamilyParameter fp, object value, NestedParamInfo info,
                                     ParameterCopyResult result, Log log)
    {
        var types    = new List<FamilyType>();
        try { types.AddRange(fm.Types.Cast<FamilyType>()); } catch { }
        FamilyType? original = null;
        try { original = fm.CurrentType; } catch { }
        if (types.Count == 0 && original != null) types.Add(original);

        int set = 0;
        try
        {
            foreach (var type in types)
            {
                if (type == null) continue;
                try { fm.CurrentType = type; }
                catch (Exception ex) { log.Line($"      type \"{type.Name}\": cannot be made current ({ex.Message})"); continue; }

                bool byFormula = false;
                try { byFormula = fp.IsDeterminedByFormula; } catch { }
                if (byFormula)
                {
                    log.Line("      determined by a formula in the parent; not set");
                    break;
                }

                try
                {
                    switch (value)
                    {
                        case double    d: fm.Set(fp, d); break;
                        case int       i: fm.Set(fp, i); break;
                        case string    s: fm.Set(fp, s); break;
                        case ElementId e: fm.Set(fp, e); break;
                        default: continue;
                    }
                    object? back = null;
                    try { back = ReadFamilyValue(fm.CurrentType, fp); } catch { }
                    log.Line($"      type \"{type.Name}\": set, reads back {Fmt(back, info.DataType)}");
                    set++;
                }
                catch (Exception ex)
                {
                    result.Notes.Add($"{info.Name}: value not set on type \"{type.Name}\" ({ex.Message}).");
                    log.Line($"      type \"{type.Name}\": NOT set ({ex.Message})");
                }
            }
        }
        finally
        {
            try { if (original != null) fm.CurrentType = original; } catch { }
        }
        return set;
    }

    /// <summary>
    /// Put the snapshot back onto any nested element parameter that no longer
    /// reads it (a formula-cleared parameter after the reload, for instance),
    /// so the nested part keeps its size even where a link turns out blocked.
    /// </summary>
    private static void RestoreNestedValues(List<PlanItem> plan, List<FamilyInstance> instances,
                                            ParameterCopyResult result, Log log)
    {
        if (instances.Count == 0) return;
        log.Line("  nested values after the reload:");
        foreach (var item in plan)
        {
            if (item.PlacedValue == null) continue;
            var p = item.Info;
            foreach (var el in ElementsFor(item, instances))
            {
                var ep = FindElementParameter(el, p);
                if (ep == null) continue;

                var cur = ReadValue(ep);
                if (cur != null && SameValue(cur, item.PlacedValue))
                {
                    log.Line($"    {p.Name} on {Label(el)}: still {Fmt(cur, p.DataType)}");
                    continue;
                }

                bool readOnly = false;
                try { readOnly = ep.IsReadOnly; } catch { }
                if (readOnly)
                {
                    log.Line($"    {p.Name} on {Label(el)}: reads {Fmt(cur, p.DataType)}, read-only — left as is");
                    continue;
                }

                try
                {
                    bool ok = item.PlacedValue switch
                    {
                        double    d => ep.Set(d),
                        int       i => ep.Set(i),
                        string    s => ep.Set(s),
                        ElementId e => ep.Set(e),
                        _           => false,
                    };
                    log.Line($"    {p.Name} on {Label(el)}: read {Fmt(cur, p.DataType)}, written back {Fmt(item.PlacedValue, p.DataType)} ({(ok ? "ok" : "refused")})");
                    if (ok) result.NestedValuesRestored++;
                }
                catch (Exception ex)
                {
                    log.Line($"    {p.Name} on {Label(el)}: write-back threw ({ex.Message})");
                }
            }
        }
    }

    private static void SetFormulas(FamilyManager fm, List<PlanItem> plan, ParameterCopyResult result, Log log)
    {
        foreach (var item in plan.Where(i => i.Info.HasFormula))
        {
            var fp = item.Target!;
            string? current = null;
            try { current = fp.Formula; } catch { }
            if (!string.IsNullOrWhiteSpace(current))
            {
                if (!string.Equals(current.Trim(), item.Info.Formula!.Trim(), StringComparison.Ordinal))
                    result.Notes.Add($"{item.Info.Name} already has a formula in the parent (\"{current}\"); kept.");
                log.Line($"  {item.Info.Name}: parent formula \"{current}\" kept");
                continue;
            }
            try
            {
                fm.SetFormula(fp, item.Info.Formula);
                result.FormulasSet++;
                log.Line($"  {item.Info.Name}: formula \"{item.Info.Formula}\" set");
            }
            catch (Exception ex)
            {
                result.Skipped.Add($"{item.Info.Name} — formula \"{item.Info.Formula}\" was refused ({ex.Message}).");
                log.Line($"  {item.Info.Name}: formula \"{item.Info.Formula}\" refused ({ex.Message})");
            }
        }
    }

    private static void Link(FamilyManager fm, List<PlanItem> plan, List<FamilyInstance> instances,
                             ParameterCopyResult result, Log log)
    {
        log.Line("  links:");
        foreach (var item in plan)
        {
            var p      = item.Info;
            var target = item.Target!;

            int linked = 0, already = 0;
            string? blocked = null;
            foreach (var el in ElementsFor(item, instances))
            {
                var ep = FindElementParameter(el, p);
                if (ep == null) continue;

                FamilyParameter? assoc = null;
                try { assoc = fm.GetAssociatedFamilyParameter(ep); } catch { }
                if (assoc != null)
                {
                    if (assoc.Id == target.Id) { already++; log.Line($"    {p.Name} on {Label(el)}: already linked"); continue; }
                    blocked ??= $"already linked to \"{assoc.Definition.Name}\"";
                    log.Line($"    {p.Name} on {Label(el)}: linked to \"{assoc.Definition.Name}\" already");
                    continue;
                }

                if (!SameType(ep.Definition.GetDataType(), target.Definition.GetDataType()))
                {
                    blocked ??= "its data type differs from the parent parameter";
                    log.Line($"    {p.Name} on {Label(el)}: data type differs");
                    continue;
                }

                bool can = false;
                try { can = fm.CanElementParameterBeAssociated(ep); } catch { }
                if (!can)
                {
                    blocked ??= p.HasFormula
                        ? "it is driven by a formula inside the nested family"
                        : "Revit does not allow linking it";
                    log.Line($"    {p.Name} on {Label(el)}: cannot be associated");
                    continue;
                }

                // The link makes this element take the parent's value. When the
                // snapshot found nothing, the parent still holds Revit's default:
                // give it this element's live value first so nothing is lost.
                if (item.Created && !item.ParentValueSet && item.PlacedValue == null)
                {
                    var live = ReadValue(ep);
                    if (live != null)
                    {
                        log.Line($"    {p.Name}: parent takes the live value {Fmt(live, p.DataType)} from {Label(el)} before linking");
                        if (SetOnAllTypes(fm, target, live, p, result, log) > 0)
                        {
                            item.ParentValueSet = true;
                            result.ValuesSet++;
                        }
                    }
                }

                // A link makes the nested element read the parent. A parent that
                // could not take the value holds Revit's default — linking now
                // would zero the nested part, the very thing the field reported.
                if (item.Created && !item.ParentValueSet && item.SourceValue != null && !HasFormula(target))
                {
                    blocked ??= "the parent parameter could not take its value, and linking would zero the nested one";
                    log.Line($"    {p.Name} on {Label(el)}: NOT linked — the parent holds no value");
                    continue;
                }

                try
                {
                    fm.AssociateElementParameterToFamilyParameter(ep, target);
                    linked++;
                    log.Line($"    {p.Name} on {Label(el)}: linked, now reads {Fmt(ReadValue(ep), p.DataType)}");
                }
                catch (Exception ex)
                {
                    blocked ??= ex.Message;
                    log.Line($"    {p.Name} on {Label(el)}: link threw ({ex.Message})");
                }
            }

            item.LinkedCount      = linked + already;
            result.Linked        += linked;
            result.AlreadyLinked += already;
            if (linked == 0 && already == 0 && blocked != null)
                result.Skipped.Add($"{p.Name} — not linked: {blocked}.");
        }
    }

    /// <summary>After the commit: does every linked nested parameter read the parent's value?</summary>
    private static void Verify(FamilyManager fm, List<PlanItem> plan, List<FamilyInstance> instances,
                               ParameterCopyResult result, Log log)
    {
        log.Line(string.Empty);
        log.Line("VERIFY — linked nested parameters after the commit");
        FamilyType? current = null;
        try { current = fm.CurrentType; } catch { }
        int noted = 0;
        foreach (var item in plan.Where(i => i.LinkedCount > 0))
        {
            var p = item.Info;
            object? parentValue = null;
            try { if (current != null) parentValue = ReadFamilyValue(current, item.Target!); } catch { }

            foreach (var el in ElementsFor(item, instances))
            {
                var ep = FindElementParameter(el, p);
                if (ep == null) continue;
                var v = ReadValue(ep);
                bool same = v != null && parentValue != null && SameValue(v, parentValue);
                log.Line($"  {p.Name} on {Label(el)}: reads {Fmt(v, p.DataType)}, parent holds {Fmt(parentValue, p.DataType)}  {(same ? "ok" : "MISMATCH")}");
                if (same) { result.Verified++; continue; }
                result.VerifyMismatches++;
                if (noted++ < 5)
                    result.Notes.Add($"{p.Name}: after linking, {Label(el)} reads {Fmt(v, p.DataType)} but the parent holds {Fmt(parentValue, p.DataType)} — see the log.");
            }
        }
    }

    // -------------------------------------------------------------------------
    // Failure gate: warnings vanish, errors roll the transaction back
    // -------------------------------------------------------------------------

    /// <summary>
    /// In a family document Revit resolves a nested part that fails to
    /// regenerate by deleting it ("An error occurred in family X and was
    /// automatically resolved"). Committing that is exactly the broken family
    /// the field reported, so any error-severity failure rolls back instead.
    /// </summary>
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
                string text;
                try { text = f.GetDescriptionText(); } catch { text = "(unreadable failure)"; }
                try
                {
                    var doc   = accessor.GetDocument();
                    var names = f.GetFailingElementIds()
                                 .Select(id => doc.GetElement(id))
                                 .Where(e => e != null)
                                 .Select(e => $"{e!.Name} #{e.Id.Value}")
                                 .Take(6)
                                 .ToList();
                    if (names.Count > 0) text += " [" + string.Join(", ", names) + "]";
                }
                catch { }
                Errors.Add(text);
            }
            return error ? FailureProcessingResult.ProceedWithRollBack : FailureProcessingResult.Continue;
        }
    }

    // -------------------------------------------------------------------------
    // Lookups and values
    // -------------------------------------------------------------------------

    private static List<FamilyInstance> NestedInstances(Document doc, ElementId familyId)
        => new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>()
            .Where(fi => fi.Symbol?.Family?.Id == familyId)
            .ToList();

    /// <summary>Instances for an instance parameter, the distinct nested types for a type parameter.</summary>
    private static List<Element> ElementsFor(PlanItem item, List<FamilyInstance> instances)
        => item.Info.IsInstance
            ? instances.Cast<Element>().ToList()
            : instances.Select(fi => fi.Symbol).Where(s => s != null)
                       .GroupBy(s => s.Id).Select(g => (Element)g.First()).ToList();

    private static FamilyParameter? FindExisting(FamilyManager fm, NestedParamInfo p)
    {
        if (p.IsShared)
        {
            try { var byGuid = fm.get_Parameter(p.SharedGuid); if (byGuid != null) return byGuid; } catch { }
        }
        try { return fm.get_Parameter(p.Name); } catch { return null; }
    }

    private static Parameter? FindElementParameter(Element el, NestedParamInfo p)
    {
        if (p.IsShared)
        {
            try { var byGuid = el.get_Parameter(p.SharedGuid); if (byGuid != null) return byGuid; } catch { }
        }
        try
        {
            // Several parameters can share a name; prefer the one whose data
            // type matches the nested definition.
            var all = el.GetParameters(p.Name);
            return all.FirstOrDefault(x => SameType(x.Definition.GetDataType(), p.DataType))
                ?? all.FirstOrDefault();
        }
        catch { return null; }
    }

    /// <summary>
    /// The element parameter's value as double / int / string. Numbers are
    /// read even when HasValue is false — that is what the element shows and
    /// what must survive the link; an unset text reads as null.
    /// </summary>
    private static object? ReadValue(Parameter? ep)
    {
        if (ep == null) return null;
        try
        {
            switch (ep.StorageType)
            {
                case StorageType.Double:  return ep.AsDouble();
                case StorageType.Integer: return ep.AsInteger();
                case StorageType.String:
                    if (!ep.HasValue) return null;
                    return ep.AsString() ?? string.Empty;
                case StorageType.ElementId:
                    // A material / nested type the placed element points at
                    // lives in THIS document, so the id is good for the parent.
                    var id = ep.AsElementId();
                    return id == null || id == ElementId.InvalidElementId ? null : id;
                default: return null;
            }
        }
        catch { return null; }
    }

    private static object? ReadFamilyValue(FamilyType? type, FamilyParameter fp)
    {
        if (type == null) return null;
        try
        {
            return fp.StorageType switch
            {
                StorageType.Double  => type.AsDouble(fp) is double d ? d : null,
                StorageType.Integer => type.AsInteger(fp) is int i ? i : null,
                StorageType.String  => type.AsString(fp),
                StorageType.ElementId => type.AsElementId(fp) is ElementId id && id != ElementId.InvalidElementId ? id : null,
                _                   => null,
            };
        }
        catch { return null; }
    }

    private static bool HasFormula(FamilyParameter fp)
    {
        try { return fp.IsDeterminedByFormula || !string.IsNullOrWhiteSpace(fp.Formula); }
        catch { return false; }
    }

    private static bool SameValue(object a, object b) => (a, b) switch
    {
        (double x, double y) => Math.Abs(x - y) < 1e-9,
        _                    => Equals(a, b),
    };

    private static bool SameType(ForgeTypeId a, ForgeTypeId b)
        => string.Equals(a?.TypeId, b?.TypeId, StringComparison.Ordinal);

    private static string TypeLabel(ForgeTypeId id)
    {
        try
        {
            if (Category.IsBuiltInCategory(id)) return "a Family Type parameter";
            return LabelUtils.GetLabelForSpec(id);
        }
        catch { return id?.TypeId ?? "?"; }
    }

    private static string Label(Element el)
    {
        string name;
        try { name = el.Name; } catch { name = "?"; }
        return el is FamilySymbol ? $"type \"{name}\" #{el.Id.Value}" : $"instance #{el.Id.Value}";
    }

    private static string Fmt(object? v, ForgeTypeId? dataType, Document? doc = null)
    {
        switch (v)
        {
            case null:     return "(none)";
            case ElementId id:
                if (id == ElementId.InvalidElementId) return "(none)";
                string idName = string.Empty;
                try { if (doc != null) idName = doc.GetElement(id)?.Name ?? string.Empty; } catch { }
                return idName.Length > 0 ? $"#{id.Value} \"{idName}\"" : $"#{id.Value}";
            case double d:
                bool length = false;
                try { length = dataType != null && dataType.TypeId == SpecTypeId.Length.TypeId; } catch { }
                return length ? $"{d:0.######} ft ({d * 12:0.####}\")" : d.ToString("0.######");
            case int i:    return i.ToString();
            case string s: return "\"" + s + "\"";
            default:       return v.ToString() ?? "?";
        }
    }

    private sealed class PlanItem
    {
        public PlanItem(NestedParamInfo info, FamilyParameter? target)
        {
            Info   = info;
            Target = target;
        }
        public NestedParamInfo  Info    { get; }
        public FamilyParameter? Target  { get; set; }
        public bool             Created { get; set; }
        /// <summary>Value read from the placed nested instance / type in the parent.</summary>
        public object?          PlacedValue { get; set; }
        /// <summary>What CopyValues writes: the placed value, else the nested file's.</summary>
        public object?          SourceValue => PlacedValue ?? Info.Value;
        /// <summary>The parent parameter received a value on at least one type.</summary>
        public bool             ParentValueSet { get; set; }
        /// <summary>Nested element parameters linked to the parent (new + already).</summary>
        public int              LinkedCount { get; set; }
    }

    private sealed class Log
    {
        private readonly StringBuilder _sb = new();
        public void Line(string text) => _sb.AppendLine(text);

        public string? Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                File.WriteAllText(LogPath, _sb.ToString());
                return LogPath;
            }
            catch { return null; }
        }
    }
}
