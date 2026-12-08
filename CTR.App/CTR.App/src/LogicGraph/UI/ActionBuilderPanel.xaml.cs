// =============================================================================
// CT | Revit — Action Builder panel (code-behind)
// =============================================================================
// The native Action Builder, EMBEDDED in LogicGraphWindow since 2026-09-02
// (originally a standalone ActionBuilderWindow, 2026-09-01): the window's WPF
// tab strip swaps this panel in place of the WebView2 control. All the engine
// plumbing is unchanged from the window version:
//   • every model operation is queued through the DelegateExternalEventHandler
//     pair OWNED BY LogicGraphWindow (created in its ctor — a valid API
//     context; ExternalEvent.Create/API reads/event subscription all throw
//     from UI callbacks, see CLAUDE.md);
//   • the ctor and Initialize are 100% Revit-API-free — the first queued op
//     binds the document via BindOrGetDoc;
//   • auto-save after every mutation via ActionStore.SaveActions (surgical
//     Actions-only write), Retry on failure;
//   • recording reuses RecordingDialog + the ActionRecorder engine, raising
//     RecordingUiStarted/Ended so the HOST window ducks out of the way.
//
// THEMING: the panel follows the editor's light/dark toggle. Every color is a
// DynamicResource brush (see the XAML palette); ApplyTheme(theme) swaps the
// whole set. The host calls it from its themeChanged handler.
//
// WPF rule for this add-in (see CLAUDE.md): never let a handler throw — every
// UI handler body is wrapped in Safe(...).
// =============================================================================

using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using CTR.App.LogicGraph.Handlers;
using CTR.App.UI;
using CTR.Core.Schema;
using CTR.Core.Storage;   // JsonNodeText: ToCompactJson (never JsonSerializer)
using RevitDocument = Autodesk.Revit.DB.Document;

namespace CTR.App.LogicGraph.UI;

public partial class ActionBuilderPanel : UserControl
{
    // -------------------------------------------------------------------------
    // Row models
    // -------------------------------------------------------------------------

    /// <summary>One entry in the Option : Value dropdown.</summary>
    public sealed class OptionValueRow
    {
        public string Code { get; init; } = "";
        public string Value { get; init; } = "";
        public string Category { get; init; } = "";
        public string Display => Code + " : " + Value;
    }

    /// <summary>One row of the actions grid — a projection of a stored action.</summary>
    public sealed class ActionRow
    {
        public int Index { get; init; }
        public string OptionValue { get; init; } = "";
        public string ElementText { get; init; } = "";
        public string ElementTooltip { get; init; } = "";
        public string ActionType { get; init; } = "";
        public string Details { get; init; } = "";
        public JsonObject Source { get; init; } = new();
    }

    // -------------------------------------------------------------------------
    // Fields
    // -------------------------------------------------------------------------

    private UIApplication _uiApp = null!;
    private DelegateExternalEventHandler _handler = null!;
    private ExternalEvent _externalEvent = null!;
    private readonly ActionRecorder _recorder = new();

    /// <summary>The document this panel edits. Bound by the FIRST queued op
    /// (BindOrGetDoc); ops never fall back to ActiveUIDocument after binding.</summary>
    private RevitDocument? _boundDoc;
    private string _boundDocTitle = "";
    private bool _viewEventHooked;
    private bool _documentMismatch;

    /// <summary>Master list of actions (detached JsonObjects). Mutated ONLY on
    /// the WPF dispatcher thread; ops receive serialized snapshots.</summary>
    private readonly List<JsonObject> _actions = new();

    private RecordingDialog? _recordingDialog;
    private bool _recordingActive;
    private bool _saveFailed;          // last auto-save failed → Retry visible
    private bool _saveStatusIsError;
    private int _saveGeneration;       // only the LATEST save's result is shown
    private bool _activatedOnce;

    /// <summary>Fires on the WPF thread after a successful save, with the
    /// compact JSON of the saved Actions array. The host uses it to refresh
    /// the SPA's read-only localStorage mirror.</summary>
    public event Action<string>? ActionsSaved;

    /// <summary>Fires on the WPF thread when a recording session's UI begins /
    /// ends. The HOST window minimizes itself for the duration (this panel is
    /// inside it). Ended also fires if the host closes mid-recording.</summary>
    public event Action? RecordingUiStarted;
    public event Action? RecordingUiEnded;

    /// <summary>True when the last auto-save failed — the host's close flow
    /// warns before discarding.</summary>
    public bool HasUnsavedFailure => _saveFailed;

    // -------------------------------------------------------------------------
    // Construction / lifecycle (all Revit-API-free)
    // -------------------------------------------------------------------------

    public ActionBuilderPanel()
    {
        InitializeComponent();
        PreviewMouseWheel += (s, e) =>
        {
            if ((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) != System.Windows.Input.ModifierKeys.Control) return;
            Safe(() => zoomBar.Nudge(e.Delta > 0 ? +1 : -1));
            e.Handled = true;
        };
        zoomBar.Zoom = Native.UiPrefs.Get("actions", 1.0);
        zoomBar.ZoomChanged += z => { Native.UiPrefs.Set("actions", z); Safe(UpdateBodySize); };
    }

    private void BodyScroll_SizeChanged(object sender, SizeChangedEventArgs e) => Safe(UpdateBodySize);

    /// <summary>The body is laid out at (viewport / zoom) so the LayoutTransform
    /// brings it back to the viewport size — the grids keep their own scrolling.
    /// Below a minimum width the panel scrolls horizontally instead of crushing
    /// the columns.</summary>
    private void UpdateBodySize()
    {
        double z = zoomBar.Zoom <= 0 ? 1 : zoomBar.Zoom;
        double vw = bodyScroll.ViewportWidth, vh = bodyScroll.ViewportHeight;
        if (vw <= 0 || vh <= 0) return;
        bodyRoot.Width = Math.Max(vw / z, 720);
        bodyRoot.Height = Math.Max(vh / z, 320);
    }

    /// <summary>Wires the Revit plumbing. The handler/event pair is owned by
    /// the host (created in its command-context ctor) and never disposed here.</summary>
    internal void Initialize(UIApplication uiApp,
                             DelegateExternalEventHandler handler,
                             ExternalEvent externalEvent)
    {
        _uiApp = uiApp;
        _handler = handler;
        _externalEvent = externalEvent;
    }

    /// <summary>Called by the host every time the Actions tab is activated.
    /// The first activation binds the document and loads from the model.</summary>
    public void EnsureActivated()
    {
        if (_activatedOnce) return;
        _activatedOnce = true;
        SetSaveStatus("Loading from Revit model…");
        QueueLoad();
    }

    /// <summary>Called by the host while IT is closing: abort any recording
    /// (view restore + session drop) and detach the Revit event hook, both via
    /// queued ops (API context required).</summary>
    public void OnHostClosing()
    {
        try
        {
            if (_recordingActive)
            {
                _recordingActive = false;
                try { RecordingUiEnded?.Invoke(); } catch { }
            }
            CloseRecordingDialog();

            bool needRaise = false;
            if (_recorder.HasSession)
            {
                _handler.Queue(app => _recorder.Cancel(app));
                needRaise = true;
            }
            if (_viewEventHooked)
            {
                _viewEventHooked = false;
                _handler.Queue(_ =>
                {
                    try { _uiApp.ViewActivated -= OnViewActivated; } catch { }
                });
                needRaise = true;
            }
            if (needRaise) _externalEvent.Raise();
        }
        catch { /* never throw out of a closing path */ }
    }

    // -------------------------------------------------------------------------
    // Theming — swaps every DynamicResource brush in the XAML palette
    // -------------------------------------------------------------------------

    // Values mirror the SPA's CSS custom properties in common.css (:root =
    // light, [data-theme="dark"] = dark) so the embedded panel is
    // indistinguishable from the web tabs. Mapping:
    //   AbBg ↔ --bg-app · AbPanelBg ↔ --bg-panel · AbPanelBorder ↔ --border ·
    //   AbTextPrimary ↔ --text-primary · AbTextMuted ↔ --text-secondary ·
    //   AbTextFaint ↔ --text-tertiary · AbRowAlt ↔ --bg-row-alt ·
    //   AbHover ↔ --bg-hover · AbSelection ≈ --bg-selected flattened opaque.
    // Change common.css → change here too.
    private static readonly Dictionary<string, (string Dark, string Light)> ThemePalette = new()
    {
        ["AbBg"]           = ("#111113", "#F8F9FB"),
        ["AbPanelBg"]      = ("#1A1A1E", "#FFFFFF"),
        ["AbPanelBorder"]  = ("#2A2A30", "#E5E7EB"),
        ["AbTextPrimary"]  = ("#F0F0F2", "#1A1A2E"),
        ["AbTextMuted"]    = ("#A0A0B0", "#4A4A5A"),
        ["AbTextFaint"]    = ("#78788A", "#6B7280"),
        ["AbRowAlt"]       = ("#1E1E22", "#FAFBFC"),
        ["AbGridLine"]     = ("#2A2A30", "#E5E7EB"),
        ["AbHover"]        = ("#2A2A30", "#EDF0F3"),
        ["AbSelection"]    = ("#27352F", "#E3F2F8"),
        ["AbDisabledBg"]   = ("#232328", "#EDF0F3"),
        ["AbDisabledFg"]   = ("#555566", "#9CA3AF"),
        ["AbBannerBg"]     = ("#3A3014", "#FDF3D7"),
        ["AbBannerFg"]     = ("#E8C874", "#8A5A00"),
        ["AbBadgeMove"]    = ("#4FC3F7", "#0288D1"),
        ["AbBadgeChange"]  = ("#A0CE67", "#689F38"),
        ["AbBadgeSwap"]    = ("#E8A33D", "#EF6C00"),
        ["AbBadgeTrim"]    = ("#9B7EDE", "#7E57C2"),
        ["AbBadgeAdd"]     = ("#63D0A8", "#2E9E77"),
        ["AbBadgeRemove"]  = ("#E85D5D", "#D32F2F"),
        ["AbBadgeSetParam"] = ("#4DB6AC", "#00897B"),
    };

    /// <summary>Mirrors the editor's light/dark toggle onto the panel. The
    /// host calls this from its themeChanged handler.</summary>
    public void ApplyTheme(string theme)
    {
        bool dark = theme != "light";
        foreach (var (key, colors) in ThemePalette)
        {
            var brush = new SolidColorBrush(
                (Color)ColorConverter.ConvertFromString(dark ? colors.Dark : colors.Light));
            brush.Freeze();
            Resources[key] = brush;
        }

        // txtSaveStatus.Foreground is set directly (error state) — re-apply
        // the normal color after a theme flip when not in error.
        if (!_saveStatusIsError)
            txtSaveStatus.Foreground = (Brush)Resources["AbTextMuted"];
    }

    // -------------------------------------------------------------------------
    // Document binding — block writes when another project becomes active
    // -------------------------------------------------------------------------

    private void OnViewActivated(object? sender, ViewActivatedEventArgs e)
    {
        try
        {
            var newDoc = e.Document;
            if (newDoc == null || _boundDoc == null) return;   // not bound yet

            bool isSame = newDoc.Equals(_boundDoc);
            if (isSame == !_documentMismatch) return;   // no state change

            _documentMismatch = !isSame;
            Dispatcher.InvokeAsync(() => Safe(() =>
            {
                mismatchBanner.Visibility = _documentMismatch
                    ? Visibility.Visible : Visibility.Collapsed;
                if (_documentMismatch)
                    txtMismatch.Text =
                        $"Active project is \"{newDoc.Title}\" — this editor is bound to " +
                        $"\"{_boundDocTitle}\". Recording and saving are disabled until you switch back.";
                UpdateRecordEnabled();
            }));
        }
        catch { /* Revit event handler must never throw */ }
    }

    /// <summary>
    /// Returns the bound doc, binding it on first call. MUST run inside a
    /// Revit API context (a queued op). The first call captures the active
    /// document and hooks ViewActivated (event subscription context-validates
    /// too).
    /// </summary>
    private RevitDocument BindOrGetDoc(UIApplication app)
    {
        if (_boundDoc != null)
        {
            if (!_boundDoc.IsValidObject)
                throw new InvalidOperationException(
                    "The project this editor was opened for is no longer open.");
            return _boundDoc;
        }

        var doc = app.ActiveUIDocument?.Document
            ?? throw new InvalidOperationException("No active Revit document.");
        _boundDoc = doc;
        _boundDocTitle = doc.Title ?? "Untitled";

        if (!_viewEventHooked)
        {
            _uiApp.ViewActivated += OnViewActivated;
            _viewEventHooked = true;
        }

        return doc;
    }

    // -------------------------------------------------------------------------
    // Load / reload
    // -------------------------------------------------------------------------

    private void QueueLoad()
    {
        _handler.Queue(app =>
        {
            try
            {
                var doc = BindOrGetDoc(app);
                JsonObject? registry = ActionStore.LoadRegistry(doc);

                var optionRows = BuildOptionValueRows(registry);
                var actionClones = new List<JsonObject>();
                if (registry?[SchemaConstants.SectionActions] is JsonArray arr)
                {
                    foreach (var node in arr)
                        if (node is JsonObject obj)
                            actionClones.Add((JsonObject)obj.DeepClone());
                }

                Dispatcher.InvokeAsync(() => Safe(() =>
                {
                    PopulateOptionValues(optionRows);
                    _actions.Clear();
                    _actions.AddRange(actionClones);
                    _saveFailed = false;
                    RefreshGrid();
                    SetSaveStatus(registry == null
                        ? "No Logic Graph data in this model yet — save a graph first, then record actions."
                        : "Loaded from model.");
                    txtPickStatus.Text = optionRows.Count == 0
                        ? "No option values found. Define options in the Logic Graph first."
                        : "Select an option:value, then click Record Action.";
                }));
            }
            catch (Exception ex)
            {
                Dispatcher.InvokeAsync(() => Safe(() =>
                    SetSaveStatus("Load failed: " + ex.Message, isError: true)));
            }
        });
        _externalEvent.Raise();
    }

    /// <summary>Flattens Options + SubOptions into dropdown rows,
    /// sorted category → code → value (mirrors the old tab).</summary>
    private static List<OptionValueRow> BuildOptionValueRows(JsonObject? registry)
    {
        var rows = new List<OptionValueRow>();
        if (registry == null) return rows;

        void Collect(string sectionName)
        {
            if (registry[sectionName] is not JsonObject section) return;
            foreach (var (code, optNode) in section)
            {
                if (optNode is not JsonObject opt) continue;
                string category = opt["Category"]?.GetValue<string>() is { Length: > 0 } c ? c : "Other";
                if (opt["OptionValues"] is not JsonObject values) continue;
                foreach (var (valName, _) in values)
                {
                    rows.Add(new OptionValueRow { Code = code, Value = valName, Category = category });
                }
            }
        }

        Collect("Options");
        Collect("SubOptions");

        rows.Sort((a, b) =>
        {
            int c = string.Compare(a.Category, b.Category, StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
            c = string.Compare(a.Code, b.Code, StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
            return string.Compare(a.Value, b.Value, StringComparison.OrdinalIgnoreCase);
        });
        return rows;
    }

    private void PopulateOptionValues(List<OptionValueRow> rows)
    {
        var prev = cboOptionValue.SelectedItem as OptionValueRow;

        var view = new System.Windows.Data.ListCollectionView(rows);
        view.GroupDescriptions.Add(
            new System.Windows.Data.PropertyGroupDescription(nameof(OptionValueRow.Category)));
        cboOptionValue.ItemsSource = view;

        if (prev != null)
        {
            var match = rows.FirstOrDefault(r => r.Code == prev.Code && r.Value == prev.Value);
            if (match != null) cboOptionValue.SelectedItem = match;
        }
        UpdateRecordEnabled();
    }

    private void BtnReload_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (_saveFailed)
        {
            var choice = ShowMessage(
                "The last change was not saved to the model. Reloading will discard it.\n\nReload anyway?",
                MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (choice != MessageBoxResult.Yes) return;
        }
        SetSaveStatus("Reloading from Revit model…");
        QueueLoad();
    });

    // -------------------------------------------------------------------------
    // Recording workflow
    // -------------------------------------------------------------------------

    private void CboOptionValue_SelectionChanged(
        object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        => Safe(UpdateRecordEnabled);

    private void UpdateRecordEnabled()
    {
        btnRecord.IsEnabled = cboOptionValue.SelectedItem is OptionValueRow
                              && !_documentMismatch
                              && !_recordingActive;
    }

    private void BtnRecord_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (cboOptionValue.SelectedItem is not OptionValueRow row) return;
        if (_documentMismatch)
        {
            txtPickStatus.Text = "Recording blocked — switch back to the bound project first.";
            return;
        }

        _recorder.Begin(row.Code, row.Value);
        _recordingActive = true;
        UpdateRecordEnabled();
        txtPickStatus.Text = $"Recording for {row.Display} — use the recorder dialog.";

        CloseRecordingDialog();
        _recordingDialog = new RecordingDialog();
        _recordingDialog.TrackRequested += OnRecordingTrackRequested;
        _recordingDialog.RecordRequested += OnRecordingRecordRequested;
        _recordingDialog.CancelRequested += OnRecordingCancelRequested;
        _recordingDialog.Show();   // modeless — user works in the Revit canvas

        // The HOST window (which contains this panel) ducks out of the way.
        RecordingUiStarted?.Invoke();
    });

    private void OnRecordingTrackRequested(object? sender, EventArgs e) => Safe(() =>
    {
        _handler.Queue(app =>
        {
            try
            {
                var doc = BindOrGetDoc(app);
                // Selection runs on the ACTIVE document — require it to be ours.
                if (app.ActiveUIDocument?.Document.Equals(doc) != true)
                    throw new InvalidOperationException(
                        $"Switch back to \"{_boundDocTitle}\" before picking elements.");

                int count = _recorder.Capture(app);
                Dispatcher.InvokeAsync(() =>
                {
                    if (count == 0)
                    {
                        // Finished the pick empty — session (if any) untouched.
                        _recordingDialog?.UpdateStatus(
                            "No elements selected — click Element(s) to Track to try again.");
                        _recordingDialog?.EnableTrackButton(true);
                        return;
                    }
                    _recordingDialog?.SetTrackedCount(count);
                    _recordingDialog?.EnableRecordButton(true);
                    _recordingDialog?.EnableTrackButton(true);
                    _recordingDialog?.UpdateStatus(
                        "Modify tracked elements in Revit, then click Record.");
                });
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                Dispatcher.InvokeAsync(() =>
                {
                    _recordingDialog?.UpdateStatus(
                        "Selection cancelled — click Element(s) to Track to try again.");
                    _recordingDialog?.EnableTrackButton(true);
                });
            }
            catch (Exception ex)
            {
                Dispatcher.InvokeAsync(() =>
                {
                    _recordingDialog?.UpdateStatus("Capture failed: " + ex.Message);
                    _recordingDialog?.EnableTrackButton(true);
                });
            }
        });
        _externalEvent.Raise();
    });

    private void OnRecordingRecordRequested(object? sender, EventArgs e) => Safe(() =>
    {
        _handler.Queue(app =>
        {
            try
            {
                BindOrGetDoc(app);
                ActionRecordingResult result = _recorder.Finish(app);

                // Detach the produced actions so the UI thread owns them alone.
                var clones = new List<JsonObject>();
                foreach (var node in result.Actions)
                    if (node is JsonObject obj)
                        clones.Add((JsonObject)obj.DeepClone());

                var warnings = result.RevertWarnings;
                Dispatcher.InvokeAsync(() => Safe(() =>
                    OnRecordingFinished(clones, warnings)));
            }
            catch (Exception ex)
            {
                // Session is kept by the engine (snapshots + edits intact) so
                // the user can fix the model state and click Record again.
                Dispatcher.InvokeAsync(() =>
                {
                    _recordingDialog?.UpdateStatus("Finish failed: " + ex.Message);
                    _recordingDialog?.EnableRecordButton(true);
                    _recordingDialog?.EnableTrackButton(true);
                });
            }
        });
        _externalEvent.Raise();
    });

    private void OnRecordingFinished(List<JsonObject> newActions, List<string> revertWarnings)
    {
        CloseRecordingDialog();
        _recordingActive = false;
        RecordingUiEnded?.Invoke();   // host restores itself
        UpdateRecordEnabled();

        // Reverts that failed used to be swallowed silently, leaving the model
        // half-restored with no explanation. Now the user is told exactly what
        // stayed in its edited state.
        if (revertWarnings.Count > 0)
        {
            ShowMessage(
                "The recording captured your changes, but some could not be " +
                "reverted — those elements are still in their edited state:\n\n- " +
                string.Join("\n- ", revertWarnings.Take(10)) +
                (revertWarnings.Count > 10 ? $"\n…and {revertWarnings.Count - 10} more" : "") +
                "\n\nCheck those elements before continuing. The actions were still recorded.",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        if (newActions.Count == 0)
        {
            txtPickStatus.Text = "No changes detected — nothing was recorded.";
            return;
        }

        _actions.AddRange(newActions);
        RefreshGrid();
        txtPickStatus.Text = $"{newActions.Count} action(s) recorded. " +
                             "Select an option:value to record another.";
        QueueSave();
    }

    private void OnRecordingCancelRequested(object? sender, EventArgs e) => Safe(() =>
    {
        CloseRecordingDialog();
        _recordingActive = false;

        _handler.Queue(app => _recorder.Cancel(app));
        _externalEvent.Raise();

        RecordingUiEnded?.Invoke();   // host restores itself
        UpdateRecordEnabled();
        txtPickStatus.Text = "Recording cancelled. Select an option:value to try again.";
    });

    /// <summary>Closes the recorder dialog WITHOUT triggering its close-as-cancel
    /// path (handlers are detached first).</summary>
    private void CloseRecordingDialog()
    {
        if (_recordingDialog == null) return;
        _recordingDialog.TrackRequested -= OnRecordingTrackRequested;
        _recordingDialog.RecordRequested -= OnRecordingRecordRequested;
        _recordingDialog.CancelRequested -= OnRecordingCancelRequested;
        try { _recordingDialog.Close(); } catch { }
        _recordingDialog = null;
    }

    // -------------------------------------------------------------------------
    // Delete
    // -------------------------------------------------------------------------

    private void BtnDeleteAction_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if ((sender as FrameworkElement)?.DataContext is not ActionRow row) return;
        _actions.Remove(row.Source);
        RefreshGrid();
        QueueSave();
    });

    // -------------------------------------------------------------------------
    // Save (auto after every mutation; surgical Actions-only write)
    // -------------------------------------------------------------------------

    private void QueueSave()
    {
        if (_documentMismatch)
        {
            _saveFailed = true;
            SetSaveStatus("Not saved — active project does not match this editor.", isError: true);
            btnRetrySave.Visibility = Visibility.Visible;
            return;
        }

        int gen = ++_saveGeneration;
        SetSaveStatus("Saving to model…");
        btnRetrySave.Visibility = Visibility.Collapsed;

        // Snapshot on the WPF thread; the op parses its own copy.
        var snapshot = new JsonArray(_actions.Select(a => (JsonNode)a.DeepClone()).ToArray());
        string snapshotJson = snapshot.ToCompactJson();

        _handler.Queue(app =>
        {
            try
            {
                var doc = BindOrGetDoc(app);
                var actions = (JsonArray)JsonNode.Parse(snapshotJson)!;
                int count = ActionStore.SaveActions(doc, actions);

                Dispatcher.InvokeAsync(() => Safe(() =>
                {
                    if (gen != _saveGeneration) return;   // a newer save is pending
                    _saveFailed = false;
                    btnRetrySave.Visibility = Visibility.Collapsed;
                    SetSaveStatus($"Saved to model ({count} action{(count == 1 ? "" : "s")}).");
                    ActionsSaved?.Invoke(snapshotJson);
                }));
            }
            catch (Exception ex)
            {
                Dispatcher.InvokeAsync(() => Safe(() =>
                {
                    if (gen != _saveGeneration) return;
                    _saveFailed = true;
                    btnRetrySave.Visibility = Visibility.Visible;
                    SetSaveStatus("Save failed: " + ex.Message, isError: true);
                }));
            }
        });
        _externalEvent.Raise();
    }

    private void BtnRetrySave_Click(object sender, RoutedEventArgs e) => Safe(QueueSave);

    // -------------------------------------------------------------------------
    // Grid rendering
    // -------------------------------------------------------------------------

    private void RefreshGrid()
    {
        var rows = new List<ActionRow>(_actions.Count);
        for (int i = 0; i < _actions.Count; i++)
        {
            var a = _actions[i];
            string type = a["ActionType"]?.GetValue<string>() ?? "Unknown";
            long elementId = GetLong(a["ElementId"]);
            rows.Add(new ActionRow
            {
                Index = i + 1,
                OptionValue = (a["OptionCode"]?.GetValue<string>() ?? "?") + " : "
                            + (a["ValueName"]?.GetValue<string>() ?? "?"),
                ElementText = a["ElementDescription"]?.GetValue<string>()
                              ?? ("Element " + elementId),
                ElementTooltip = "UniqueId: " + (a["ElementUniqueId"]?.GetValue<string>() is { Length: > 0 } uid ? uid : "N/A"),
                ActionType = type,
                Details = BuildDetails(type, a["Params"] as JsonObject),
                Source = a
            });
        }

        dgActions.ItemsSource = rows;
        emptyState.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        txtActionCount.Text = $"{rows.Count} action{(rows.Count == 1 ? "" : "s")}";
    }

    /// <summary>SetParam detail: prefer the human display string captured at
    /// record time (e.g. 3' 0"), falling back to the raw stored value.</summary>
    private static string DisplayOrRaw(JsonObject p, string displayKey, string rawKey)
    {
        string? display = p[displayKey]?.GetValue<string>();
        if (!string.IsNullOrEmpty(display)) return display;
        var raw = p[rawKey];
        if (raw == null) return "(none)";
        return raw.GetValueKind() == System.Text.Json.JsonValueKind.Number
            ? raw.GetValue<double>().ToString("0.####")
            : raw.ToString();
    }

    /// <summary>Reads a JSON number that may have been written as int or
    /// float (old tab wrote via JS, the recorder writes long).</summary>
    private static long GetLong(JsonNode? node)
    {
        if (node == null) return -1;
        try { return node.GetValue<long>(); }
        catch { try { return (long)node.GetValue<double>(); } catch { return -1; } }
    }

    /// <summary>Plain-text port of the old tab's buildDetailHtml().</summary>
    private static string BuildDetails(string actionType, JsonObject? p)
    {
        p ??= new JsonObject();
        string N(string key) => p[key] is JsonNode n && n.GetValueKind() == System.Text.Json.JsonValueKind.Number
            ? n.GetValue<double>().ToString("F2") : "?";
        string S(string famKey, string typeKey)
        {
            string fam = p[famKey]?.GetValue<string>() ?? "";
            string typ = p[typeKey]?.GetValue<string>() ?? "";
            return fam.Length > 0 ? fam + " : " + typ : (typ.Length > 0 ? typ : "?");
        }

        return actionType switch
        {
            "Move" => $"From ({N("StartX")}, {N("StartY")}, {N("StartZ")})  to  ({N("EndX")}, {N("EndY")}, {N("EndZ")})",
            "Change" => $"From {S("OriginalFamilyName", "OriginalTypeName")}\nTo {S("NewFamilyName", "NewTypeName")}",
            "Swap" => $"Replace with {S("NewFamilyName", "NewTypeName")}",
            "Trim" => $"Ends from ({N("OrigStartX")}, {N("OrigStartY")}) → ({N("OrigEndX")}, {N("OrigEndY")})\n" +
                      $"Ends to ({N("NewStartX")}, {N("NewStartY")}) → ({N("NewEndX")}, {N("NewEndY")})",
            "Remove" => "Element will be deleted",
            "Add" => $"Element: {S("FamilyName", "TypeName")}" +
                     (p["IsHosted"]?.GetValue<bool>() == true ? " (hosted)" : "") +
                     $"\nTarget: ({N("TargetX")}, {N("TargetY")}, {N("TargetZ")})",
            "SetParam" => $"{p["ParamName"]?.GetValue<string>() ?? "?"}: " +
                          $"{DisplayOrRaw(p, "OldDisplay", "OldValue")} → " +
                          $"{DisplayOrRaw(p, "NewDisplay", "NewValue")}",
            _ => ""
        };
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private MessageBoxResult ShowMessage(string text, MessageBoxButton buttons, MessageBoxImage image)
    {
        var owner = Window.GetWindow(this);
        return owner != null
            ? MessageBox.Show(owner, text, "CT | Revit — Action Builder", buttons, image)
            : MessageBox.Show(text, "CT | Revit — Action Builder", buttons, image);
    }

    private void SetSaveStatus(string message, bool isError = false)
    {
        _saveStatusIsError = isError;
        txtSaveStatus.Text = message;
        txtSaveStatus.Foreground = isError
            ? Brushes.OrangeRed
            : (Brush)Resources["AbTextMuted"];
    }

    /// <summary>Runs a UI handler body; an escaping exception inside Revit's
    /// process is an "unrecoverable error", so nothing may throw.</summary>
    private void Safe(Action body)
    {
        try { body(); }
        catch (Exception ex)
        {
            try { SetSaveStatus("Error: " + ex.Message, isError: true); }
            catch { /* give up quietly */ }
        }
    }
}
