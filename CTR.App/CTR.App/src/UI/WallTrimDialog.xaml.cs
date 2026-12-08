// =============================================================================
// CTR.App — Auto Trim dialog (code-behind)
// =============================================================================
// MODAL (shown inside AutoTrimCommand.Execute; the "manual" mode is unused since
// the old Manual Trim became the modeless Manual Trim window, 2026-10-08), so
// every handler runs in the command's API context: the profile preview reads
// the family with ProfileReader (EditFamily, no transaction open) straight
// from the combo's SelectionChanged, and "…" loads a family in its own
// transaction. Nothing here writes to the model — the command runs the
// planner + generation transaction after the dialog returns true.
//
// The preview and the sweep share ONE affine map (ProfileMath.Build) so what
// the canvas shows is exactly what gets swept. Every handler is wrapped in
// Safe(): an exception escaping a WPF handler inside Revit is fatal.
// =============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Autodesk.Revit.DB;
using CTR.App.Casework;
using CTR.App.Trim;

namespace CTR.App.UI;

/// <summary>What the user asked for; the command turns it into a plan.</summary>
public sealed class WallTrimRequest
{
    public TrimMode         Mode           { get; init; }
    public ElementId        LevelId        { get; init; } = ElementId.InvalidElementId;
    public double           Elevation      { get; init; }
    public string           ProfileName    { get; init; } = "";
    public ElementId        ProfileId      { get; init; } = ElementId.InvalidElementId;
    /// <summary>raw profile → final (X out of the wall, Y up): the same map as FinalLoops.</summary>
    public Affine2          ProfileMap     { get; init; } = Affine2.Identity;
    public List<CurveLoop>  FinalLoops     { get; init; } = new();
    public ProfilePlacement Placement      { get; init; } = new();
    public ElementId        MaterialId     { get; init; } = ElementId.InvalidElementId;
    public bool             CutOpenings    { get; init; }
    public bool             WrapOpenings   { get; init; }
    public bool             IncludeColumns { get; init; }
    public bool             Replace        { get; init; }
}

/// <summary>How the command scoped the run from the selection.</summary>
public sealed record TrimScope(int SelectedRooms, int SelectedWalls);

public sealed record MaterialItem(ElementId Id, string Label)
{
    public override string ToString() => Label;
}

public partial class WallTrimDialog : Window
{
    private readonly Document         _doc;
    private readonly WallTrimSettings _settings;
    private readonly TrimScope        _scope;
    private readonly WallTrimLastUsed _last;

    private readonly Dictionary<ElementId, CrownProfile?> _profileCache = new();
    private CrownProfile? _profile;
    private List<List<(double x, double y)>> _rawPolys = new();

    // TRUE from the start: XAML-set values (Text="0", IsChecked="True") raise
    // their events during InitializeComponent, before later-named controls
    // (the preview canvas) and _doc exist — those must be ignored.
    private bool _suspend = true;
    private bool _elevationUserEdited;

    public WallTrimRequest? Result { get; private set; }


    public WallTrimDialog(Document doc, WallTrimSettings settings,
                          IReadOnlyList<LevelItem> levels, ElementId? defaultLevel,
                          TrimScope scope, IReadOnlyList<ProfileItem> profiles,
                          string? requiredFamily = null)   // unused since 2026-10-09 (no family to load)
    {
        InitializeComponent();
        _doc      = doc;
        _settings = settings;
        _scope    = scope;
        _last     = WallTrimLastUsed.Load();

        LevelCombo.ItemsSource       = levels;
        LevelCombo.DisplayMemberPath = nameof(LevelItem.Name);
        LevelCombo.SelectedItem      = levels.FirstOrDefault(l => defaultLevel != null && l.Id == defaultLevel)
                                    ?? levels.FirstOrDefault();

        if (scope.SelectedRooms > 0)
        {
            LevelCombo.IsEnabled = false;
            ScopeText.Text = $"{scope.SelectedRooms} selected room(s) will be trimmed (their own levels).";
        }
        else if (scope.SelectedWalls > 0)
        {
            ScopeText.Text = $"{scope.SelectedWalls} selected wall(s): only the rooms they bound on this level, and only along those walls.";
        }
        else
        {
            ScopeText.Text = "Every room on this level. Select rooms or walls before running to limit the scope.";
        }

        MaterialCombo.Items.Add(new MaterialItem(ElementId.InvalidElementId, "(By category)"));
        foreach (var m in new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>()
                     .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase))
            MaterialCombo.Items.Add(new MaterialItem(m.Id, m.Name));
        MaterialCombo.SelectedIndex = 0;

        // Hosted-sweep trim never wraps reveals through jamb-less openings.
        WrapOpeningsBox.IsChecked  = false;
        WrapOpeningsBox.Visibility = System.Windows.Visibility.Collapsed;

        ProfileCombo.ItemsSource       = profiles;
        ProfileCombo.DisplayMemberPath = nameof(ProfileItem.Label);
        AnchorXCombo.SelectedIndex = 0;
        AnchorYCombo.SelectedIndex = 0;

        _suspend = false;
        ApplyModeDefaults(TrimMode.Base);
        if (ProfileCombo.SelectedItem == null && profiles.Count > 0)
            ProfileCombo.SelectedIndex = 0;

        Loaded += (_, _) => Safe(RenderPreview);
    }

    private TrimMode Mode => CrownRadio.IsChecked == true ? TrimMode.Crown : TrimMode.Base;

    // -------------------------------------------------------------------------
    // Mode / level / elevation
    // -------------------------------------------------------------------------

    private void Mode_Changed(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (_suspend || !IsLoaded) return;
        ApplyModeDefaults(Mode);
    });

    private void Level_Changed(object sender, SelectionChangedEventArgs e) => Safe(() =>
    {
        if (_suspend) return;
        if (Mode == TrimMode.Crown && !_elevationUserEdited) PrefillElevation(TrimMode.Crown);
    });

    private void Elevation_Changed(object sender, TextChangedEventArgs e) => Safe(() =>
    {
        if (_suspend) return;
        _elevationUserEdited = true;
        UpdateGenerateEnabled();
    });

    /// <summary>Mode defaults, then whatever the user last generated that mode with.</summary>
    private void ApplyModeDefaults(TrimMode mode)
    {
        _suspend = true;
        try
        {
            bool crown = mode == TrimMode.Crown;
            ElevationHint.Text = crown ? "ceiling height above the level" : "above the level (0 = floor)";
            AnchorYCombo.SelectedIndex = crown ? 2 : 0;   // top at the ceiling / bottom on the floor
            AnchorXCombo.SelectedIndex = 0;
            RotationBox.Text = "0";
            FlipHBox.IsChecked = false;
            FlipVBox.IsChecked = false;
            OffsetXBox.Text = "0";
            OffsetYBox.Text = "0";
            CutOpeningsBox.IsChecked = !crown;
            WrapOpeningsBox.IsChecked = !crown;
            IncludeColumnsBox.IsChecked = true;
            ReplaceBox.IsChecked = true;
            _elevationUserEdited = false;
            PrefillElevation(mode);

            var mem = _last.For(mode);
            if (mem.Profile != null)
            {
                var item = (ProfileCombo.ItemsSource as IEnumerable<ProfileItem>)?
                    .FirstOrDefault(p => string.Equals(p.Label, mem.Profile, StringComparison.OrdinalIgnoreCase));
                if (item != null) ProfileCombo.SelectedItem = item;
            }
            var pl = mem.Placement;
            RotationBox.Text = pl.RotationDeg.ToString("0.##", CultureInfo.InvariantCulture);
            FlipHBox.IsChecked = pl.FlipH;
            FlipVBox.IsChecked = pl.FlipV;
            OffsetXBox.Text = LengthText.Inches(pl.OffsetX);
            OffsetYBox.Text = LengthText.Inches(pl.OffsetY);
            if (mem.Profile != null)
            {
                AnchorXCombo.SelectedIndex = (int)pl.AnchorX;
                AnchorYCombo.SelectedIndex = (int)pl.AnchorY;
            }
            if (mem.Elevation != null) ElevationBox.Text = LengthText.Format(_doc, mem.Elevation.Value);
            if (mem.Material != null)
            {
                var mi = MaterialCombo.Items.OfType<MaterialItem>()
                    .FirstOrDefault(m => string.Equals(m.Label, mem.Material, StringComparison.OrdinalIgnoreCase));
                if (mi != null) MaterialCombo.SelectedItem = mi;
            }
            if (mem.CutOpenings    != null) CutOpeningsBox.IsChecked    = mem.CutOpenings;
            if (mem.WrapOpenings   != null) WrapOpeningsBox.IsChecked   = mem.WrapOpenings;
            if (mem.IncludeColumns != null) IncludeColumnsBox.IsChecked = mem.IncludeColumns;
            if (mem.Replace        != null) ReplaceBox.IsChecked        = mem.Replace;
        }
        finally
        {
            _suspend = false;
        }
        LoadSelectedProfile();
        RenderPreview();
        UpdateGenerateEnabled();
    }

    private void PrefillElevation(TrimMode mode)
    {
        bool was = _suspend;
        _suspend = true;
        try
        {
            if (mode == TrimMode.Base)
            {
                ElevationBox.Text = "0";
                return;
            }
            var level = LevelCombo.SelectedItem as LevelItem;
            double h = level != null ? RoomTrimPlanner.TypicalRoomHeight(_doc, level.Id) : 8.0;
            ElevationBox.Text = LengthText.Format(_doc, h);
        }
        finally
        {
            _suspend = was;
        }
    }

    // -------------------------------------------------------------------------
    // Profile
    // -------------------------------------------------------------------------

    private void Profile_Changed(object sender, SelectionChangedEventArgs e) => Safe(() =>
    {
        if (_suspend) return;
        LoadSelectedProfile();
        RenderPreview();
        UpdateGenerateEnabled();
    });

    /// <summary>Read (and cache) the selected profile's loops. API context.</summary>
    private void LoadSelectedProfile()
    {
        _profile  = null;
        _rawPolys = new();
        if (ProfileCombo.SelectedItem is not ProfileItem item)
        {
            ProfileStatus.Text = "No profile families are loaded — use … to load one.";
            return;
        }

        if (!_profileCache.TryGetValue(item.Id, out var profile))
        {
            profile = null;
            if (_doc.GetElement(item.Id) is FamilySymbol symbol)
            {
                profile = ProfileReader.Read(_doc, symbol, out string? err);
                if (profile == null) ProfileStatus.Text = err ?? "Could not read the profile.";
            }
            _profileCache[item.Id] = profile;
        }

        _profile = profile;
        if (profile == null)
        {
            if (string.IsNullOrEmpty(ProfileStatus.Text)) ProfileStatus.Text = "Could not read the profile.";
            return;
        }
        _rawPolys = ProfileMath.Tessellate(profile.Loops);
        ProfileStatus.Text = profile.Warnings.Count > 0
            ? string.Join(" ", profile.Warnings)
            : $"{profile.Loops.Count} closed loop(s).";
    }

    private void LoadProfile_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title  = "Load Profile Family",
            Filter = "Revit Family (*.rfa)|*.rfa",
        };
        if (dlg.ShowDialog(this) != true) return;

        Family? loaded = null;
        try
        {
            using var t = new Transaction(_doc, "CT | Revit — Load Profile");
            t.Start();
            _doc.LoadFamily(dlg.FileName, new OverwriteFamilyLoadOptions(), out loaded);
            t.Commit();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Load Profile", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var profiles = ProfileCatalog.CollectProfiles(_doc);
        ElementId? select = null;
        if (loaded != null)
        {
            bool isProfile = false;
            try { isProfile = loaded.FamilyCategory?.Id.Value == (long)BuiltInCategory.OST_ProfileFamilies; } catch { }
            if (!isProfile)
                MessageBox.Show(this, $"\"{loaded.Name}\" was loaded but is not a Profile family, so it is not listed here.",
                                "Load Profile", MessageBoxButton.OK, MessageBoxImage.Information);
            else
            {
                try { select = loaded.GetFamilySymbolIds().FirstOrDefault(); } catch { }
                if (select != null) _profileCache.Remove(select);
            }
        }

        _suspend = true;
        ProfileCombo.ItemsSource = profiles;
        ProfileCombo.SelectedItem = profiles.FirstOrDefault(p => select != null && p.Id == select)
                                 ?? profiles.FirstOrDefault();
        _suspend = false;
        LoadSelectedProfile();
        RenderPreview();
        UpdateGenerateEnabled();
    });

    // -------------------------------------------------------------------------
    // Placement + preview
    // -------------------------------------------------------------------------

    private void Placement_Changed(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (_suspend) return;
        RenderPreview();
    });

    private void RotateCcw_Click(object sender, RoutedEventArgs e) => Safe(() => Rotate(+90));
    private void RotateCw_Click (object sender, RoutedEventArgs e) => Safe(() => Rotate(-90));

    private void Rotate(double delta)
    {
        double r = ParseDouble(RotationBox.Text) + delta;
        r = ((r % 360) + 360) % 360;
        RotationBox.Text = r.ToString("0.##", CultureInfo.InvariantCulture);   // triggers Placement_Changed
    }

    private void Preview_SizeChanged(object sender, SizeChangedEventArgs e) => Safe(RenderPreview);

    private ProfilePlacement CurrentPlacement()
    {
        LengthText.TryParse(_doc, OffsetXBox.Text, out double ox);
        LengthText.TryParse(_doc, OffsetYBox.Text, out double oy);
        return new ProfilePlacement
        {
            RotationDeg = ParseDouble(RotationBox.Text),
            FlipH       = FlipHBox.IsChecked == true,
            FlipV       = FlipVBox.IsChecked == true,
            OffsetX     = ox,
            OffsetY     = oy,
            AnchorX     = (ProfileAnchorX)Math.Max(0, AnchorXCombo.SelectedIndex),
            AnchorY     = (ProfileAnchorY)Math.Max(0, AnchorYCombo.SelectedIndex),
        };
    }

    private static double ParseDouble(string? s) =>
        double.TryParse((s ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;

    private void RenderPreview()
    {
        if (PreviewCanvas == null || PreviewDims == null || _doc == null) return;
        string refLabel = Mode == TrimMode.Crown ? "Ceiling (elevation)" : "Floor (elevation)";
        if (_rawPolys.Count == 0)
        {
            ProfilePreviewRenderer.Render(PreviewCanvas, Array.Empty<IReadOnlyList<(double, double)>>(), refLabel);
            PreviewDims.Text = "";
            return;
        }
        var map    = ProfileMath.Build(CurrentPlacement(), _rawPolys);
        var polys  = ProfileMath.TransformPolylines(_rawPolys, map);
        var bounds = ProfileMath.BoundsOf(polys);
        ProfilePreviewRenderer.Render(PreviewCanvas,
            polys.Select(p => (IReadOnlyList<(double, double)>)p).ToList(), refLabel);
        PreviewDims.Text = $"{LengthText.Format(_doc, bounds.Width)} deep  ×  {LengthText.Format(_doc, bounds.Height)} high";
    }

    // -------------------------------------------------------------------------
    // Generate
    // -------------------------------------------------------------------------

    private void UpdateGenerateEnabled()
    {
        if (GenerateButton == null || LevelCombo == null || ElevationBox == null || _doc == null) return;
        bool ok = _profile != null && _rawPolys.Count > 0
               && LevelCombo.SelectedItem is LevelItem
               && LengthText.TryParse(_doc, ElevationBox.Text, out _);
        GenerateButton.IsEnabled = ok;
    }

    internal static Family? FindFamily(Document doc, string name) =>
        new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>()
            .FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase));


    private void Generate_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (_profile == null || LevelCombo.SelectedItem is not LevelItem level) return;
        if (!LengthText.TryParse(_doc, ElevationBox.Text, out double elevation))
        {
            MessageBox.Show(this, "Enter the elevation as a length, e.g. 0, 8', 96\".", "Auto Trim",
                            MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var placement = CurrentPlacement();
        var map       = ProfileMath.Build(placement, _rawPolys);
        List<CurveLoop> finalLoops;
        try
        {
            finalLoops = ProfileMath.TransformLoops(_profile.Loops, map);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "The profile could not be placed: " + ex.Message, "Auto Trim",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var material = MaterialCombo.SelectedItem as MaterialItem;
        Result = new WallTrimRequest
        {
            Mode           = Mode,
            LevelId        = level.Id,
            Elevation      = elevation,
            ProfileName    = _profile.Name,
            ProfileId      = (ProfileCombo.SelectedItem as ProfileItem)?.Id ?? ElementId.InvalidElementId,
            ProfileMap     = map,
            FinalLoops     = finalLoops,
            Placement      = placement,
            MaterialId     = material?.Id ?? ElementId.InvalidElementId,
            CutOpenings    = CutOpeningsBox.IsChecked == true,
            WrapOpenings   = WrapOpeningsBox.IsChecked == true,
            IncludeColumns = IncludeColumnsBox.IsChecked == true,
            Replace        = ReplaceBox.IsChecked == true,
        };

        // Remember for next time (per mode).
        var mem = _last.For(Mode);
        mem.Profile        = (ProfileCombo.SelectedItem as ProfileItem)?.Label;
        mem.Placement      = placement.Clone();
        mem.Elevation      = elevation;
        mem.Material       = material != null && material.Id != ElementId.InvalidElementId ? material.Label : null;
        mem.CutOpenings    = Result.CutOpenings;
        mem.WrapOpenings   = Result.WrapOpenings;
        mem.IncludeColumns = Result.IncludeColumns;
        mem.Replace        = Result.Replace;
        _last.Save();

        DialogResult = true;
        Close();
    });

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    /// <summary>Never let an exception escape a WPF handler inside Revit.</summary>
    private void Safe(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            try
            {
                MessageBox.Show(this, ex.Message, "Auto Trim", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch { /* give up quietly */ }
        }
    }
}
