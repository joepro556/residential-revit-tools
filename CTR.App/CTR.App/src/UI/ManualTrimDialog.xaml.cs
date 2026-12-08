// =============================================================================
// CTR.App — Manual Trim dialog (code-behind)
// =============================================================================
// Crown Molding + the old Manual Trim folded into one tool (2026-10-08,
// named Manual Trim 2026-10-09). MODELESS
// (Swap Family / Crown Molding pattern): Revit stays interactive while the
// window is open, which is what lets "> Sketch Lines" hand the user Revit's
// own Model Line tool and come back with "✓ Finish Sketch", and lets
// "> Pick Walls" / "> Pick Edges" call Selection.PickObject(s). Everything
// that needs the API — picks, loading families, reading a profile, the
// generate transaction — is queued onto a DelegateExternalEventHandler and
// run by Revit in a fresh, valid context.
//
// NO Document reads on the WPF side: the combos bind snapshots built in the
// command's Execute (levels, materials, profiles, typical room heights), the
// elevation / offset boxes parse and format through a Units object taken
// there (LengthText's Units overloads), and the profile loops are cached per
// profile the first time they are read (EditFamily, outside any txn).
//
// Path sources add up: sketch lines (DocumentChanged collects the added
// CurveElements, deletions drop them), picked walls (wall + side, appended
// per pick session) and picked casework edges (a pick replaces the set).
// Generate → MoldingPlanner (all three → trim records, corners marked
// across sources) → MoldingPlacer → TrimSweeps (one hosted sweep per
// connected run, one transaction, sketch lines deleted) → results dialog.
// The window STAYS OPEN after a successful Generate with the path cleared,
// so base and crown can be run back to back; Close ends it.
//
// Every handler is wrapped in Safe(): an exception escaping a WPF handler
// inside Revit is fatal. The Close button is NOT IsCancel — Finish / Discard
// post Esc to Revit's window to end its drawing tool, and an Esc-sensitive
// button here would close the dialog instead (Crown Molding field round 6).
// KeyboardMessageGuard keeps Revit's pump from eating Delete / Esc / typing
// aimed at the text boxes (the Logic Graph lesson).
// =============================================================================

using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using CTR.App.Casework;
using CTR.App.Trim;
// Autodesk.Revit.Exceptions.OperationCanceledException is NOT the BCL one.
using RevitExceptions = Autodesk.Revit.Exceptions;

namespace CTR.App.UI;

public partial class ManualTrimDialog : Window
{
    private const string DialogTitle = "Manual Trim";

    private readonly UIApplication _uiApp;
    /// <summary>Stable per-model key (ProjectInformation.UniqueId) — see Swap Family.</summary>
    private readonly string _docId;
    /// <summary>The project's Units, snapshotted in the command's API context for the text boxes.</summary>
    private readonly Units? _units;

    private readonly DelegateExternalEventHandler _handler;
    private readonly ExternalEvent                _externalEvent;

    private readonly WallTrimSettings _settings;
    private readonly WallTrimLastUsed _last;
    /// <summary>Median room height per level (feet), for the crown prefill — snapshotted.</summary>
    private readonly Dictionary<ElementId, double> _typicalHeight = new();

    private readonly Dictionary<ElementId, CrownProfile?> _profileCache = new();
    private CrownProfile? _profile;
    private List<List<(double x, double y)>> _rawPolys = new();
    /// <summary>Only during construction (an API context): profile reads happen inline.</summary>
    private Document? _ctorDoc;

    // TRUE from the start: XAML-set values raise their events during
    // InitializeComponent, before later-named controls and fields exist.
    private bool _suspend = true;
    private bool _elevationUserEdited;
    private bool _prefilling;


    // ---- the path ----
    private readonly List<MoldingWallPick> _walls = new();
    private List<Reference> _edges = new();
    private int _edgeHosts;
    /// <summary>Lines drawn after "> Sketch Lines" (added CurveElements; deletions drop them).</summary>
    private readonly HashSet<ElementId> _sketchIds = new();
    private int  _sketchCount;
    private bool _sketchWatching;
    private bool _sketching;
    private bool _busy;
    private bool _closed;

    private KeyboardMessageGuard? _keyGuard;

    /// <summary>Last folder browsed for a .rfa, remembered for the session.</summary>
    private static string? _lastLoadDir;

    /// <summary>Construct INSIDE the command's Execute (API context): the snapshots are taken here.</summary>
    public ManualTrimDialog(UIApplication uiApp, Document doc, WallTrimSettings settings,
                         IReadOnlyList<LevelItem> levels, ElementId? defaultLevel,
                         IReadOnlyList<ProfileItem> profiles)
    {
        InitializeComponent();

        _uiApp    = uiApp;
        _docId    = DocumentIdentity(doc);
        _settings = settings;
        _last     = WallTrimLastUsed.Load();
        _ctorDoc  = doc;
        try { _units = doc.GetUnits(); } catch { _units = null; }

        _handler       = new DelegateExternalEventHandler(DialogTitle);
        _externalEvent = ExternalEvent.Create(_handler);

        // ---- snapshots ----------------------------------------------------------
        LevelCombo.ItemsSource       = levels;
        LevelCombo.DisplayMemberPath = nameof(LevelItem.Name);
        LevelCombo.SelectedItem      = levels.FirstOrDefault(l => defaultLevel != null && l.Id == defaultLevel)
                                    ?? levels.FirstOrDefault();
        foreach (var l in levels)
        {
            try { _typicalHeight[l.Id] = RoomTrimPlanner.TypicalRoomHeight(doc, l.Id); }
            catch { _typicalHeight[l.Id] = 8.0; }
        }

        MaterialCombo.Items.Add(new MaterialItem(ElementId.InvalidElementId, "(By category)"));
        foreach (var m in new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>()
                     .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase))
            MaterialCombo.Items.Add(new MaterialItem(m.Id, m.Name));
        MaterialCombo.SelectedIndex = 0;

        ProfileCombo.ItemsSource       = profiles;
        ProfileCombo.DisplayMemberPath = nameof(ProfileItem.Label);
        AnchorXCombo.SelectedIndex = 0;
        AnchorYCombo.SelectedIndex = 0;


        _suspend = false;
        ApplyModeDefaults(TrimMode.Base);
        if (ProfileCombo.SelectedItem == null && profiles.Count > 0)
            ProfileCombo.SelectedIndex = 0;   // Profile_Changed reads it inline (ctor context)
        _ctorDoc = null;

        Loaded += (_, _) => Safe(RenderPreview);
        Closed += (_, _) =>
        {
            _closed = true;
            try { _keyGuard?.Dispose(); _keyGuard = null; } catch { }
            // Unsubscribing DocumentChanged needs an API context, so it's a
            // queued op — and the ExternalEvent must outlive it.
            if (_sketchWatching)
            {
                _handler.Queue(app =>
                {
                    StopSketchWatch(app);
                    _externalEvent.Dispose();
                });
                _externalEvent.Raise();
            }
            else
            {
                _externalEvent.Dispose();
            }
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Modeless window with text boxes: without the guard Revit's pump
        // pre-translates Delete / Esc against ITS shortcuts while the user types.
        try { _keyGuard = new KeyboardMessageGuard(this); } catch { /* typing still mostly works */ }
    }

    private TrimMode Mode => CrownRadio.IsChecked == true ? TrimMode.Crown : TrimMode.Base;
    private LevelItem? SelectedLevel => LevelCombo.SelectedItem as LevelItem;

    // -------------------------------------------------------------------------
    // ExternalEvent plumbing
    // -------------------------------------------------------------------------

    private static string DocumentIdentity(Document doc) => doc.ProjectInformation.UniqueId;

    private void OnUiThread(Action action) => Dispatcher.Invoke(action);

    /// <summary>
    /// Queue <paramref name="work"/> onto Revit's event dispatch in a valid
    /// API context, guarded against the user having switched documents.
    /// </summary>
    private void RunInRevit(Action<Document> work)
    {
        _handler.Queue(app =>
        {
            if (_closed) return;
            var active = app.ActiveUIDocument?.Document;
            if (active == null || DocumentIdentity(active) != _docId)
            {
                TaskDialog.Show(DialogTitle,
                    "The active document changed. Reopen Manual Trim for the current model.");
                OnUiThread(() => { _busy = false; RestoreWindow(); UpdateButtons(); });
                return;
            }
            try { work(active); }
            catch (Exception ex)
            {
                new TaskDialog(DialogTitle + " — Error")
                {
                    MainInstruction = "Manual Trim failed.",
                    MainContent     = ex.Message,
                    ExpandedContent = ex.ToString(),
                }.Show();
                OnUiThread(() => { _busy = false; RestoreWindow(); UpdateButtons(); });
            }
        });
        _externalEvent.Raise();
    }

    private void RestoreWindow()
    {
        if (_closed) return;
        if (!IsVisible) Show();
        Activate();
    }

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
        UpdateButtons();
    });

    private void Elevation_Changed(object sender, TextChangedEventArgs e) => Safe(() =>
    {
        if (_suspend || _prefilling) return;
        _elevationUserEdited = true;
        UpdateButtons();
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
            if (mem.Elevation != null) ElevationBox.Text = LengthText.Format(_units, mem.Elevation.Value);
            if (mem.Material != null)
            {
                var mi = MaterialCombo.Items.OfType<MaterialItem>()
                    .FirstOrDefault(m => string.Equals(m.Label, mem.Material, StringComparison.OrdinalIgnoreCase));
                if (mi != null) MaterialCombo.SelectedItem = mi;
            }
            if (mem.CutOpenings != null) CutOpeningsBox.IsChecked = mem.CutOpenings;
        }
        finally
        {
            _suspend = false;
        }
        LoadSelectedProfile();
        RenderPreview();
        UpdateButtons();
    }

    /// <summary>Base: the floor. Crown: the level's typical room height (a cabinet top may replace it later).</summary>
    private void PrefillElevation(TrimMode mode)
    {
        bool was = _suspend;
        _suspend = true; _prefilling = true;
        try
        {
            if (mode == TrimMode.Base) { ElevationBox.Text = "0"; return; }
            var level = SelectedLevel;
            double h = level != null && _typicalHeight.TryGetValue(level.Id, out double th) ? th : 8.0;
            ElevationBox.Text = LengthText.Format(_units, h);
        }
        finally
        {
            _suspend = was; _prefilling = false;
        }
    }

    /// <summary>
    /// Crown only: a cabinet top (absolute Z) suggested by a sketch line or
    /// a picked edge replaces the typical-height prefill unless the user
    /// already typed an elevation. Call from a queued op (formatting is
    /// Units-based, so any context works).
    /// </summary>
    private void PrefillFromCasework(double absoluteZ)
    {
        OnUiThread(() =>
        {
            if (_closed || Mode != TrimMode.Crown || _elevationUserEdited) return;
            var level = SelectedLevel;
            if (level == null) return;
            _prefilling = true;
            try { ElevationBox.Text = LengthText.Format(_units, absoluteZ - level.Elevation); }
            finally { _prefilling = false; }
            UpdateButtons();
        });
    }

    // -------------------------------------------------------------------------
    // Profile
    // -------------------------------------------------------------------------

    private void Profile_Changed(object sender, SelectionChangedEventArgs e) => Safe(() =>
    {
        if (_suspend) return;
        LoadSelectedProfile();
        RenderPreview();
        UpdateButtons();
    });

    /// <summary>
    /// Show the selected profile from the cache; on a miss read it (EditFamily)
    /// inline during construction, else through a queued op and re-render.
    /// </summary>
    private void LoadSelectedProfile()
    {
        _profile  = null;
        _rawPolys = new();
        if (ProfileCombo.SelectedItem is not ProfileItem item)
        {
            ProfileStatus.Text = "No profile families are loaded — use … to load one.";
            return;
        }

        if (_profileCache.TryGetValue(item.Id, out var cached))
        {
            ApplyProfile(cached, null);
            return;
        }

        if (_ctorDoc != null)
        {
            ReadProfileInto(_ctorDoc, item.Id, out var p, out string? err);
            ApplyProfile(p, err);
            return;
        }

        ProfileStatus.Text = "Reading the profile…";
        RunInRevit(doc =>
        {
            ReadProfileInto(doc, item.Id, out var p, out string? err);
            OnUiThread(() =>
            {
                // Still the selected one? (the user may have moved on)
                if ((ProfileCombo.SelectedItem as ProfileItem)?.Id != item.Id) return;
                ApplyProfile(p, err);
                RenderPreview();
                UpdateButtons();
            });
        });
    }

    /// <summary>Read + cache one profile. API context (EditFamily, no transaction open).</summary>
    private void ReadProfileInto(Document doc, ElementId id, out CrownProfile? profile, out string? error)
    {
        profile = null; error = null;
        if (doc.GetElement(id) is FamilySymbol symbol)
            profile = ProfileReader.Read(doc, symbol, out error);
        else
            error = "The profile is no longer in the project.";
        _profileCache[id] = profile;
    }

    private void ApplyProfile(CrownProfile? profile, string? error)
    {
        _profile = profile;
        if (profile == null)
        {
            _rawPolys = new();
            ProfileStatus.Text = error ?? "Could not read the profile.";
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
            Title            = "Load Profile Family",
            Filter           = "Revit Family (*.rfa)|*.rfa",
            CheckFileExists  = true,
            InitialDirectory = _lastLoadDir is { Length: > 0 } d && Directory.Exists(d) ? d : string.Empty,
        };
        if (dlg.ShowDialog(this) != true) return;
        _lastLoadDir = Path.GetDirectoryName(dlg.FileName);
        string path  = dlg.FileName;

        _busy = true; UpdateButtons();
        RunInRevit(doc =>
        {
            Family? loaded = null;
            try
            {
                using var t = new Transaction(doc, "CT | Revit — Load Profile");
                t.Start();
                doc.LoadFamily(path, new OverwriteFamilyLoadOptions(), out loaded);
                t.Commit();
            }
            catch (Exception ex)
            {
                TaskDialog.Show(DialogTitle + " — Load Failed", ex.Message);
                OnUiThread(() => { _busy = false; UpdateButtons(); Activate(); });
                return;
            }

            ElementId? select = null;
            if (loaded == null)
            {
                TaskDialog.Show(DialogTitle,
                    $"\"{Path.GetFileNameWithoutExtension(path)}\" was not loaded. It may already exist in the project.");
            }
            else
            {
                bool isProfile = false;
                try { isProfile = loaded.FamilyCategory?.Id.Value == (long)BuiltInCategory.OST_ProfileFamilies; } catch { }
                if (!isProfile)
                    TaskDialog.Show(DialogTitle,
                        $"\"{loaded.Name}\" was loaded but is not a Profile family, so it is not listed here.");
                else
                {
                    try { select = loaded.GetFamilySymbolIds().FirstOrDefault(); } catch { }
                    if (select != null) _profileCache.Remove(select);
                }
            }

            var profiles = ProfileCatalog.CollectProfiles(doc);
            OnUiThread(() =>
            {
                var keep = select ?? (ProfileCombo.SelectedItem as ProfileItem)?.Id;
                _suspend = true;
                ProfileCombo.ItemsSource  = profiles;
                ProfileCombo.SelectedItem = profiles.FirstOrDefault(p => keep != null && p.Id == keep)
                                         ?? profiles.FirstOrDefault();
                _suspend = false;
                _busy = false;
                LoadSelectedProfile();
                RenderPreview();
                UpdateButtons();
                Activate();
            });
        });
    });

    // -------------------------------------------------------------------------
    // Trim family
    // -------------------------------------------------------------------------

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
        LengthText.TryParse(_units, OffsetXBox.Text, out double ox);
        LengthText.TryParse(_units, OffsetYBox.Text, out double oy);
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
        if (PreviewCanvas == null || PreviewDims == null) return;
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
        PreviewDims.Text = $"{LengthText.Format(_units, bounds.Width)} deep  ×  {LengthText.Format(_units, bounds.Height)} high";
    }

    // -------------------------------------------------------------------------
    // Path: sketch (Revit's own Draw panel via the Model Line tool)
    // -------------------------------------------------------------------------

    /// <summary>
    /// "> Sketch Lines": post Revit's Model Line command so the user gets the
    /// standard Draw panel, and watch DocumentChanged for the curves they add.
    /// The same button becomes "✓ Finish Sketch", which leaves the Model Line
    /// tool (Esc to Revit) and stops watching. Generate is disabled while
    /// sketching, like a sketch mode that must be finished first.
    /// </summary>
    private void Sketch_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (!_sketching)
        {
            SetSketching(true);
            RunInRevit(doc =>
            {
                if (!_sketchWatching)
                {
                    _uiApp.Application.DocumentChanged += OnDocumentChanged;
                    _sketchWatching = true;
                }
                _uiApp.PostCommand(RevitCommandId.LookupPostableCommandId(PostableCommand.ModelLine));
            });
        }
        else
        {
            LeaveDrawingTool();
            SetSketching(false);
            RunInRevit(doc => StopSketchWatch(_uiApp));
        }
    });

    /// <summary>
    /// End Revit's active drawing tool with Esc and bring this window back
    /// once those keystrokes have been processed (Revit must hold focus while
    /// they are, or WPF routes them to this window instead).
    /// </summary>
    private void LeaveDrawingTool()
    {
        RevitKeys.SendEscape(2);
        Dispatcher.BeginInvoke(new Action(() => { if (!_closed) { Show(); Activate(); } }),
            System.Windows.Threading.DispatcherPriority.ApplicationIdle);
    }

    /// <summary>"✕ Discard": leave the tool and delete every line drawn in this sketch.</summary>
    private void DiscardSketch_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        LeaveDrawingTool();
        SetSketching(false);
        RunInRevit(doc =>
        {
            StopSketchWatch(_uiApp);
            var ids = _sketchIds.Where(id => doc.GetElement(id) != null).ToList();
            _sketchIds.Clear();
            if (ids.Count > 0)
            {
                try
                {
                    using var t = new Transaction(doc, "CT | Revit — Discard Manual Trim Sketch");
                    t.Start();
                    doc.Delete(ids);
                    t.Commit();
                }
                catch (Exception ex)
                {
                    TaskDialog.Show(DialogTitle, $"The sketch lines could not be deleted: {ex.Message}");
                }
            }
            OnUiThread(() => { _sketchCount = 0; UpdatePathStatus(); Activate(); });
        });
    });

    private void SetSketching(bool on)
    {
        _sketching = on;
        SketchButton.Content = on ? "✓ Finish Sketch" : "> Sketch Lines";
        SketchButton.ToolTip = on
            ? "Leave the Model Line tool and keep the lines drawn so far as the molding path."
            : "Start Revit's Model Line tool. Draw the molding's path with the standard Draw tools (lines, chains, pick lines…), then click ✓ Finish Sketch. The lines are removed when the molding is generated.";
        DiscardSketchButton.Visibility = on ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        SetCollapsed(on);
        UpdatePathStatus();
        UpdateButtons();
    }

    /// <summary>
    /// While sketching, only the Path group is shown (user request
    /// 2026-10-09: the other inputs are unavailable then, and the full
    /// window hid too much of the view). SizeToContent brings the height
    /// down; the width stays so the window does not jump.
    /// </summary>
    private void SetCollapsed(bool on)
    {
        var v = on ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
        IntroText.Visibility       = v;
        MoldingGroup.Visibility    = v;
        ProfileGroup.Visibility    = v;
        PreviewGroup.Visibility    = v;
        GapCol.Width     = new GridLength(on ? 0 : 16);
        PreviewCol.Width = new GridLength(on ? 0 : 340);
    }

    private void StopSketchWatch(UIApplication app)
    {
        if (!_sketchWatching) return;
        try { app.Application.DocumentChanged -= OnDocumentChanged; } catch { /* already gone */ }
        _sketchWatching = false;
    }

    /// <summary>Runs after every transaction — must never throw.</summary>
    private void OnDocumentChanged(object? sender, Autodesk.Revit.DB.Events.DocumentChangedEventArgs e)
    {
        try
        {
            if (_closed) return;
            var doc = e.GetDocument();
            if (doc == null || DocumentIdentity(doc) != _docId) return;

            bool changed = false;
            foreach (var id in e.GetAddedElementIds())
            {
                if (doc.GetElement(id) is not CurveElement ce || !_sketchIds.Add(id)) continue;
                changed = true;
                // First line of a crown sketch along cabinets: suggest the cabinet top.
                if (_sketchIds.Count == 1 && ce.GeometryCurve is { IsBound: true } c
                    && CrownPathBuilder.SuggestTopZ(doc, c) is double z)
                    PrefillFromCasework(z);
            }
            foreach (var id in e.GetDeletedElementIds())
                if (_sketchIds.Remove(id)) changed = true;
            if (!changed) return;

            int count = _sketchIds.Count;
            Dispatcher.BeginInvoke(new Action(() => { _sketchCount = count; UpdatePathStatus(); UpdateButtons(); }));
        }
        catch
        {
            // An exception escaping a Revit event handler takes Revit down.
        }
    }

    // -------------------------------------------------------------------------
    // Path: picks
    // -------------------------------------------------------------------------

    /// <summary>
    /// Hide the window and let the user click walls (+ the side in plan)
    /// until Esc. PickObject blocks Revit's thread (and this window's
    /// rendering) until it returns, which is why the window hides first.
    /// Picked walls ADD to the set.
    /// </summary>
    private void PickWalls_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        _busy = true; UpdateButtons();
        RunInRevit(doc =>
        {
            OnUiThread(Hide);
            var uiDoc = _uiApp.ActiveUIDocument;
            bool inPlan = doc.ActiveView is ViewPlan;
            var picked = new List<MoldingWallPick>();
            while (true)
            {
                Reference? wallRef;
                try
                {
                    wallRef = uiDoc.Selection.PickObject(ObjectType.Element, new WallFilter(),
                        "Click a wall the molding goes on (Esc to finish)");
                }
                catch (RevitExceptions.OperationCanceledException) { break; }
                if (wallRef == null) break;

                XYZ side = wallRef.GlobalPoint;
                if (inPlan)
                {
                    try { side = uiDoc.Selection.PickPoint("Click the side of the wall the molding goes on"); }
                    catch (RevitExceptions.OperationCanceledException) { continue; }
                    catch (RevitExceptions.InvalidOperationException) { /* keep the wall click */ }
                }
                picked.Add(new MoldingWallPick(wallRef.ElementId, side));
            }
            OnUiThread(() =>
            {
                _walls.AddRange(picked);
                _busy = false;
                UpdatePathStatus();
                UpdateButtons();
                RestoreWindow();
            });
        });
    });

    /// <summary>Hide the window and pick casework edges; a pick replaces the edge set (Esc keeps the old one).</summary>
    private void PickEdges_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        _busy = true; UpdateButtons();
        RunInRevit(doc =>
        {
            OnUiThread(Hide);
            IList<Reference>? picked = null;
            try
            {
                picked = _uiApp.ActiveUIDocument.Selection.PickObjects(
                    ObjectType.Edge, new CaseworkEdgeFilter(),
                    "Select the casework edges the molding runs along, then click Finish");
            }
            catch (RevitExceptions.OperationCanceledException) { /* keep the previous set */ }

            int hosts = picked?.Select(r => r.ElementId).Distinct().Count() ?? 0;
            if (picked is { Count: > 0 } && doc.GetElement(picked[0].ElementId) is Element first
                && CrownPathBuilder.SuggestTopZ(first) is double z)
                PrefillFromCasework(z);

            OnUiThread(() =>
            {
                if (picked != null) { _edges = picked.ToList(); _edgeHosts = hosts; }
                _busy = false;
                UpdatePathStatus();
                UpdateButtons();
                RestoreWindow();
            });
        });
    });

    private void ClearPicks_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        _walls.Clear();
        _edges = new();
        _edgeHosts = 0;
        UpdatePathStatus();
        UpdateButtons();
    });

    private int PathCount => _walls.Count + _edges.Count + _sketchCount;

    private void UpdatePathStatus()
    {
        if (PathStatusText == null) return;
        var parts = new List<string>();
        if (_sketchCount > 0) parts.Add($"{_sketchCount} sketch line(s)");
        if (_walls.Count > 0) parts.Add($"{_walls.Count} picked wall(s)");
        if (_edges.Count > 0) parts.Add($"{_edges.Count} picked edge(s) on {_edgeHosts} casework element(s)");
        string path = parts.Count == 0 ? "No path yet." : string.Join(" + ", parts) + ".";
        PathStatusText.Text = _sketching
            ? $"Sketching — draw with Revit's Draw tools, then click ✓ Finish Sketch. {path}"
            : path;
    }

    private void UpdateButtons()
    {
        if (GenerateButton == null || LevelCombo == null || ElevationBox == null) return;
        bool idle = !_busy && !_sketching;
        bool ok = idle
               && _profile != null && _rawPolys.Count > 0
               && SelectedLevel != null
               && LengthText.TryParse(_units, ElevationBox.Text, out _)
               && PathCount > 0;
        GenerateButton.IsEnabled = ok;
        if (PickWallsButton      != null) PickWallsButton.IsEnabled      = idle;
        if (PickEdgesButton      != null) PickEdgesButton.IsEnabled      = idle;
        if (ClearPicksButton     != null) ClearPicksButton.IsEnabled     = idle && (_walls.Count > 0 || _edges.Count > 0);
        if (SketchButton         != null) SketchButton.IsEnabled         = !_busy;
        if (LoadProfileButton    != null) LoadProfileButton.IsEnabled    = idle;
    }

    // -------------------------------------------------------------------------
    // Generate
    // -------------------------------------------------------------------------

    private void Generate_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (_profile == null || ProfileCombo.SelectedItem is not ProfileItem item || SelectedLevel is not LevelItem levelItem)
            return;
        if (!LengthText.TryParse(_units, ElevationBox.Text, out _))
        {
            MessageBox.Show(this, "Enter the elevation as a length, e.g. 0, 8', 96\".", DialogTitle,
                            MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Snapshot everything the op needs.
        var mode        = Mode;
        var placement   = CurrentPlacement();
        var profile     = _profile;
        var material    = MaterialCombo.SelectedItem as MaterialItem;
        bool cutOpen    = CutOpeningsBox.IsChecked == true;
        string elevText = ElevationBox.Text;
        var walls       = _walls.ToList();
        var edges       = _edges.ToList();
        string profileLabel = item.Label;

        _busy = true; UpdateButtons();
        RunInRevit(doc =>
        {
            void Done(bool success)
            {
                OnUiThread(() =>
                {
                    _busy = false;
                    if (success)
                    {
                        _walls.Clear();
                        _edges = new(); _edgeHosts = 0;
                        _sketchCount = _sketchIds.Count;   // unused lines stay tracked
                    }
                    UpdatePathStatus();
                    UpdateButtons();
                    Activate();
                });
            }

            var log = new StringBuilder();
            log.AppendLine($"Molding — {doc.Title}, Revit {doc.Application.VersionNumber}");

            // ---- inputs ----------------------------------------------------------
            if (!LengthText.TryParse(doc, elevText, out double elevation))
            {
                TaskDialog.Show(DialogTitle, $"\"{elevText}\" is not a length. Enter the elevation above the level, e.g. 0, 8' or 96\".");
                Done(false); return;
            }
            if (doc.GetElement(levelItem.Id) is not Level level)
            {
                TaskDialog.Show(DialogTitle, "The chosen level no longer exists.");
                Done(false); return;
            }
            if (doc.GetElement(item.Id) is not FamilySymbol profileSym)
            {
                TaskDialog.Show(DialogTitle, "The chosen profile no longer exists.");
                Done(false); return;
            }

            var rawPolys = ProfileMath.Tessellate(profile.Loops);
            var map      = ProfileMath.Build(placement, rawPolys);
            List<CurveLoop> finalLoops;
            try { finalLoops = ProfileMath.TransformLoops(profile.Loops, map); }
            catch (Exception ex)
            {
                TaskDialog.Show(DialogTitle, "The profile could not be placed: " + ex.Message);
                Done(false); return;
            }

            var sketchIds = _sketchIds.Where(id => doc.GetElement(id) is CurveElement).ToList();
            if (walls.Count == 0 && edges.Count == 0 && sketchIds.Count == 0)
            {
                TaskDialog.Show(DialogTitle, "No path: sketch lines, pick walls or pick casework edges first.");
                Done(false); return;
            }

            log.AppendLine($"Profile: {profile.Name}, {mode}, elevation {elevation * 12:0.##}\" above {level.Name}; "
                         + $"{walls.Count} wall(s), {sketchIds.Count} line(s), {edges.Count} edge(s)");

            var sp = TrimFamily.Decompose(map);

            // ---- plan -------------------------------------------------------------
            var inputs = new MoldingInputs
            {
                Mode        = mode,
                Elevation   = elevation,
                Loops       = finalLoops,
                ProfileName = profile.Name,
                MaterialId  = material?.Id ?? ElementId.InvalidElementId,
                CutOpenings = cutOpen,
                Settings    = _settings,
                Walls       = walls,
                SketchIds   = sketchIds,
                Edges       = edges,
            };
            var plan = MoldingPlanner.Plan(doc, level, inputs);
            log.AppendLine($"Plan: {plan.Pieces.Count} piece(s) from {plan.WallsUsed} wall(s), {plan.LinesUsed} line(s), "
                         + $"{plan.EdgesUsed} edge(s); {plan.Miters} corner cut(s)");
            foreach (var n in plan.Notes) log.AppendLine("  plan note: " + n);
            if (plan.Pieces.Count == 0)
            {
                TrimFamily.AppendToLogFile(log);
                new TaskDialog(DialogTitle)
                {
                    MainInstruction = "Nothing to place.",
                    MainContent     = "None of the sketched lines, picked walls or picked edges could be turned into molding.",
                    ExpandedContent = plan.Notes.Count > 0 ? string.Join("\n", plan.Notes.Distinct()) : "",
                }.Show();
                Done(false); return;
            }

            // ---- place (outside any transaction — TrimSweeps runs its own) ----------
            var result = MoldingPlacer.Place(doc, plan, inputs, profileSym.Id, sp, log);
            log.AppendLine($"Placed {result.Runs} run(s) ({result.Kind ?? "nothing"}), {result.TotalLength:0.#} ft.");
            TrimFamily.AppendToLogFile(log);

            bool success = result.Created.Count > 0;
            if (success)
            {
                try { _uiApp.ActiveUIDocument.Selection.SetElementIds(result.Created); } catch { }
                foreach (var id in plan.UsedLineIds) _sketchIds.Remove(id);

                // Remember for next time (per mode).
                var mem = _last.For(mode);
                mem.Profile     = profileLabel;
                mem.Placement   = placement.Clone();
                mem.Elevation   = elevation;
                mem.Material    = material != null && material.Id != ElementId.InvalidElementId ? material.Label : null;
                mem.CutOpenings = cutOpen;
                _last.Save();
            }

            // ---- report ------------------------------------------------------------
            int leftoverLines = sketchIds.Count - plan.UsedLineIds.Count;
            var content = new StringBuilder();
            content.AppendLine($"{mode} molding, {profile.Name}, {LengthText.Format(doc, elevation)} above {level.Name}.");
            content.AppendLine($"Pieces from {plan.WallsUsed} wall(s), {plan.LinesUsed} sketched line(s), "
                             + $"{plan.EdgesUsed} casework edge(s); {plan.Miters} corner cut(s).");
            if (success && leftoverLines > 0)
                content.AppendLine($"{leftoverLines} sketch line(s) produced no molding and were left in place.");
            if (result.Failures.Count > 0)
                content.AppendLine($"{result.Failures.Count} problem(s) — see the details.");
            if (success)
                content.AppendLine($"Each run is one {result.Kind ?? "hosted sweep"} on model lines (line style "
                                 + $"\"{TrimSweeps.LineStyleName}\"); Revit miters its corners. Move or stretch a host line "
                                 + "to move the trim, use Add/Remove Segments to extend it, and swap the type to change the profile.");

            var notes = plan.Notes.Concat(result.Notes).Concat(result.Failures.Distinct()).Distinct().ToList();
            var td = new TaskDialog(DialogTitle)
            {
                MainInstruction = success
                    ? $"{result.Runs} molding run(s) placed from {plan.Pieces.Count} piece(s) — {result.TotalLength:0.#} ft."
                    : "No molding could be placed.",
                MainContent   = content.ToString().TrimEnd(),
                CommonButtons = TaskDialogCommonButtons.Close,
                DefaultButton = TaskDialogResult.Close,
            };
            if (notes.Count > 0) td.ExpandedContent = string.Join("\n", notes);
            td.Show();

            Done(success);
        });
    });

    private void Close_Click(object sender, RoutedEventArgs e) => Safe(Close);

    // -------------------------------------------------------------------------
    // Filters + helpers
    // -------------------------------------------------------------------------

    private sealed class WallFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem)
        {
            if (elem is not Wall w) return false;
            try { return w.WallType?.Kind != WallKind.Curtain; } catch { return true; }
        }
        public bool AllowReference(Reference reference, XYZ position) => true;
    }

    /// <summary>Only edges of Casework family instances are pickable.</summary>
    private sealed class CaseworkEdgeFilter : ISelectionFilter
    {
        public bool AllowElement(Element elem)
            => elem is FamilyInstance && elem.Category?.BuiltInCategory == BuiltInCategory.OST_Casework;
        public bool AllowReference(Reference reference, XYZ position) => true;
    }

    /// <summary>Never let an exception escape a WPF handler inside Revit.</summary>
    private void Safe(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            try { MessageBox.Show(this, ex.Message, DialogTitle, MessageBoxButton.OK, MessageBoxImage.Warning); }
            catch { /* give up quietly */ }
        }
    }
}
