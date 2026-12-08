// =============================================================================
// CTR.App — Family Check Dialog (code-behind)
// =============================================================================
// Modal companion to FamilyCheckCommand. Because ShowDialog blocks inside the
// command's Execute, every handler runs in a valid Revit API context: reading
// the open family, opening the families of a folder one by one, the flex
// transaction (rolled back), the parameter fixes (committed) and capturing a
// standard from a golden family all happen right here on the API thread.
//
// Flow: pick the standard (auto-selected by category / name pattern) → pick
// the scope (this family, or every .rfa in a folder) → Run → the findings
// fill the grid, errors first → Fix parameters… applies the automated
// parameter repairs and re-runs; Save report… writes the HTML. A folder run
// also drops FamilyCheck.html beside the families when the folder allows it.
//
// Every handler is wrapped in Safe(): an exception escaping a WPF handler
// inside Revit terminates Revit.
// =============================================================================

using System.Collections.ObjectModel;
using System.IO;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using CTR.App.FamilyCheck;
using Brush      = System.Windows.Media.Brush;
using Brushes    = System.Windows.Media.Brushes;
using Visibility = System.Windows.Visibility;
using WpfColor   = System.Windows.Media.Color;
using TextBox    = System.Windows.Controls.TextBox;
using Button     = System.Windows.Controls.Button;
using ComboBox   = System.Windows.Controls.ComboBox;

namespace CTR.App.UI;

public partial class FamilyCheckDialog : Window
{
    private static readonly Brush ErrorBrush   = Frozen(0xC6, 0x28, 0x28);
    private static readonly Brush WarningBrush = Frozen(0xB0, 0x5A, 0x00);
    private static readonly Brush InfoBrush    = Frozen(0x00, 0x97, 0xBC);

    private static readonly Regex BackupFile = new(@"\.\d{4}\.rfa$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly UIApplication _uiApp;
    private readonly Document?     _doc;        // the open family; null from a project
    private readonly string        _path;       // FamilyStandards.json
    private readonly FamilyStandardsFile _file;
    private readonly ObservableCollection<FindingRow> _rows = new();
    private readonly List<CheckReport> _reports = new();
    private bool _batch;
    private bool _running;

    public FamilyCheckDialog(UIApplication uiApp, Document? familyDoc, string standardsPath,
                             FamilyStandardsFile standards, string? loadError, string? defaultFolder)
    {
        InitializeComponent();
        _uiApp = uiApp;
        _doc   = familyDoc;
        _path  = standardsPath;
        _file  = standards;

        Results.ItemsSource = _rows;
        FolderBox.Text = defaultFolder ?? string.Empty;

        if (_doc != null)
        {
            FamilyText.Text = $"{FamilyInspector.FamilyNameOf(_doc)}   ·   {CategoryOf(_doc)}";
            ThisFamilyRadio.IsChecked = true;
        }
        else
        {
            FamilyText.Text = "No family is open — check the families in a folder, or open a family in the Family Editor "
                            + "to check, fix or capture it.";
            ThisFamilyRadio.IsEnabled = false;
            CaptureButton.IsEnabled   = false;
            FolderRadio.IsChecked     = true;
        }

        if (!string.IsNullOrEmpty(loadError)) StatusText.Text = loadError;
        FillStandards(select: null);
        UpdateScope();
    }

    // -------------------------------------------------------------------------
    // Standards
    // -------------------------------------------------------------------------

    private FamilyStandard? Selected => StandardCombo.SelectedItem as FamilyStandard;

    private void FillStandards(string? select)
    {
        StandardCombo.ItemsSource = null;
        StandardCombo.ItemsSource = _file.Standards.ToList();

        FamilyStandard? pick = null;
        if (select != null) pick = _file.Find(select);
        if (pick == null && _doc != null)
        {
            try { pick = _file.BestMatch(CategoryOf(_doc), FamilyInspector.FamilyNameOf(_doc)); } catch { pick = null; }
        }
        pick ??= _file.Standards.FirstOrDefault();
        StandardCombo.SelectedItem = pick;
        UpdateStandardInfo();
    }

    private void StandardCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => Safe(UpdateStandardInfo);

    private void UpdateStandardInfo()
    {
        var s = Selected;
        if (s == null)
        {
            StandardInfo.Text = _file.Standards.Count == 0
                ? "No standards yet. Open a golden family and click \"Capture from this family…\" to write the first one. "
                  + $"File: {_path}"
                : "Choose a standard.";
            RunButton.IsEnabled = false;
            return;
        }

        string captured = string.IsNullOrEmpty(s.CapturedFrom)
            ? string.Empty
            : $" · captured from {s.CapturedFrom}" + (s.CapturedUtc.HasValue ? $" on {s.CapturedUtc.Value.ToLocalTime():yyyy-MM-dd}" : string.Empty);
        StandardInfo.Text =
            $"{s.Parameters.Count} parameters · {s.ReferencePlanes.Count} reference planes · {s.Dimensions.Count} labelled dimensions · "
          + $"{s.NestedFamilies.Count} nested families · {s.FlexTests.Count} flex tests{captured}.  File: {_path}";
        RunButton.IsEnabled = !_running;
    }

    private void Capture_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (_doc == null) return;

        string? name = PromptName("Name of the standard (the kind of family this one stands for):",
                                  Selected?.Name ?? CategoryOf(_doc));
        if (string.IsNullOrWhiteSpace(name)) return;
        name = name.Trim();

        var existing = _file.Find(name);
        if (existing != null)
        {
            var answer = MessageBox.Show(this,
                $"A standard named \"{existing.Name}\" already exists"
              + (string.IsNullOrEmpty(existing.CapturedFrom) ? "." : $" (captured from {existing.CapturedFrom}).")
              + "\n\nReplace it with what this family holds?",
                "Family Check", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
        }

        var snap = FamilyInspector.Read(_doc);
        var std  = FamilyStandardCapture.FromSnapshot(snap, name);
        _file.Put(std);

        string? err = FamilyStandardStore.Save(_path, _file);
        if (err != null)
        {
            MessageBox.Show(this, err, "Family Check", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        FillStandards(select: name);
        MessageBox.Show(this,
            $"Captured \"{name}\" from {snap.FamilyName}:\n"
          + $"  {std.Parameters.Count} parameters\n"
          + $"  {std.ReferencePlanes.Count} reference planes\n"
          + $"  {std.Dimensions.Count} labelled dimensions\n"
          + $"  {std.NestedFamilies.Count} nested families\n"
          + $"  {std.Subcategories.Count} subcategories, {std.MaterialParameters.Count} material parameters\n"
          + $"  {std.FlexTests.Count} flex tests\n\n"
          + $"Saved to {_path}.\n\n"
          + "Every parameter is required and every formula must match exactly. Open the file to relax rules "
          + "(required, formulaRule, unlistedParameters, requireLocks, flexTests) or to add a name pattern.",
            "Family Check", MessageBoxButton.OK, MessageBoxImage.Information);
    });

    private void OpenFile_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (File.Exists(_path))
        {
            Process.Start(new ProcessStartInfo(_path) { UseShellExecute = true });
            return;
        }
        MessageBox.Show(this,
            $"There is no standards file yet.\n\nIt will be written to:\n{_path}\n\nwhen you capture a standard from a golden family.",
            "Family Check", MessageBoxButton.OK, MessageBoxImage.Information);
    });

    // -------------------------------------------------------------------------
    // Scope
    // -------------------------------------------------------------------------

    private void Scope_Changed(object sender, RoutedEventArgs e) => Safe(UpdateScope);

    private void UpdateScope()
    {
        if (FolderBox == null) return;   // fired during InitializeComponent
        bool folder = FolderRadio.IsChecked == true;
        FolderBox.IsEnabled       = folder;
        BrowseButton.IsEnabled    = folder;
        SubfoldersCheck.IsEnabled = folder;
        UpdateButtons();
    }

    private void Browse_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description            = "Folder of families to check",
            UseDescriptionForTitle = true,
            ShowNewFolderButton    = false,
        };
        try { if (Directory.Exists(FolderBox.Text)) dlg.SelectedPath = FolderBox.Text; } catch { }
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            FolderBox.Text = dlg.SelectedPath;
    });

    // -------------------------------------------------------------------------
    // Run
    // -------------------------------------------------------------------------

    private void Run_Click(object sender, RoutedEventArgs e) => Safe(RunCore);

    private void RunCore()
    {
        if (_running) return;
        var std = Selected;
        if (std == null)
        {
            StatusText.Text = "Choose a standard first.";
            return;
        }

        _running = true;
        RunButton.IsEnabled = false;
        FixButton.IsEnabled = false;
        try
        {
            _reports.Clear();
            _rows.Clear();
            bool flex = FlexCheck.IsChecked == true;

            if (ThisFamilyRadio.IsChecked == true && _doc != null)
            {
                _batch = false;
                StatusText.Text = "Checking…";
                Pump();
                _reports.Add(CheckDocument(_doc, std, flex));
            }
            else
            {
                _batch = true;
                string folder = FolderBox.Text.Trim();
                if (!Directory.Exists(folder))
                {
                    StatusText.Text = "Choose a folder that exists.";
                    return;
                }
                var files = ListFamilies(folder, SubfoldersCheck.IsChecked == true);
                if (files.Count == 0)
                {
                    StatusText.Text = "No .rfa files in that folder.";
                    return;
                }

                int i = 0;
                foreach (var file in files)
                {
                    i++;
                    StatusText.Text = $"Checking {i} of {files.Count}: {Path.GetFileName(file)}…";
                    Pump();
                    _reports.Add(CheckFile(file, std, flex));
                }
            }

            ShowResults();
        }
        finally
        {
            _running = false;
            RunButton.IsEnabled = Selected != null;
        }
    }

    private static CheckReport CheckDocument(Document doc, FamilyStandard std, bool flex)
    {
        CheckReport rep;
        try
        {
            var snap = FamilyInspector.Read(doc);
            rep = FamilyChecker.Check(snap, std);
        }
        catch (Exception ex)
        {
            rep = new CheckReport { FamilyName = FamilyInspector.FamilyNameOf(doc), StandardName = std.Name };
            try { rep.FilePath = doc.PathName ?? string.Empty; } catch { }
            rep.Add(FindingSeverity.Error, FamilyChecker.SecInspector, string.Empty, "Could not read the family: " + ex.Message);
            return rep;
        }

        if (flex)
        {
            try { FamilyFlexTester.Run(doc, std, rep); }
            catch (Exception ex)
            {
                rep.Add(FindingSeverity.Error, FamilyChecker.SecFlex, string.Empty, "Flex tests failed to run: " + ex.Message);
            }
            rep.Sort();
        }
        return rep;
    }

    private CheckReport CheckFile(string file, FamilyStandard std, bool flex)
    {
        string name = Path.GetFileNameWithoutExtension(file);

        // Already open in Revit? Use that document and never close it.
        var open = FindOpenDocument(file);
        if (open != null)
        {
            var rep = CheckDocument(open, std, flex);
            rep.FilePath = file;
            return rep;
        }

        Document? d = null;
        try
        {
            d = _uiApp.Application.OpenDocumentFile(file);
            if (d == null || !d.IsFamilyDocument)
            {
                var rep = new CheckReport { FamilyName = name, FilePath = file, StandardName = std.Name };
                rep.Add(FindingSeverity.Info, FamilyChecker.SecInspector, string.Empty, "Not a family file — skipped.");
                return rep;
            }
            var report = CheckDocument(d, std, flex);
            report.FilePath = file;
            return report;
        }
        catch (Exception ex)
        {
            var rep = new CheckReport { FamilyName = name, FilePath = file, StandardName = std.Name };
            rep.Add(FindingSeverity.Error, FamilyChecker.SecInspector, string.Empty, "Could not open: " + ex.Message);
            return rep;
        }
        finally
        {
            try { d?.Close(false); } catch { }
        }
    }

    private Document? FindOpenDocument(string file)
    {
        try
        {
            foreach (Document d in _uiApp.Application.Documents)
            {
                string p;
                try { p = d.PathName ?? string.Empty; } catch { continue; }
                if (p.Length > 0 && string.Equals(Path.GetFullPath(p), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase))
                    return d;
            }
        }
        catch { }
        return null;
    }

    private static List<string> ListFamilies(string folder, bool subfolders)
    {
        var opt = subfolders ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        List<string> files;
        try { files = Directory.EnumerateFiles(folder, "*.rfa", opt).ToList(); }
        catch { files = new List<string>(); }
        return files
            .Where(f => !BackupFile.IsMatch(f))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Let WPF repaint the status line during a long synchronous run.</summary>
    private void Pump()
    {
        try { Dispatcher.Invoke(() => { }, DispatcherPriority.Background); } catch { }
    }

    // -------------------------------------------------------------------------
    // Results
    // -------------------------------------------------------------------------

    private void ShowResults()
    {
        RebuildRows();
        FamilyColumn.Visibility = _batch ? Visibility.Visible : Visibility.Collapsed;

        var std = Selected;
        string stdName = std?.Name ?? "?";
        if (_reports.Count == 0)
        {
            StatusText.Text = string.Empty;
        }
        else if (!_batch)
        {
            var r = _reports[0];
            StatusText.Text = $"{r.FamilyName} {(r.Passed ? "passes" : "fails")} the \"{stdName}\" standard — {r.Summary}."
                            + (r.Findings.Any(f => f.Fixable) ? "  Some parameter findings can be fixed automatically." : string.Empty);
        }
        else
        {
            int pass = _reports.Count(r => r.Passed);
            int errs = _reports.Sum(r => r.Errors), warns = _reports.Sum(r => r.Warnings);
            string text = $"{_reports.Count} families against \"{stdName}\": {pass} pass, {_reports.Count - pass} fail — {errs} error(s), {warns} warning(s).";
            string? written = TryWriteBatchReport(stdName);
            if (written != null) text += $"  Report written: {written}";
            StatusText.Text = text;
        }

        UpdateButtons();
    }

    private string? TryWriteBatchReport(string stdName)
    {
        try
        {
            string folder = FolderBox.Text.Trim();
            if (!Directory.Exists(folder)) return null;
            string path = Path.Combine(folder, "FamilyCheck.html");
            File.WriteAllText(path, FamilyCheckHtml.Build(stdName, _reports, includeInfo: InfoCheck.IsChecked == true));
            return path;
        }
        catch { return null; }
    }

    private void RebuildRows()
    {
        _rows.Clear();
        bool info = InfoCheck.IsChecked == true;
        foreach (var r in _reports)
        {
            foreach (var f in r.Findings)
            {
                if (!info && f.Severity == FindingSeverity.Info) continue;
                _rows.Add(new FindingRow(r.FamilyName, f));
            }
        }
    }

    private void InfoCheck_Changed(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (_reports == null || _rows == null) return;
        RebuildRows();
    });

    private void UpdateButtons()
    {
        if (FixButton == null || ReportButton == null) return;
        bool single = !_batch && ThisFamilyRadio.IsChecked == true && _doc != null;
        FixButton.IsEnabled    = single && _reports.Count == 1 && _reports[0].Findings.Any(f => f.Fixable);
        ReportButton.IsEnabled = _reports.Count > 0;
    }

    // -------------------------------------------------------------------------
    // Fix + report
    // -------------------------------------------------------------------------

    private void Fix_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        var std = Selected;
        if (std == null || _doc == null || _batch || _reports.Count != 1) return;

        var fixable = _reports[0].Findings.Where(f => f.Fixable).ToList();
        if (fixable.Count == 0) return;

        var preview = fixable.Take(12).Select(f => $"  • {f.Item}: {f.Message}");
        string more = fixable.Count > 12 ? $"\n  … and {fixable.Count - 12} more" : string.Empty;
        var answer = MessageBox.Show(this,
            $"Apply {fixable.Count} parameter fix(es) to {FamilyInspector.FamilyNameOf(_doc)}?\n\n"
          + string.Join("\n", preview) + more
          + "\n\nOne transaction — undo reverts all of it. Geometry is not changed.",
            "Family Check", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        var res = FamilyFixer.Apply(_doc, std, fixable);
        MessageBox.Show(this, res.Summary(), "Family Check",
            MessageBoxButton.OK, res.Failed.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);

        RunCore();
    });

    private void Report_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (_reports.Count == 0) return;
        string stdName = Selected?.Name ?? "Standard";
        string baseName = _batch
            ? (SafeFileName(Path.GetFileName(FolderBox.Text.Trim().TrimEnd('\\', '/'))) + " Family Check")
            : (SafeFileName(_reports[0].FamilyName) + " Family Check");

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title      = "Save Family Check report",
            Filter     = "HTML report (*.html)|*.html",
            FileName   = baseName + ".html",
            DefaultExt = ".html",
        };
        try
        {
            string? dir = _batch ? FolderBox.Text.Trim() : Path.GetDirectoryName(_reports[0].FilePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) dlg.InitialDirectory = dir;
        }
        catch { }

        if (dlg.ShowDialog(this) != true) return;
        File.WriteAllText(dlg.FileName, FamilyCheckHtml.Build(stdName, _reports, includeInfo: InfoCheck.IsChecked == true));
        StatusText.Text = $"Report saved: {dlg.FileName}";
        try { Process.Start(new ProcessStartInfo(dlg.FileName) { UseShellExecute = true }); } catch { }
    });

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static string CategoryOf(Document doc)
    {
        try { return doc.OwnerFamily?.FamilyCategory?.Name ?? string.Empty; }
        catch { return string.Empty; }
    }

    private static string SafeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Family";
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '-');
        return name;
    }

    private string? PromptName(string prompt, string initial)
    {
        var win = new Window
        {
            Title                 = "Capture standard",
            Owner                 = this,
            Width                 = 420,
            SizeToContent         = SizeToContent.Height,
            ResizeMode            = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar         = false,
            FontFamily            = FontFamily,
            FontSize              = FontSize,
        };
        var panel = new StackPanel { Margin = new Thickness(12) };
        panel.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) });
        var box = new TextBox { Text = initial, Height = 24, VerticalContentAlignment = VerticalAlignment.Center };
        panel.Children.Add(box);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var ok = new Button { Content = "Capture", IsDefault = true, MinWidth = 80, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(6, 0, 0, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 80, Padding = new Thickness(12, 4, 12, 4), Margin = new Thickness(6, 0, 0, 0) };
        ok.Click += (_, _) => { win.DialogResult = true; };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        win.Content = panel;
        box.SelectAll();
        box.Focus();
        return win.ShowDialog() == true ? box.Text : null;
    }

    private void Safe(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Family Check", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new System.Windows.Media.SolidColorBrush(WpfColor.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <summary>One grid row.</summary>
    public sealed class FindingRow
    {
        public FindingRow(string family, CheckFinding finding)
        {
            Family  = family;
            Finding = finding;
        }

        public string       Family  { get; }
        public CheckFinding Finding { get; }

        public string SeverityText => Finding.SeverityText;
        public string Section      => Finding.Section;
        public string Item         => Finding.Item;
        public string Message      => Finding.Message;

        public Brush SeverityBrush => Finding.Severity switch
        {
            FindingSeverity.Error   => ErrorBrush,
            FindingSeverity.Warning => WarningBrush,
            _                       => InfoBrush,
        };
    }
}
