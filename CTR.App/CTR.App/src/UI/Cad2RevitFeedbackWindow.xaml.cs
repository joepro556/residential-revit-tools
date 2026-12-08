// =============================================================================
// CTR.App — CAD2Revit Feedback Window
// =============================================================================
// Tabbed report shown after Cad2RevitImporter.Import() returns. Tabs:
//   • Summary — what was placed (counts, top-line numbers)
//   • Newly Imported / Loaded — wall types copied from library, families
//     auto-loaded from X:\RevitLibrary
//   • New Map Entries — Style/WidthHeight combos auto-added to map JSONs
//   • Failures — anything that didn't place, with the reason
//
// Initial tab selection picks Failures if there were any; otherwise Summary.
// =============================================================================

using System;
using System.IO;
using System.Text;
using System.Windows;
using CTR.App.Cad2Revit;
using Microsoft.Win32;

namespace CTR.App.UI;

public partial class Cad2RevitFeedbackWindow : Window
{
    /// <summary>Stashed for Save-as-CSV and Copy-to-Clipboard handlers.</summary>
    private readonly Cad2RevitImportResult _result;

    public Cad2RevitFeedbackWindow(Cad2RevitImportResult result)
    {
        InitializeComponent();
        _result = result;

        SummaryText.Text =
            $"Source DWG: {result.DwgFileName}    " +
            $"Target Level: {result.LevelName}\n" +
            $"Extracted: {result.WallStylesExtracted} style(s), " +
            $"{result.WallInstancesExtracted} wall instance(s)\n" +
            $"Family library: {result.LibraryRoot ?? "(not configured)"}\n" +
            $"Map profile: {result.MapProfile ?? "Default"}";

        if (!string.IsNullOrEmpty(result.CriticalError))
        {
            SummaryList.Items.Add($"CRITICAL: {result.CriticalError}");
        }
        else
        {
            SummaryList.Items.Add($"Walls placed:    {result.WallsPlaced}    / {result.WallInstancesExtracted}");
            SummaryList.Items.Add($"Doors placed:    {result.DoorsPlaced}");
            SummaryList.Items.Add($"Windows placed:  {result.WindowsPlaced}");
            SummaryList.Items.Add(
                $"Fixtures placed: {result.FixturesPlaced}" +
                (result.FixturesSkippedNoKey > 0
                    ? $"    ({result.FixturesSkippedNoKey} skipped — no MVBlockStyles_CM:Name)"
                    : string.Empty));
        }

        // ---- Newly imported wall types + auto-loaded families -------------
        if (result.ImportedWallTypes.Count > 0)
        {
            ImportedList.Items.Add($"-- Wall types copied from WallTypes.rvt ({result.ImportedWallTypes.Count}) --");
            foreach (var n in result.ImportedWallTypes) ImportedList.Items.Add($"  {n}");
        }
        if (result.FamiliesLoaded.Count > 0)
        {
            ImportedList.Items.Add($"-- Families auto-loaded from X:\\RevitLibrary ({result.FamiliesLoaded.Count}) --");
            foreach (var n in result.FamiliesLoaded.OrderBy(s => s, StringComparer.Ordinal))
                ImportedList.Items.Add($"  {n}");
        }
        if (result.FamiliesMissingInLib.Count > 0)
        {
            string libDisplay = result.LibraryRoot ?? "(family library not configured)";
            ImportedList.Items.Add($"-- Families referenced in maps but NOT FOUND under {libDisplay} ({result.FamiliesMissingInLib.Count}) --");
            foreach (var n in result.FamiliesMissingInLib.OrderBy(s => s, StringComparer.Ordinal))
                ImportedList.Items.Add($"  {n}");
            ImportedList.Items.Add(
                $"  (Rename the 'family' value in the map to match an existing .rfa filename, or place the .rfa under {libDisplay}.)");
        }
        if (result.FamilyAliases.Count > 0)
        {
            ImportedList.Items.Add($"-- Families whose .rfa filename differs from the loaded family name ({result.FamilyAliases.Count}) --");
            foreach (var kv in result.FamilyAliases.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                ImportedList.Items.Add($"  {kv.Key}.rfa  →  loaded as '{kv.Value}'");
            ImportedList.Items.Add(
                "  (Symbol lookup falls back to the loaded name automatically — no action needed.)");
        }
        if (ImportedList.Items.Count == 0)
            ImportedList.Items.Add("(nothing)");

        // ---- New map entries (one section per map) ------------------------
        if (result.NewWallTypeMapEntries.Count > 0)
        {
            NewMapEntriesList.Items.Add($"-- wall_type_map.json: new ({result.NewWallTypeMapEntries.Count}) --");
            foreach (var s in result.NewWallTypeMapEntries) NewMapEntriesList.Items.Add($"  {s}");
        }
        AppendSizedNewEntries("door_family_map.json",   result.NewDoorMapEntries);
        AppendSizedNewEntries("window_family_map.json", result.NewWindowMapEntries);
        AppendFlatNewEntries ("fixture_map.json",       result.NewFixtureMapEntries);
        if (NewMapEntriesList.Items.Count == 0)
            NewMapEntriesList.Items.Add("(no new map entries — every Style/WidthHeight was already mapped)");

        // ---- Failures --------------------------------------------------------
        foreach (var f in result.Failures) FailuresList.Items.Add(f);
        if (FailuresList.Items.Count == 0) FailuresList.Items.Add("(none)");

        // Default tab = Failures if any, else Summary.
        ResultsTab.SelectedIndex = result.Failures.Count > 0 ? 3 : 0;
    }

    private void AppendSizedNewEntries(string label, List<NewSizedEntry> entries)
    {
        if (entries.Count == 0) return;
        NewMapEntriesList.Items.Add($"-- {label}: new ({entries.Count}) --");
        foreach (var e in entries)
            NewMapEntriesList.Items.Add($"  {e.Style}  /  {e.WidthHeight}    ({e.Reason})");
    }

    private void AppendFlatNewEntries(string label, List<string> entries)
    {
        if (entries.Count == 0) return;
        NewMapEntriesList.Items.Add($"-- {label}: new ({entries.Count}) --");
        foreach (var s in entries) NewMapEntriesList.Items.Add($"  {s}");
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// Write the structured failure list as CSV so the user can sort/filter
    /// it in Excel. Falls back to formatted strings if structured records
    /// somehow weren't populated (older callers).
    /// </summary>
    private void SaveCsv_Click(object sender, RoutedEventArgs e)
    {
        if (_result.FailureRecords.Count == 0 && _result.Failures.Count == 0)
        {
            MessageBox.Show(this, "No failures to export.", "Save as CSV",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        string stem = Path.GetFileNameWithoutExtension(_result.DwgFileName ?? "cad2revit");
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var dlg = new SaveFileDialog
        {
            Title       = "Save failures as CSV",
            Filter      = "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
            FileName    = $"ctr_cad2revit_failures_{stem}_{stamp}.csv",
            InitialDirectory = Path.GetTempPath(),
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            File.WriteAllText(dlg.FileName, BuildCsv(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            // Open it so the user immediately sees the file in Excel.
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dlg.FileName)
                {
                    UseShellExecute = true,
                });
            }
            catch { /* opening the file is best-effort */ }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                "Failed to write CSV:\n\n" + ex.Message,
                "Save error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// Copy every formatted failure line to the clipboard so the user can
    /// paste them into an email or chat without hunting for the CSV file.
    /// </summary>
    private void CopyFailures_Click(object sender, RoutedEventArgs e)
    {
        if (_result.Failures.Count == 0)
        {
            MessageBox.Show(this, "No failures to copy.", "Copy",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, _result.Failures));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                "Failed to copy to clipboard:\n\n" + ex.Message,
                "Copy error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private string BuildCsv()
    {
        var sb = new StringBuilder();
        sb.Append("category,index,style,reason\r\n");

        if (_result.FailureRecords.Count > 0)
        {
            foreach (var f in _result.FailureRecords)
                sb.Append(CsvField(f.Category)).Append(',')
                  .Append(f.Index?.ToString() ?? string.Empty).Append(',')
                  .Append(CsvField(f.Style)).Append(',')
                  .Append(CsvField(f.Reason)).Append("\r\n");
        }
        else
        {
            // Fallback when only the formatted strings are available — dump
            // each as a single "reason" column so the user still gets a usable
            // file. Shouldn't trigger in normal flow.
            foreach (var line in _result.Failures)
                sb.Append(",,,").Append(CsvField(line)).Append("\r\n");
        }
        return sb.ToString();
    }

    private static string CsvField(string? s)
    {
        s ??= string.Empty;
        bool needsQuoting = s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0;
        return needsQuoting ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }
}
