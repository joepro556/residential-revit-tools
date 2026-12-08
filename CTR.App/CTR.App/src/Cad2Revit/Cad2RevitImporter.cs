// =============================================================================
// CTR.App — CAD2Revit Importer (Orchestrator)
// =============================================================================
// One Import() per click of the dialog's Import button. Pipeline:
//
//   1. Spawn AcaCadToRevitExport.exe with the user-picked DWG; it dumps five
//      JSON files into TEMP and returns when the user closes its console.
//   2. Read all five JSONs.
//   3. Sync map files — auto-add any new ACA Style / WidthHeight combos so
//      the user can edit them in the MapEditor on the next run.
//   4. In ONE Revit transaction:
//        a) LoadFamily for any required Revit family that isn't yet in the
//           project (filename = family name under X:\RevitLibrary).
//        b) Resolve & copy missing wall types from WallTypes.rvt.
//        c) Place walls — index each by its ACA handle for hosting later.
//        d) Place doors  — host = AcaHandleToWall[wall.handle].
//        e) Place windows — same.
//        f) Place fixtures (lights / electrical / plumbing) per the user's
//           per-category checkboxes.
//
// Returns a Cad2RevitImportResult that the feedback window renders. Each
// stage is gated by the user's "import this category" checkboxes.
// =============================================================================

using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using Autodesk.Revit.DB;
using CTR.App.DockablePanes;
using CTR.Core.Storage;
using Path = System.IO.Path;   // disambiguate vs Autodesk.Revit.DB.Path (geometry)

namespace CTR.App.Cad2Revit;

public sealed class Cad2RevitImportRequest
{
    public required string DwgPath      { get; init; }
    public required Level  TargetLevel  { get; init; }
    public bool   ImportWalls    { get; init; } = true;
    public bool   ImportDoors    { get; init; } = true;
    public bool   ImportWindows  { get; init; } = true;
    public bool   ImportFixtures { get; init; } = true;
}

public sealed class Cad2RevitImportResult
{
    public string DwgFileName { get; set; } = string.Empty;
    public string LevelName   { get; set; } = string.Empty;

    public int WallStylesExtracted    { get; set; }
    public int WallInstancesExtracted { get; set; }

    public int WallsPlaced    { get; set; }
    public int DoorsPlaced    { get; set; }
    public int WindowsPlaced  { get; set; }
    public int FixturesPlaced { get; set; }
    public int FixturesSkippedNoKey { get; set; }

    public string?               LibraryRoot            { get; set; }
    public string?               MapProfile             { get; set; }
    public List<string>          ImportedWallTypes      { get; } = new();
    public HashSet<string>       FamiliesLoaded         { get; } = new();
    public HashSet<string>       FamiliesMissingInLib   { get; } = new();
    public Dictionary<string,string> FamilyAliases      { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<NewSizedEntry>   NewDoorMapEntries      { get; } = new();
    public List<NewSizedEntry>   NewWindowMapEntries    { get; } = new();
    public List<string>          NewFixtureMapEntries   { get; } = new();
    public List<string>          NewWallTypeMapEntries  { get; } = new();

    /// <summary>
    /// Human-readable failure lines (rendered as bullets in the feedback
    /// window). Kept for backward compatibility; new code should also push
    /// to <see cref="FailureRecords"/> via <see cref="AddFailure"/> so the
    /// CSV export can structure them.
    /// </summary>
    public List<string>          Failures               { get; } = new();

    /// <summary>
    /// Structured mirror of <see cref="Failures"/>. The feedback window's
    /// "Save as CSV..." button writes these directly so the user can sort
    /// + filter by Reason in Excel.
    /// </summary>
    public List<FailureRecord>   FailureRecords         { get; } = new();

    /// <summary>
    /// Add a failure to BOTH the string list and the structured record list.
    /// The string is built from the same fields so the two stay in sync.
    /// </summary>
    public void AddFailure(string category, int? index, string style, string reason)
    {
        FailureRecords.Add(new FailureRecord(category, index, style ?? string.Empty, reason ?? string.Empty));
        Failures.Add(FormatFailure(category, index, style, reason));
    }

    /// <summary>Format a failure the same way the legacy strings did.</summary>
    private static string FormatFailure(string category, int? index, string? style, string? reason)
    {
        string s = string.IsNullOrEmpty(style) ? "?" : style!;
        string r = reason ?? string.Empty;
        if (category.StartsWith("Fixture - ", StringComparison.Ordinal))
        {
            string bucket = category.Substring("Fixture - ".Length);
            return $"Fixture #{index} [{bucket}] ({s}): {r}";
        }
        if (category == "Wall Type")
            return $"Wall type for '{s}': {r}";
        return index is null
            ? $"{category} '{s}': {r}"
            : $"{category} #{index} ({s}): {r}";
    }

    public string? CriticalError { get; set; }   // set when nothing got placed
}

/// <summary>
/// One failure row in CSV-friendly form. <see cref="Index"/> is null for
/// per-style failures (e.g. wall-type resolution) that don't iterate over
/// individual entities.
/// </summary>
public sealed record FailureRecord(string Category, int? Index, string Style, string Reason);

public static class Cad2RevitImporter
{
    /// <summary>
    /// Run the full import pipeline. Returns a result the caller renders.
    /// Caller does NOT need an active Transaction — this method opens its own.
    /// </summary>
    public static Cad2RevitImportResult Import(Document doc, Cad2RevitImportRequest req)
    {
        var result = new Cad2RevitImportResult
        {
            DwgFileName = Path.GetFileName(req.DwgPath),
            LevelName   = WallTypeLibrary.GetName(req.TargetLevel),
        };

        // ---- Stage 0: spawn exporter and read its 5 JSON dumps -------------
        if (!RunExporter(req.DwgPath, out var data, out string? exporterError) || data is null)
        {
            result.CriticalError = exporterError ?? "Export produced no JSON output.";
            return result;
        }

        if (data.WallStyles.Count == 0 && data.WallInstances.Count == 0 &&
            data.Doors.Count == 0 && data.Windows.Count == 0 && data.Fixtures.Count == 0)
        {
            result.CriticalError = "Export did not produce JSON output. Aborting.";
            return result;
        }
        if (data.WallInstances.Count == 0)
        {
            result.CriticalError = "No wall instances were found in the DWG.";
            return result;
        }

        result.WallStylesExtracted    = data.WallStyles.Count;
        result.WallInstancesExtracted = data.WallInstances.Count;

        // ---- Stage 1: sync + load map files (no Revit mutation yet) -------
        // Resolve the active map profile first — the six maps live either in
        // _InteropMaps (Default) or _InteropMaps\Profiles\<name>. Library
        // root: the configured Family Browser path, falling back to the
        // X:\RevitLibrary default for dev machines without the mapping.
        string libraryRoot   = FamilyBrowserConfig.GetLibraryPath() ?? MapPaths.LibraryRoot;
        string activeProfile = new LogicGraphStorage().GetSettings(doc).ActiveMapProfile ?? string.Empty;
        string mapDir        = MapProfiles.ResolveMapDir(libraryRoot, activeProfile);
        var    maps          = MapPaths.SetFor(mapDir);
        result.LibraryRoot   = libraryRoot;
        result.MapProfile    = MapProfiles.IsDefault(activeProfile)
            ? MapProfiles.DefaultProfileName
            : activeProfile;

        // Per-profile PSD config — sits next to the six map JSONs. The
        // CT | Revit template ships DoorStyles_BA/WindowStyles_BA; other DWG
        // families (Oakwood, …) override via psd_config.json so the
        // importer reads from their actual PSDs.
        var psdConfig = PsdConfigFile.Load(mapDir);

        var referencedStyles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var inst in data.WallInstances)
        {
            string s = inst.GetString("styleName");
            if (s.Length > 0) referencedStyles.Add(s);
        }

        result.NewDoorMapEntries   .AddRange(SizedMapFile.Sync(maps.Door,    data.Doors,    psdConfig.Doors));
        result.NewWindowMapEntries .AddRange(SizedMapFile.Sync(maps.Window,  data.Windows,  psdConfig.Windows));
        result.NewFixtureMapEntries.AddRange(FlatMapFile .Sync(maps.Fixture, data.Fixtures, psdConfig.Fixtures));
        result.NewWallTypeMapEntries.AddRange(WallTypeMapFile.Sync(maps.WallType, referencedStyles));

        var doorMap     = SizedMapFile.Load(maps.Door);
        var windowMap   = SizedMapFile.Load(maps.Window);
        var fixtureMap  = FlatMapFile .Load(maps.Fixture);
        var wallTypeMap = WallTypeMapFile.Load(maps.WallType);

        // ---- Stage 2: single Revit transaction --------------------------
        using var t = new Transaction(doc, "CT | Revit: CAD2Revit");
        t.Start();
        try
        {
            // 2a) Pre-load any family referenced by the maps but not in the
            //     project. Family names are resolved to .rfa paths by scanning
            //     the shared library (convention: filename = family name).
            //     libraryRoot was resolved in Stage 1 alongside the profile.
            var rfaIndex = FamilyLoader.BuildRfaIndex(libraryRoot);
            var requiredFams = FamilyLoader.CollectRequiredFamilyNames(
                sizedMaps: new[] { doorMap, windowMap },
                flatMaps:  new[] { fixtureMap });
            var loadResult = FamilyLoader.LoadMissing(doc, requiredFams, rfaIndex);
            foreach (var n in loadResult.Loaded)         result.FamiliesLoaded.Add(n);
            foreach (var n in loadResult.MissingInLibrary) result.FamiliesMissingInLib.Add(n);
            foreach (var kv in loadResult.RequestedToActualName)
                result.FamilyAliases[kv.Key] = kv.Value;

            // 2b) Collect symbols AFTER loading so newly-imported types are
            //     picked up. Keyed by (Family, Type) so the maps can resolve.
            var doorSymbols   = CollectSymbolsByFamilyType(doc, BuiltInCategory.OST_Doors);
            var windowSymbols = CollectSymbolsByFamilyType(doc, BuiltInCategory.OST_Windows);
            var fixtureSymbols = new Dictionary<(string Family, string Type), FamilySymbol>();
            foreach (var bic in new[]
            {
                BuiltInCategory.OST_LightingFixtures,
                BuiltInCategory.OST_ElectricalFixtures,
                BuiltInCategory.OST_PlumbingFixtures,
            })
            {
                foreach (var kv in CollectSymbolsByFamilyType(doc, bic))
                    fixtureSymbols[kv.Key] = kv.Value;
            }

            // 2c) Walls — types from library + instances on level.
            var aca2wall = new Dictionary<string, Wall>(StringComparer.Ordinal);
            if (req.ImportWalls)
            {
                var wallTypesByName = new Dictionary<string, WallType>(StringComparer.Ordinal);
                foreach (WallType wt in new FilteredElementCollector(doc).OfClass(typeof(WallType)))
                    wallTypesByName[WallTypeLibrary.GetName(wt)] = wt;

                var wallRes = WallTypeLibrary.Resolve(doc, referencedStyles, wallTypesByName, wallTypeMap, libraryRoot);
                result.ImportedWallTypes.AddRange(wallRes.NewlyImported);
                foreach (var (style, reason) in wallRes.Skipped)
                    result.AddFailure("Wall Type", null, style, reason);

                var placer = new WallPlacer(doc, wallRes.Resolved, req.TargetLevel);
                int idx = 0;
                foreach (var inst in data.WallInstances)
                {
                    idx++;
                    var pr = placer.TryPlace(inst);
                    if (pr.Success)
                    {
                        result.WallsPlaced++;
                    }
                    else
                    {
                        result.AddFailure("Wall", idx, inst.GetString("styleName"), pr.Message ?? string.Empty);
                    }
                }
                aca2wall = placer.AcaHandleToWall;
            }

            // 2c.5) Pre-activate every family symbol the upcoming placement
            //       loops will need, then regenerate exactly once. Activating
            //       symbols (or regenerating) lazily inside each loop is both
            //       wasteful and a known Revit crash trigger: a Regenerate()
            //       called between the Wall.Create-then-set-WALL_KEY_REF_PARAM
            //       step and the next opening's NewFamilyInstance can fail
            //       fatally if the wall's intermediate state confuses Revit.
            if (req.ImportDoors)
            {
                foreach (var d in data.Doors)
                {
                    // Style key is always the opening's top-level styleName —
                    // PSD only contributes the size lookup, not the style.
                    string acaStyle = d.GetString("styleName");
                    string wh       = ReadPsdSize(d, psdConfig.Doors);
                    if (doorMap.TryGetSymbol(acaStyle, wh, out var fam, out var typ, out _, out _) &&
                        TryResolveSymbol(doorSymbols, result.FamilyAliases, fam, typ, out var sym) &&
                        sym is not null && !sym.IsActive)
                        sym.Activate();
                }
            }
            if (req.ImportWindows)
            {
                foreach (var w in data.Windows)
                {
                    string acaStyle = w.GetString("styleName");
                    string wh       = ReadPsdSize(w, psdConfig.Windows);
                    if (windowMap.TryGetSymbol(acaStyle, wh, out var fam, out var typ, out _, out _) &&
                        TryResolveSymbol(windowSymbols, result.FamilyAliases, fam, typ, out var sym) &&
                        sym is not null && !sym.IsActive)
                        sym.Activate();
                }
            }
            if (req.ImportFixtures)   // gate like doors/windows — don't create
            {                         // fixture types the user excluded
                foreach (var fx in data.Fixtures)
                {
                    string key = FlatMapFile.ResolveFixtureKey(fx, psdConfig.Fixtures);
                    if (key.Length == 0) continue;
                    if (fixtureMap.TryGetSymbol(key, out var fam, out var typ, out _, out _) &&
                        TryResolveSymbol(fixtureSymbols, result.FamilyAliases, fam, typ, out var sym) &&
                        sym is not null && !sym.IsActive)
                        sym.Activate();
                }
            }
            doc.Regenerate();

            // 2d) Doors — resolved via configured PSD (DoorStyles_BA by default);
            //     host via ACA handle.
            if (req.ImportDoors)
            {
                int idx = 0;
                foreach (var d in data.Doors)
                {
                    idx++;
                    string style    = d.GetString("styleName");
                    string wh       = ReadPsdSize(d, psdConfig.Doors);
                    // Style key always comes from styleName — PSD remap removed.
                    string acaStyle = style;

                    if (!doorMap.TryGetSymbol(acaStyle, wh, out var fam, out var typ, out var typeEntry, out var why))
                    {
                        result.AddFailure("Door", idx, style, why ?? string.Empty);
                        continue;
                    }
                    if (!TryResolveSymbol(doorSymbols, result.FamilyAliases, fam, typ, out var sym) || sym is null)
                    {
                        result.AddFailure("Door", idx, style,
                            $"Revit type '{fam}: {typ}' not found in project ({DiagnoseMissing(fam, result)})");
                        continue;
                    }
                    string? hostHandle = d.FirstString(OpeningPlacer.HostKeys);
                    if (hostHandle is null || !aca2wall.TryGetValue(hostHandle, out var hostWall))
                    {
                        result.AddFailure("Door", idx, style,
                            $"host wall not found (handle={hostHandle ?? "?"})");
                        continue;
                    }
                    var pr = OpeningPlacer.TryPlace(doc, d, sym, hostWall, req.TargetLevel,
                                                    typeEntry?.OffsetInches, typeEntry?.Flip ?? false);
                    if (pr.Success) result.DoorsPlaced++;
                    else result.AddFailure("Door", idx, style, pr.Message ?? string.Empty);
                }
            }

            // 2e) Windows — same shape as doors.
            if (req.ImportWindows)
            {
                int idx = 0;
                foreach (var w in data.Windows)
                {
                    idx++;
                    string style    = w.GetString("styleName");
                    string wh       = ReadPsdSize(w, psdConfig.Windows);
                    string acaStyle = style;

                    if (!windowMap.TryGetSymbol(acaStyle, wh, out var fam, out var typ, out var typeEntry, out var why))
                    {
                        result.AddFailure("Window", idx, style, why ?? string.Empty);
                        continue;
                    }
                    if (!TryResolveSymbol(windowSymbols, result.FamilyAliases, fam, typ, out var sym) || sym is null)
                    {
                        result.AddFailure("Window", idx, style,
                            $"Revit type '{fam}: {typ}' not found in project ({DiagnoseMissing(fam, result)})");
                        continue;
                    }
                    string? hostHandle = w.FirstString(OpeningPlacer.HostKeys);
                    if (hostHandle is null || !aca2wall.TryGetValue(hostHandle, out var hostWall))
                    {
                        result.AddFailure("Window", idx, style,
                            $"host wall not found (handle={hostHandle ?? "?"})");
                        continue;
                    }
                    var pr = OpeningPlacer.TryPlace(doc, w, sym, hostWall, req.TargetLevel,
                                                    typeEntry?.OffsetInches, typeEntry?.Flip ?? false);
                    if (pr.Success) result.WindowsPlaced++;
                    else result.AddFailure("Window", idx, style, pr.Message ?? string.Empty);
                }
            }

            // 2f) Fixtures — all MV blocks, keyed by the configured PSD
            //     (default MVBlockStyles_CM:Name); gated by one checkbox.
            if (req.ImportFixtures)
            {
                int fxIdx = 0;
                foreach (var fx in data.Fixtures)
                {
                    fxIdx++;
                    string key = FlatMapFile.ResolveFixtureKey(fx, psdConfig.Fixtures);
                    if (key.Length == 0)
                    {
                        result.FixturesSkippedNoKey++;
                        continue;
                    }

                    if (!fixtureMap.TryGetSymbol(key, out var fam, out var typ, out var ignoreZ, out var why))
                    {
                        result.AddFailure("Fixture", fxIdx, key, why ?? string.Empty);
                        continue;
                    }
                    if (!TryResolveSymbol(fixtureSymbols, result.FamilyAliases, fam, typ, out var sym) || sym is null)
                    {
                        result.AddFailure("Fixture", fxIdx, key,
                            $"Revit type '{fam}: {typ}' not found in project ({DiagnoseMissing(fam, result)})");
                        continue;
                    }

                    var pr = FixturePlacer.TryPlace(doc, fx, sym, req.TargetLevel, useLevelElevation: ignoreZ);
                    if (pr.Success) result.FixturesPlaced++;
                    else result.AddFailure("Fixture", fxIdx, key, pr.Message ?? string.Empty);
                }
            }

            t.Commit();
        }
        catch (Exception ex)
        {
            if (t.HasStarted()) t.RollBack();
            result.CriticalError = $"Transaction failed: {ex.Message}";
        }

        return result;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Run AcaCadToRevitExport.exe on a single DWG and return the parsed
    /// five-JSON snapshot. Shared by Import() and the Map Editor's "Load
    /// from DWG" — both need exactly: write the DWG list, spawn the
    /// exporter, read its dumps. Returns false with a message on failure.
    /// </summary>
    public static bool RunExporter(string dwgPath, out AcaExportData? data, out string? error)
    {
        data  = null;
        error = null;

        var paths = AcaExportPaths.InTemp();
        paths.DeleteOutputs();
        try
        {
            File.WriteAllText(paths.DwgListFile, dwgPath + Environment.NewLine);
        }
        catch (Exception ex)
        {
            error = $"Failed to write DWG list: {ex.Message}";
            return false;
        }

        if (!TryRunExporter(paths, out error))
            return false;

        data = AcaJsonReader.ReadAll(paths);
        return true;
    }

    /// <summary>
    /// Spawn AcaCadToRevitExport.exe and wait for it. The exe drives ACA via
    /// COM; the user is expected to close its console after it reports done.
    /// Returns false with an error message if the exe couldn't be started.
    /// </summary>
    private static bool TryRunExporter(AcaExportPaths paths, out string? error)
    {
        string assemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)
            ?? AppContext.BaseDirectory;
        string exePath = Path.Combine(assemblyDir, "Resources", "Cad2Revit", "AcaCadToRevitExport.exe");
        string dllPath = Path.Combine(assemblyDir, "Resources", "Cad2Revit", "CadToRevitExporter.dll");

        if (!File.Exists(exePath))
        {
            error = $"AcaCadToRevitExport.exe not found at:\n{exePath}";
            return false;
        }
        if (!File.Exists(dllPath))
        {
            error = $"CadToRevitExporter.dll not found at:\n{dllPath}";
            return false;
        }

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = string.Join(" ", new[]
            {
                Quote(paths.DwgListFile),
                Quote(paths.StylesJson),
                Quote(paths.WallsJson),
                Quote(paths.DoorsJson),
                Quote(paths.WindowsJson),
                Quote(paths.FixturesJson),
                Quote(dllPath),
            }),
            UseShellExecute = true,   // surface the console so user sees ACA progress
        };

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null)
            {
                error = "Failed to start AcaCadToRevitExport.exe (Process.Start returned null).";
                return false;
            }
            proc.WaitForExit();
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Failed to launch AcaCadToRevitExport.exe: {ex.Message}";
            return false;
        }
    }

    private static string Quote(string s) => "\"" + s + "\"";

    /// <summary>
    /// Resolve the lookup size for an opening — concatenates Width+Height
    /// values when the spec is in split mode, otherwise reads SizeField.
    /// Returns empty string when the PSD or relevant field(s) aren't present.
    /// </summary>
    private static string ReadPsdSize(JsonObject opening, PsdSpec spec)
    {
        var pset = opening.PropertySet(spec.PsdName);
        if (pset is null) return string.Empty;
        return spec.ResolveSize(pset);
    }

    private static Dictionary<(string Family, string Type), FamilySymbol> CollectSymbolsByFamilyType(
        Document doc, BuiltInCategory category)
    {
        // Use a case-insensitive comparer so casing differences between the
        // map JSON and the in-project family/type names don't sink the lookup.
        var dict = new Dictionary<(string, string), FamilySymbol>(
            new FamilyTypeKeyComparer());
        foreach (FamilySymbol sym in new FilteredElementCollector(doc)
            .OfCategory(category)
            .OfClass(typeof(FamilySymbol)))
        {
            string famName;
            try { famName = sym.Family.Name; } catch { famName = string.Empty; }
            dict[(famName, WallTypeLibrary.GetName(sym))] = sym;
        }
        return dict;
    }

    /// <summary>
    /// Tell the user *why* a (family, type) lookup failed: the .rfa wasn't
    /// found at all, was loaded under a different internal name, or the
    /// type within the family doesn't match. Without this hint, "type X not
    /// found" sends users hunting in the wrong place.
    /// </summary>
    private static string DiagnoseMissing(string family, Cad2RevitImportResult result)
    {
        if (result.FamiliesMissingInLib.Contains(family))
            return $".rfa '{family}.rfa' not found under {result.LibraryRoot ?? MapPaths.LibraryRoot}";
        if (result.FamilyAliases.TryGetValue(family, out var actual))
            return $"family loaded as '{actual}' — type name in map doesn't match any type in that family";
        return "family present but type name in map doesn't match any type in that family";
    }

    /// <summary>
    /// Look up (family, type) trying the requested name first and the
    /// loaded-family alias second. Without this, a family whose .rfa filename
    /// differs from its internal Revit name (the name shown under Project
    /// Browser → Families) would always miss — the user typed the filename
    /// in the map but Revit stores the family under its internal name.
    /// </summary>
    private static bool TryResolveSymbol(
        Dictionary<(string Family, string Type), FamilySymbol> symbols,
        IReadOnlyDictionary<string, string> aliases,
        string family,
        string type,
        out FamilySymbol? sym)
    {
        if (symbols.TryGetValue((family, type), out sym)) return true;
        if (aliases.TryGetValue(family, out var actual) &&
            symbols.TryGetValue((actual, type), out sym)) return true;
        sym = null;
        return false;
    }

    private sealed class FamilyTypeKeyComparer : IEqualityComparer<(string, string)>
    {
        public bool Equals((string, string) x, (string, string) y) =>
            string.Equals(x.Item1, y.Item1, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.Item2, y.Item2, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string, string) obj) => HashCode.Combine(
            obj.Item1?.ToLowerInvariant(), obj.Item2?.ToLowerInvariant());
    }
}
