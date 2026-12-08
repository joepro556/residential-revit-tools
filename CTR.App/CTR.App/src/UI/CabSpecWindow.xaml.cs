// =============================================================================
// CTR.App — CabSpec wizard window
// =============================================================================
// Modal (shown inside CabSpecCommand.Execute). The view-model holds every
// choice; this file routes clicks — tabs, tiles, BACK / NEXT, folder pickers,
// "Edit catalog" — and puts up a wait cursor while the master is read (the
// OVERRIDES / REVIEW tabs open it in the background). Handlers never throw:
// an exception escaping a WPF handler inside Revit kills Revit.
// =============================================================================

using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using CTR.App.CabSpec;
using CTR.App.UI.ViewModels;

namespace CTR.App.UI;

public partial class CabSpecWindow : Window
{
    /// <summary>Px per inch the TYPE tiles are drawn at (one scale for every tile, so sizes compare).</summary>
    public static double TileScale => CabSpecViewModel.TileScale;
    public static IValueConverter InchesToTilePx { get; } = new FuncConverter(v => v is double d ? d * TileScale + 2 : 0.0);
    public static IValueConverter NotVis { get; } = new FuncConverter(v => v is true ? Visibility.Collapsed : Visibility.Visible);

    internal CabSpecViewModel Vm { get; }

    internal CabSpecWindow(CabSpecViewModel vm)
    {
        Vm = vm;
        InitializeComponent();
        DataContext = vm;
    }

    // -------------------------------------------------------------------------
    // Navigation
    // -------------------------------------------------------------------------

    private void Step_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (sender is FrameworkElement { Tag: string tag } && Enum.TryParse(tag, out CabSpecStep step))
            Busy(() => Vm.GoTo(step));
    });

    private void Back_Click(object sender, RoutedEventArgs e) => Safe(() => Busy(Vm.Back));

    private void Next_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        bool done = false;
        Busy(() => done = Vm.Next());
        if (!done) return;
        Vm.Remember();
        DialogResult = true;
    });

    // -------------------------------------------------------------------------
    // Tiles
    // -------------------------------------------------------------------------

    private void TypeTile_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (sender is FrameworkElement { DataContext: CabTypeTileVm tile }) Vm.SelectType(tile);
    });

    private void StyleTile_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (sender is FrameworkElement { DataContext: StyleTileVm tile }) Vm.SelectStyle(tile);
    });

    // -------------------------------------------------------------------------
    // SIZE
    // -------------------------------------------------------------------------

    private void AddWidth_Click(object sender, RoutedEventArgs e) => Safe(() => Vm.AddWidth());

    private void AddWidth_KeyDown(object sender, KeyEventArgs e) => Safe(() =>
    {
        if (e.Key != Key.Enter) return;
        Vm.AddWidth();
        e.Handled = true;
    });

    // -------------------------------------------------------------------------
    // Folders / catalog
    // -------------------------------------------------------------------------

    private void Masters_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Folder with the CabSpec master families",
            InitialDirectory = Directory.Exists(Vm.MastersFolder) ? Vm.MastersFolder : "",
        };
        if (dlg.ShowDialog(this) == true) Vm.MastersFolder = dlg.FolderName;
    });

    private void Browse_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Save the generated family in",
            InitialDirectory = Directory.Exists(Vm.OutputFolder) ? Vm.OutputFolder : "",
        };
        if (dlg.ShowDialog(this) == true) Vm.OutputFolder = dlg.FolderName;
    });

    private void EditCatalog_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        string? path = CabSpecCatalog.PathIn(Vm.MastersFolder);
        if (path == null || !Directory.Exists(Vm.MastersFolder))
        {
            MessageBox.Show(this, "Pick the masters folder first.", "CabSpec", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!File.Exists(path))
        {
            var answer = MessageBox.Show(this,
                $"There is no {CabSpecCatalog.FileName} in the masters folder yet.\n\n"
              + "Write the built-in catalog there so it can be edited? CabSpec reads it the next time it opens.",
                "CabSpec", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK) return;
            File.WriteAllText(path, CabSpecCatalog.CreateDefault().ToJson());
        }
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    });

    // -------------------------------------------------------------------------

    /// <summary>Wait cursor around work that may open the master family.</summary>
    private static void Busy(Action action)
    {
        var old = Mouse.OverrideCursor;
        Mouse.OverrideCursor = Cursors.Wait;
        try { action(); }
        finally { Mouse.OverrideCursor = old; }
    }

    private void Safe(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            try
            {
                MessageBox.Show(this, ex.Message, "CabSpec", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch { /* never throw into Revit */ }
        }
    }

    private sealed class FuncConverter : IValueConverter
    {
        private readonly Func<object?, object> _f;
        public FuncConverter(Func<object?, object> f) => _f = f;
        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => _f(value);
        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
    }
}
