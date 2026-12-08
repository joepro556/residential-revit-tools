// =============================================================================
// CTR.App — Native Logic Graph (Nodify) — panel code-behind
// =============================================================================
// Hosted as a native tab of LogicGraphWindow, in the same slot pattern as
// ActionBuilderPanel: construction is 100 % Revit-API-free, the host hands in
// a DelegateExternalEventHandler + ExternalEvent pair created in the ribbon
// command's context, and the ONLY Revit access happens inside queued ops:
//   load  — read the raw Logic Graph blob, hand a JsonObject to the WPF thread
//   save  — GraphEditSession.Export (WPF thread) → merged into the stored blob
//           → ExtensibleStorageManager.SaveRaw in one transaction
//
// All editing state lives in GraphEditSession (undo/redo snapshots, dirty,
// every op); this class is the glue: keys, toolbar, context menus, the edit
// flyout, status, Revit I/O. Every UI handler is wrapped in Safe(...) — an
// exception that escapes a WPF handler inside Revit is an "unrecoverable
// error".
// =============================================================================

using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Autodesk.Revit.UI;
using CTR.App.UI;
using CTR.Core.Storage;
using Nodify.Events;
using RevitDocument = Autodesk.Revit.DB.Document;
using RevitView = Autodesk.Revit.DB.View;
using RevitElementId = Autodesk.Revit.DB.ElementId;
using RevitElement = Autodesk.Revit.DB.Element;
using RevitGroup = Autodesk.Revit.DB.Group;
using RevitObjectType = Autodesk.Revit.UI.Selection.ObjectType;
using RevitOperationCanceled = Autodesk.Revit.Exceptions.OperationCanceledException;
using RevitDocumentChangedEventArgs = Autodesk.Revit.DB.Events.DocumentChangedEventArgs;
using Transaction = Autodesk.Revit.DB.Transaction;
using TransactionStatus = Autodesk.Revit.DB.TransactionStatus;

namespace CTR.App.LogicGraph.Native;

public partial class GraphPanel : UserControl
{
    private UIApplication? _uiApp;
    private DelegateExternalEventHandler? _handler;
    private ExternalEvent? _externalEvent;

    /// <summary>Document captured by the first queued op; later loads/saves
    /// use THIS document, never ActiveUIDocument (the host tracks mismatches).</summary>
    private RevitDocument? _boundDoc;

    private bool _activatedOnce;
    private bool _initialized;      // plain flag: UI-path code must not touch Revit-typed fields (offline harness)
    private bool _dark;
    private bool _saveBlocked;
    private bool _saving;
    private bool _lastDirty;
    private GraphEditSession? _session;

    // Edit flyout state: the id survives VM rebuilds, the form is the live edit.
    private string? _editingNodeId;
    private string? _editingGroupId;
    private NodeEditVm? _form;

    /// <summary>Graph-space point of the last right-click on the canvas (context-menu adds).</summary>
    private Point _lastContextPoint;

    // Model census (pass 3c): applied to every VM (re)build; refreshed after
    // load / save / Status button / a debounced DocumentChanged.
    private GraphModelCensus? _census;
    private bool _docChangedHooked;
    private bool _censusQueued;
    private bool _picking;
    private DispatcherTimer? _censusDebounce;

    // Container outlines (diagnostic, 2026-10-15): the overlay itself lives in
    // ContainerOutlines (Revit side); the UI path only keeps this flag.
    private bool _outlinesShown;

    /// <summary>Host: hide/restore the Logic Graph window around a Revit pick (like Action Builder recording).</summary>
    public event Action? PickUiStarted;
    public event Action? PickUiEnded;

    /// <summary>Raised on the WPF thread whenever the unsaved-changes state flips (host tab badge).</summary>
    public event Action<bool>? DirtyChanged;

    /// <summary>Raised on the WPF thread after a successful save.</summary>
    public event Action? Saved;

    /// <summary>F1 / the toolbar's ? — the host owns the help window.</summary>
    public event Action? HelpRequested;

    /// <summary>Host: actions changed elsewhere (Action Builder) — re-read the census.</summary>
    internal void RefreshCensus() => Safe(QueueCensus);

    /// <summary>The Logic Tree tab shares this panel's session (one working copy,
    /// one undo stack): raised after every load and every VM rebuild.</summary>
    internal event Action<GraphEditSession?>? SessionChanged;
    internal GraphEditSession? Session => _session;
    internal bool SaveBlocked => _saveBlocked;

    /// <summary>Reload from the model (the tree tab's Reload button).</summary>
    internal void RequestReload() => BtnReload_Click(this, new RoutedEventArgs());

    public GraphPanel()
    {
        InitializeComponent();
        PreviewKeyDown += OnPreviewKeyDown;

        flyout.SaveRequested += () => Safe(FlyoutSave);
        flyout.DuplicateRequested += () => Safe(FlyoutDuplicate);
        flyout.CancelRequested += () => Safe(() => CloseFlyout(force: false));
        flyout.DeleteRequested += () => Safe(FlyoutDelete);
        flyout.CategoriesRequested += () => Safe(EditCategories);
        flyout.LocationsRequested += () => Safe(EditLocations);

        // Zoom bar ↔ Nodify viewport zoom (no binding: a local set would break a
        // OneWay binding, and TwoWay would zoom around the top-left corner).
        System.ComponentModel.DependencyPropertyDescriptor
            .FromProperty(Nodify.NodifyEditor.ViewportZoomProperty, typeof(Nodify.NodifyEditor))
            .AddValueChanged(Editor, (_, _) => Safe(() => { if (Math.Abs(zoomBar.Zoom - Editor.ViewportZoom) > 0.0005) zoomBar.Zoom = Editor.ViewportZoom; }));
        zoomBar.ZoomChanged += z => Safe(() =>
        {
            if (Math.Abs(z - Editor.ViewportZoom) <= 0.0005) return;
            var centre = new Point(Editor.ViewportLocation.X + Editor.ViewportSize.Width / 2,
                                   Editor.ViewportLocation.Y + Editor.ViewportSize.Height / 2);
            Editor.ZoomAtPosition(z, centre);
        });
    }

    // -------------------------------------------------------------------------
    // Host plumbing (mirrors ActionBuilderPanel)
    // -------------------------------------------------------------------------

    internal void Initialize(UIApplication uiApp,
                             DelegateExternalEventHandler handler,
                             ExternalEvent externalEvent)
    {
        _uiApp = uiApp;
        _handler = handler;
        _externalEvent = externalEvent;
        _initialized = true;
    }

    /// <summary>Called by the host every time the tab is shown; the first
    /// time binds the document and loads the graph.</summary>
    public void EnsureActivated()
    {
        if (_activatedOnce) return;
        _activatedOnce = true;
        QueueLoad();
    }

    /// <summary>True while native edits are unsaved (an open, dirty flyout counts).</summary>
    public bool IsDirty => _session?.IsDirty == true || _form?.IsDirty == true;

    /// <summary>Host: the active project no longer matches this editor → no saving.</summary>
    public void SetSaveBlocked(bool blocked)
    {
        Safe(() =>
        {
            _saveBlocked = blocked;
            UpdateSaveEnabled();
            if (blocked && IsDirty)
                SetStatus("Saving is blocked: the active project does not match this editor.", error: true);
        });
    }

    /// <summary>Nothing to detach; kept for symmetry with ActionBuilderPanel
    /// so the host's close path stays uniform.</summary>
    public void OnHostClosing()
    {
        try { _censusDebounce?.Stop(); } catch { }
        if (_outlinesShown && _handler != null && _externalEvent != null)
        {
            _outlinesShown = false;
            _handler.Queue(app => { try { ContainerOutlines.Hide(app); } catch { /* best effort */ } });
            try { _externalEvent.Raise(); } catch { }
        }
        if (_docChangedHooked && _handler != null && _externalEvent != null)
        {
            _handler.Queue(app =>
            {
                try { app.Application.DocumentChanged -= OnDocumentChanged; } catch { /* already gone */ }
                _docChangedHooked = false;
            });
            try { _externalEvent.Raise(); } catch { }
        }
        try { Editor.ItemsSource = null; Editor.Connections = null; }
        catch { /* cosmetic */ }
    }

    // -------------------------------------------------------------------------
    // Load
    // -------------------------------------------------------------------------

    private void QueueLoad()
    {
        if (_handler == null || _externalEvent == null)
        {
            SetStatus("Panel not initialised.", error: true);
            return;
        }

        ShowOverlay("Loading the Logic Graph from the model…", null);
        _handler.Queue(app =>
        {
            try
            {
                var doc = BindOrGetDoc(app);
                string? raw = ExtensibleStorageManager.LoadRaw(doc);
                JsonObject? registry = raw == null ? null : JsonNode.Parse(raw) as JsonObject;
                string title = doc.Title ?? "Untitled";
                GraphModelCensus? census = null;
                try { census = GraphModelCensusBuilder.Build(doc); } catch { /* badges stay hidden */ }
                HookDocumentChanged(app);

                Dispatcher.InvokeAsync(() => Safe(() =>
                {
                    _census = census;
                    Populate(registry, title);
                }));
            }
            catch (Exception ex)
            {
                Dispatcher.InvokeAsync(() => Safe(() =>
                {
                    ShowOverlay("Could not load the Logic Graph.", ex.Message);
                    SetStatus("Load failed: " + ex.Message, error: true);
                }));
            }
        });
        _externalEvent.Raise();
    }

    private RevitDocument BindOrGetDoc(UIApplication app)
    {
        if (_boundDoc != null)
        {
            if (!_boundDoc.IsValidObject)
                throw new InvalidOperationException("The project this editor was opened for is no longer open.");
            return _boundDoc;
        }
        _boundDoc = app.ActiveUIDocument?.Document
            ?? throw new InvalidOperationException("No active Revit document.");
        return _boundDoc;
    }

    private void Populate(JsonObject? registry, string docTitle)
    {
        CloseFlyout(force: true);
        DetachSession();

        _session = new GraphEditSession(registry);
        _session.VmReplaced += OnVmReplaced;
        _session.Status += OnSessionStatus;
        _session.StateChanged += OnSessionStateChanged;
        _session.Vm.FlowAnimation = tglFlow.IsChecked == true;
        BindVm(_session.Vm);
        OnSessionStateChanged();
        SessionChanged?.Invoke(_session);

        var vm = _session.Vm;
        overlay.Visibility = Visibility.Collapsed;

        if (vm.Nodes.Count == 0)
        {
            SetStatus(registry == null
                ? "No Logic Graph data in this model yet — right-click the canvas to add the first node."
                : "The graph has no nodes — right-click the canvas to add one.");
            return;
        }

        string status = $"Loaded from '{docTitle}' — {vm.Summary}. Double-click a node to edit, right-click for menus, drag ports to connect, Ctrl+Z / Ctrl+Y undo and redo, Ctrl+S saves.";
        if (vm.Warnings.Count > 0)
            status += $"  ⚠ {vm.Warnings.Count} note(s): {string.Join(" | ", vm.Warnings.Take(3))}";
        if (registry != null && _session.UnstoredConditions > 0)
        {
            // Drawing conditions the model doesn't hold yet (Role set outside the
            // graph): make Save available so the Solver and the export get them.
            _session.ForceDirty();
            status += $"  ⚠ {_session.UnstoredConditions} drawing value(s) have conditions the model doesn't hold yet — Save to store them.";
        }
        SetStatus(status, error: false);

        // Items need a layout pass before the extent is known.
        Dispatcher.InvokeAsync(() => Safe(() => Editor.FitToScreen()), DispatcherPriority.ContextIdle);
    }

    private void DetachSession()
    {
        if (_session == null) return;
        _session.VmReplaced -= OnVmReplaced;
        _session.Status -= OnSessionStatus;
        _session.StateChanged -= OnSessionStateChanged;
        _session = null;
    }

    private void BindVm(GraphEditorVm vm)
    {
        DataContext = vm;
        txtSummary.Text = vm.Summary;
        ApplyCensus(vm);
    }

    // -------------------------------------------------------------------------
    // Model census (pass 3c)
    // -------------------------------------------------------------------------

    /// <summary>Stamps the census onto the value rows / nodes / banner. Runs on
    /// every VM (re)build, so it is dictionary lookups only.</summary>
    private void ApplyCensus(GraphEditorVm vm)
    {
        var census = _census;
        int containers = 0, groups = 0, elements = 0, actions = 0;
        foreach (var node in vm.Nodes)
        {
            bool anyContainer = false;
            foreach (var value in node.Values)
            {
                var status = census?.Find(node.Code, value.Name);
                value.Model = status;
                if (status != null)
                {
                    var v = value;
                    v.SelectInRevitCommand = new GraphCommand(_ => SelectGroupsInRevit(v), _ => v.CanShowInRevit);
                    v.OpenContainerViewCommand = new GraphCommand(_ => OpenRevitView(v.Model?.OptViewId, v.Model?.OptViewName), _ => v.HasOptView);
                    v.OpenDxViewCommand = new GraphCommand(_ => OpenRevitView(v.Model?.DxViewId, v.Model?.DxViewName), _ => v.HasDxView);
                    if (status.HasContainer) { anyContainer = true; containers++; groups += status.GroupCount; elements += status.ElementCount; }
                    actions += status.ActionCount;
                }
            }
            node.StaleNoContainer = node.NoContainer && anyContainer;
        }

        if (census == null)
        {
            vm.ModelBanner = string.Empty;
            vm.CensusText = string.Empty;
            return;
        }
        vm.ModelBanner = census.StackedAtCore
            ? $"{(census.StackedMode == "SolveAll" ? "A legacy Solve All record" : "Base House")} is ON — option groups are in the Core. Turn Base House off before generating or assigning containers."
            : string.Empty;
        vm.CensusText = $"model: {containers} container(s) · {groups} group(s) · {elements} element(s) · {actions} action(s) · {census.TakenAt:HH:mm:ss}";
    }

    /// <summary>Re-read the census only (no graph reload).</summary>
    private void QueueCensus()
    {
        if (_handler == null || _externalEvent == null || _censusQueued) return;
        _censusQueued = true;
        _handler.Queue(app =>
        {
            GraphModelCensus? census = null;
            try { census = GraphModelCensusBuilder.Build(BindOrGetDoc(app)); } catch { /* keep the old one */ }
            Dispatcher.InvokeAsync(() => Safe(() =>
            {
                _censusQueued = false;
                if (census != null) { _census = census; if (_session != null) ApplyCensus(_session.Vm); }
            }));
        });
        _externalEvent.Raise();
    }

    private void BtnRefreshCensus_Click(object sender, RoutedEventArgs e) => Safe(QueueCensus);

    /// <summary>Inside an API context: subscribe once. The handler only starts a
    /// WPF debounce timer — no API calls there (and it never throws: an
    /// exception in a Revit event handler kills Revit).</summary>
    private void HookDocumentChanged(UIApplication app)
    {
        if (_docChangedHooked) return;
        try
        {
            app.Application.DocumentChanged += OnDocumentChanged;
            _docChangedHooked = true;
        }
        catch { /* live refresh unavailable */ }
    }

    private void OnDocumentChanged(object? sender, RevitDocumentChangedEventArgs e)
    {
        try
        {
            if (_saving || _picking) return;
            Dispatcher.InvokeAsync(() => Safe(() =>
            {
                _censusDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
                _censusDebounce.Tick -= CensusDebounce_Tick;
                _censusDebounce.Tick += CensusDebounce_Tick;
                _censusDebounce.Stop();
                _censusDebounce.Start();
            }));
        }
        catch { /* never throw out of a Revit event */ }
    }

    private void CensusDebounce_Tick(object? sender, EventArgs e) => Safe(() =>
    {
        _censusDebounce?.Stop();
        QueueCensus();
    });

    // -------------------------------------------------------------------------
    // Show in Revit / Find in Revit (pass 3c)
    // -------------------------------------------------------------------------

    private void SelectGroupsInRevit(GraphValueVm value)
    {
        var ids = value.Model?.GroupIds;
        if (_handler == null || _externalEvent == null || ids == null || ids.Count == 0) return;
        string label = $"{value.Node.Code} : {value.Name}";
        _handler.Queue(app =>
        {
            string message; bool error = false;
            try
            {
                var doc = BindOrGetDoc(app);
                var uiDoc = app.ActiveUIDocument;
                if (uiDoc == null || !uiDoc.Document.Equals(doc))
                    throw new InvalidOperationException("The active project is not the one this editor is bound to.");
                var elementIds = ids.Select(i => new RevitElementId(i)).Where(i => doc.GetElement(i) != null).ToList();
                if (elementIds.Count == 0) throw new InvalidOperationException("The groups no longer exist — refresh the status.");
                uiDoc.Selection.SetElementIds(elementIds);
                try { uiDoc.ShowElements(elementIds); }
                catch { message = $"Selected {elementIds.Count} group(s) of {label}; they are not visible in the active view — open the container view."; goto done; }
                message = $"Selected and zoomed to {elementIds.Count} group(s) of {label}.";
            }
            catch (Exception ex) { message = "Select in Revit failed: " + ex.Message; error = true; }
            done:
            Dispatcher.InvokeAsync(() => Safe(() => SetStatus(message, error)));
        });
        _externalEvent.Raise();
    }

    private void OpenRevitView(long? viewId, string? viewName)
    {
        if (_handler == null || _externalEvent == null || viewId == null) return;
        _handler.Queue(app =>
        {
            string message; bool error = false;
            try
            {
                var doc = BindOrGetDoc(app);
                var uiDoc = app.ActiveUIDocument;
                if (uiDoc == null || !uiDoc.Document.Equals(doc))
                    throw new InvalidOperationException("The active project is not the one this editor is bound to.");
                if (doc.GetElement(new RevitElementId(viewId.Value)) is not RevitView view)
                    throw new InvalidOperationException($"View '{viewName}' no longer exists — refresh the status.");
                uiDoc.RequestViewChange(view);
                message = $"Opening {view.Name}.";
            }
            catch (Exception ex) { message = "Open view failed: " + ex.Message; error = true; }
            Dispatcher.InvokeAsync(() => Safe(() => SetStatus(message, error)));
        });
        _externalEvent.Raise();
    }

    /// <summary>Find in Revit: the current Revit selection, else a pick; the
    /// element (or its enclosing group) is looked up in the census and the
    /// owning node is selected and brought into view.</summary>
    private void BtnFindInRevit_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (_handler == null || _externalEvent == null || _session == null || _picking) return;
        var census = _census;
        if (census == null) { SetStatus("Model status is not loaded yet — press Status first.", error: true); return; }

        _picking = true;
        _handler.Queue(app =>
        {
            string? valueCode = null; string? elementLabel = null; string? failure = null; bool picked = false;
            try
            {
                var doc = BindOrGetDoc(app);
                var uiDoc = app.ActiveUIDocument;
                if (uiDoc == null || !uiDoc.Document.Equals(doc))
                    throw new InvalidOperationException("The active project is not the one this editor is bound to.");

                RevitElement? element = null;
                var selected = uiDoc.Selection.GetElementIds();
                if (selected.Count > 0) element = doc.GetElement(selected.First());
                else
                {
                    picked = true;
                    Dispatcher.InvokeAsync(() => { try { PickUiStarted?.Invoke(); } catch { } });
                    try
                    {
                        var r = uiDoc.Selection.PickObject(RevitObjectType.Element, "Pick an element to find its option value in the Logic Graph");
                        element = doc.GetElement(r.ElementId);
                    }
                    catch (RevitOperationCanceled) { element = null; }
                }

                if (element != null)
                {
                    elementLabel = $"{element.Category?.Name ?? element.GetType().Name} {element.Id.Value}";
                    // The element, then its enclosing groups upward.
                    for (RevitElement? cur = element; cur != null && valueCode == null;)
                    {
                        if (census.ElementValueCodes.TryGetValue(cur.UniqueId, out var code)) { valueCode = code; break; }
                        if (cur.GroupId == null || cur.GroupId == RevitElementId.InvalidElementId) break;
                        cur = doc.GetElement(cur.GroupId);
                    }
                    if (valueCode == null && element is RevitGroup g && census.ElementValueCodes.TryGetValue(g.UniqueId, out var gc)) valueCode = gc;
                }
            }
            catch (Exception ex) { failure = ex.Message; }

            Dispatcher.InvokeAsync(() => Safe(() =>
            {
                _picking = false;
                if (picked) { try { PickUiEnded?.Invoke(); } catch { } }
                if (failure != null) { SetStatus("Find in Revit failed: " + failure, error: true); return; }
                if (elementLabel == null) { SetStatus("Find in Revit cancelled."); return; }
                if (valueCode == null) { SetStatus($"{elementLabel} is not inside any option container (Core or unassigned)."); return; }
                if (!census.ByValueCode.TryGetValue(valueCode, out var status)) { SetStatus($"{elementLabel} belongs to container '{valueCode}', which is not a graph value."); return; }
                FocusValue(status.OptionCode, status.ValueName, elementLabel);
            }));
        });
        _externalEvent.Raise();
    });

    private void FocusValue(string optionCode, string valueName, string elementLabel)
    {
        if (_session == null) return;
        var node = _session.Vm.Nodes.FirstOrDefault(n => string.Equals(n.Code, optionCode, StringComparison.OrdinalIgnoreCase));
        if (node == null) { SetStatus($"{elementLabel} belongs to {optionCode} : {valueName}, but that option is not in the graph."); return; }
        foreach (var n in _session.Vm.Nodes) n.IsSelected = ReferenceEquals(n, node);
        foreach (var g in _session.Vm.Groups) g.IsSelected = false;
        var rect = new Rect(node.Location, node.Size.Width > 0 ? node.Size : new Size(280, 200));
        try { Editor.BringIntoView(rect); } catch { /* cosmetic */ }
        SetStatus($"{elementLabel} → {node.Code} : {valueName}");
    }

    private void OnVmReplaced(GraphEditorVm vm) => Safe(() => { BindVm(vm); SessionChanged?.Invoke(_session); });

    private void OnSessionStatus(string message, bool isError) => Safe(() => SetStatus(message, isError));

    private void OnSessionStateChanged() => Safe(() =>
    {
        UpdateSaveEnabled();
        NotifyDirty();
        (_session?.Vm.UndoCommand as GraphCommand)?.RaiseCanExecuteChanged();
        (_session?.Vm.RedoCommand as GraphCommand)?.RaiseCanExecuteChanged();
    });

    private void NotifyDirty()
    {
        bool dirty = IsDirty;
        if (dirty != _lastDirty)
        {
            _lastDirty = dirty;
            DirtyChanged?.Invoke(dirty);
        }
    }

    // -------------------------------------------------------------------------
    // Selection helpers
    // -------------------------------------------------------------------------

    private List<GraphNodeVm> SelectedNodes() => _session?.Vm.Nodes.Where(n => n.IsSelected).ToList() ?? new();

    /// <summary>Web: the context-menu target when several nodes are selected
    /// is the selection; otherwise the clicked node alone.</summary>
    private List<GraphNodeVm> MenuTargets(GraphNodeVm clicked)
    {
        var selected = SelectedNodes();
        return clicked.IsSelected && selected.Count > 1 ? selected : new List<GraphNodeVm> { clicked };
    }

    private static GraphNodeVm? NodeOf(object sender) => (sender as FrameworkElement)?.DataContext as GraphNodeVm;
    private static GraphGroupVm? GroupOf(object sender) => (sender as FrameworkElement)?.DataContext as GraphGroupVm;

    private GraphNodeVm? FindNode(string? id) => id == null ? null : _session?.Vm.Nodes.FirstOrDefault(n => n.Id == id);
    private GraphGroupVm? FindGroup(string? id) => id == null ? null : _session?.Vm.Groups.FirstOrDefault(g => g.Id == id);

    private Point ViewportCentre()
    {
        var loc = Editor.ViewportLocation;
        var size = Editor.ViewportSize;
        return new Point(loc.X + size.Width / 2 - 110, loc.Y + size.Height / 2 - 60);
    }

    // -------------------------------------------------------------------------
    // Canvas / node / group menus and gestures
    // -------------------------------------------------------------------------

    private void Editor_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        => Safe(() => _lastContextPoint = Editor.MouseLocation);

    private void CanvasMenu_AddOption(object sender, RoutedEventArgs e) => Safe(() => _session?.AddNode(false, _lastContextPoint));
    private void CanvasMenu_AddSubOption(object sender, RoutedEventArgs e) => Safe(() => _session?.AddNode(true, _lastContextPoint));
    private void CanvasMenu_AddGroup(object sender, RoutedEventArgs e) => Safe(() => _session?.AddGroup(_lastContextPoint));

    private void BtnAddOption_Click(object sender, RoutedEventArgs e) => Safe(() => _session?.AddNode(false, ViewportCentre()));
    private void BtnAddSubOption_Click(object sender, RoutedEventArgs e) => Safe(() => _session?.AddNode(true, ViewportCentre()));
    private void BtnGroup_Click(object sender, RoutedEventArgs e) => Safe(() => _session?.GroupNodes(SelectedNodes()));

    private void BtnAddGroup_Click(object sender, RoutedEventArgs e) => Safe(() => _session?.AddGroup(ViewportCentre()));

    // -------------------------------------------------------------------------
    // File menu (web toolbar hamburger: Import JSON / Export JSON / Load / Save / Clear)
    // -------------------------------------------------------------------------

    private void BtnFileMenu_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (btnFileMenu.ContextMenu == null) return;
        btnFileMenu.ContextMenu.PlacementTarget = btnFileMenu;
        btnFileMenu.ContextMenu.IsOpen = true;
    });

    /// <summary>Web handleFileImport: the file's registry replaces the working
    /// graph (the model is untouched until Save; Save then merges into the
    /// model's own blob, so Actions / Containers stay the model's).</summary>
    private void Menu_ImportJson(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (_session == null) return;
        if (IsDirty)
        {
            var choice = MessageBox.Show(Window.GetWindow(this),
                "Importing replaces the graph on this tab and discards its unsaved edits.\n\nContinue?",
                "CTR — Import JSON", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (choice != MessageBoxResult.Yes) return;
        }
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import Logic Graph JSON",
            Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;

        JsonObject? registry;
        try
        {
            registry = JsonNode.Parse(File.ReadAllText(dlg.FileName)) as JsonObject;
            if (registry == null) throw new InvalidOperationException("The file is not a JSON object.");
        }
        catch (Exception ex)
        {
            SetStatus("Failed to parse JSON file: " + ex.Message, error: true);
            return;
        }

        Populate(registry, Path.GetFileName(dlg.FileName));
        _session?.ForceDirty();
        SetStatus($"Imported: {Path.GetFileName(dlg.FileName)} — not in the model until you Save.");
    });

    /// <summary>Format v3: buyer-facing display names from a CSV (Condition =
    /// "OPTION:value", Choice = name — the Chorus options-and-choices export).
    /// One undoable edit; the model is untouched until Save.</summary>
    private void Menu_ImportDisplayNames(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (_session == null) return;
        // An open flyout would write its (stale) value rows back over the names on Save.
        if (flyout.Visibility == Visibility.Visible)
        {
            CloseFlyout(force: false);
            if (flyout.Visibility == Visibility.Visible) return;
        }
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import display names from CSV",
            Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;

        string text;
        string? encodingNote;
        try
        {
            // Shared read: the CSV may still be open in Excel.
            using var fs = new FileStream(dlg.FileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var buffer = new MemoryStream();
            fs.CopyTo(buffer);
            text = DisplayNameCsv.Decode(buffer.ToArray(), out encodingNote);
        }
        catch (Exception ex)
        {
            SetStatus("Could not read the CSV: " + ex.Message, error: true);
            return;
        }

        var rows = DisplayNameCsv.Read(text, out string? error);
        if (error != null) { SetStatus($"{Path.GetFileName(dlg.FileName)}: {error}", error: true); return; }

        var r = _session.ImportDisplayNames(rows);
        string msg = $"Display names from {Path.GetFileName(dlg.FileName)}: {r.NamesSet} name(s) set, {r.Unmatched} row(s) matched no value";
        if (r.Blank > 0) msg += $", {r.Blank} matched row(s) had no name";
        msg += r.Changed == 0 ? " — nothing changed." : $" ({r.Changed} changed) — Save to write them to the model.";
        if (encodingNote != null) msg += $" (The file was {encodingNote}.)";
        SetStatus(msg);
    });

    /// <summary>Web menuExportJSON: the whole registry, pretty-printed, after
    /// the duplicate-code warning.</summary>
    private void Menu_ExportJson(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (_session == null) return;
        if (_form != null && _form.IsDirty && flyout.Visibility == Visibility.Visible && ApplyFlyout())
            CloseFlyout(force: true);
        if (!ConfirmDuplicates("export")) return;

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export Logic Graph JSON",
            Filter = "JSON files (*.json)|*.json",
            FileName = "options_registry.json",
            AddExtension = true,
            DefaultExt = ".json",
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        File.WriteAllText(dlg.FileName, _session.ExportFull().ToIndentedJson());
        SetStatus("Exported: " + Path.GetFileName(dlg.FileName));
    });

    /// <summary>Web menuClearGraph: empty canvas; the model keeps its data until Save.</summary>
    private void Menu_ClearGraph(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (_session == null) return;
        var choice = MessageBox.Show(Window.GetWindow(this),
            "Clear every node, connection and group from this tab?\n\nThe model is not changed until you Save.",
            "CTR — Clear Graph Data", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (choice != MessageBoxResult.Yes) return;

        var stripped = _session.Vm.Registry != null ? (JsonObject)_session.Vm.Registry.DeepClone() : new JsonObject();
        foreach (string key in new[] { "Options", "SubOptions", "Groups", "GraphLayout" }) stripped.Remove(key);
        Populate(stripped, "cleared");
        _session?.ForceDirty();
        SetStatus("Graph cleared — Save to write the empty graph to the model, Reload to get it back.");
    });

    /// <summary>Diagnostic toggle (user, 2026-10-15, after the graph lost its
    /// containers): temporary outlines of every option container in the active
    /// Revit view + a report of what the census can and cannot match. The
    /// graph's values go in as plain strings so the match uses THIS tab's
    /// working copy; the second click removes the outlines.</summary>
    private void Menu_ContainerOutlines(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (_handler == null || _externalEvent == null) return;

        if (_outlinesShown)
        {
            _handler.Queue(app =>
            {
                string message; bool error = false;
                try { message = ContainerOutlines.Hide(app); }
                catch (Exception ex) { message = "Removing the container outlines failed: " + ex.Message; error = true; }
                Dispatcher.InvokeAsync(() => Safe(() =>
                {
                    _outlinesShown = false;
                    UpdateOutlinesMenu();
                    SetStatus(message, error);
                }));
            });
            _externalEvent.Raise();
            return;
        }

        var graph = _session?.Vm.Nodes
            .SelectMany(n => n.Values.Select(v => new GraphValueRef(n.Code, v.Name, n.NoContainer)))
            .ToList() ?? new List<GraphValueRef>();
        var census = _census;
        string censusText = census == null
            ? "not loaded (the census build failed or has not run — press Status)"
            : $"{census.ByValueCode.Count} container(s), read at {census.TakenAt:HH:mm:ss}";

        SetStatus("Reading the containers and drawing their outlines…");
        _handler.Queue(app =>
        {
            ContainerOutlineResult? result = null;
            string? failure = null;
            try { result = ContainerOutlines.Show(app, BindOrGetDoc(app), graph, censusText); }
            catch (Exception ex) { failure = ex.Message; }

            Dispatcher.InvokeAsync(() => Safe(() =>
            {
                if (result == null)
                {
                    SetStatus("Container outlines failed: " + failure, error: true);
                    return;
                }
                _outlinesShown = result.Shown;
                UpdateOutlinesMenu();
                SetStatus(result.Summary, result.HasProblems);
                ContainerOutlineReportWindow.Show(Window.GetWindow(this), result.Report);
            }));
        });
        _externalEvent.Raise();
    });

    private void UpdateOutlinesMenu()
    {
        var item = btnFileMenu.ContextMenu?.Items.OfType<System.Windows.Controls.MenuItem>()
            .FirstOrDefault(m => m.Tag as string == "containerOutlines");
        if (item == null) return;
        item.Header = _outlinesShown ? "Hide Container Outlines" : "Show Container Outlines (Current View)";
        item.IsChecked = _outlinesShown;
    }

    /// <summary>Web openDuplicateModal / exportAnyway: duplicate node codes
    /// are allowed but warned about before a save or export.</summary>
    private bool ConfirmDuplicates(string verb)
    {
        if (_session == null) return false;
        var dups = _session.DuplicateCodes();
        if (dups.Count == 0) return true;
        string list = string.Join("\n", dups.Select(d => $"  {d.Code}  ({d.Count} occurrences)"));
        var choice = MessageBox.Show(Window.GetWindow(this),
            $"Duplicate node IDs found:\n\n{list}\n\nOptions and SubOptions are keyed by ID, so only one of each will survive.\n\n{char.ToUpper(verb[0]) + verb[1..]} anyway?",
            "CTR — Duplicate IDs", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        return choice == MessageBoxResult.Yes;
    }

    private void Node_DoubleClick(object sender, MouseButtonEventArgs e) => Safe(() =>
    {
        if (e.ChangedButton != MouseButton.Left || e.ClickCount != 2) return;
        if (e.OriginalSource is DependencyObject d && (FindAncestor<Nodify.Connector>(d) != null || FindAncestor<ButtonBase>(d) != null)) return;
        var node = NodeOf(sender);
        if (node == null) return;
        e.Handled = true;
        OpenEdit(node);
    });

    private void NodeMenu_Edit(object sender, RoutedEventArgs e) => Safe(() => { var n = NodeOf(sender); if (n != null) OpenEdit(n); });
    private void NodeMenu_Duplicate(object sender, RoutedEventArgs e) => Safe(() => { var n = NodeOf(sender); if (n != null) _session?.DuplicateNodes(MenuTargets(n)); });
    private void NodeMenu_Copy(object sender, RoutedEventArgs e) => Safe(() => { var n = NodeOf(sender); if (n != null) _session?.CopyNodes(MenuTargets(n)); });
    private void CanvasMenu_Paste(object sender, RoutedEventArgs e) => Safe(() => _session?.Paste());
    private void BtnHelp_Click(object sender, RoutedEventArgs e) => Safe(() => HelpRequested?.Invoke());
    private void NodeMenu_ToggleRequired(object sender, RoutedEventArgs e) => Safe(() => { var n = NodeOf(sender); if (n != null) _session?.ToggleRequired(MenuTargets(n)); });
    private void NodeMenu_DisconnectAll(object sender, RoutedEventArgs e) => Safe(() => { var n = NodeOf(sender); if (n != null) _session?.DisconnectNodes(MenuTargets(n)); });
    private void NodeMenu_Group(object sender, RoutedEventArgs e) => Safe(() => { var n = NodeOf(sender); if (n != null) _session?.GroupNodes(MenuTargets(n)); });
    private void NodeMenu_Delete(object sender, RoutedEventArgs e) => Safe(() =>
    {
        var n = NodeOf(sender);
        if (n == null) return;
        var targets = MenuTargets(n);
        if (targets.Any(t => t.Id == _editingNodeId)) CloseFlyout(force: true);
        _session?.DeleteNodes(targets);
    });

    private void Group_DoubleClick(object sender, MouseButtonEventArgs e) => Safe(() =>
    {
        if (e.ChangedButton != MouseButton.Left) return;
        var g = GroupOf(sender);
        if (g == null) return;
        e.Handled = true;
        OpenGroupEdit(g);
    });

    private void Group_ResizeCompleted(object sender, ResizeEventArgs e) => Safe(() => _session?.CommitMoves());
    private void GroupMenu_Edit(object sender, RoutedEventArgs e) => Safe(() => { var g = GroupOf(sender); if (g != null) OpenGroupEdit(g); });
    private void GroupMenu_Delete(object sender, RoutedEventArgs e) => Safe(() =>
    {
        var g = GroupOf(sender);
        if (g == null) return;
        if (g.Id == _editingGroupId) CloseFlyout(force: true);
        _session?.DeleteGroups(new[] { g });
    });

    private static T? FindAncestor<T>(DependencyObject start) where T : DependencyObject
    {
        for (DependencyObject? d = start; d != null; d = VisualTreeHelper.GetParent(d))
            if (d is T t) return t;
        return null;
    }

    // -------------------------------------------------------------------------
    // Edit flyout (web #edit-modal.edit-flyout)
    // -------------------------------------------------------------------------

    private void OpenEdit(GraphNodeVm node)
    {
        if (_session == null) return;
        if (flyout.Visibility == Visibility.Visible && _editingNodeId == node.Id) { flyout.FocusCode(); return; }
        if (!ConfirmDiscardEdits()) return;

        _form = new NodeEditVm(node, _session.Categories, _session.LocationName);
        _form.PropertyChanged += Form_PropertyChanged;
        _editingNodeId = node.Id;
        _editingGroupId = null;
        flyout.DataContext = _form;
        flyout.Visibility = Visibility.Visible;
        flyout.FocusCode();
    }

    private void OpenGroupEdit(GraphGroupVm group)
    {
        if (_session == null) return;
        if (flyout.Visibility == Visibility.Visible && _editingGroupId == group.Id) { flyout.FocusCode(); return; }
        if (!ConfirmDiscardEdits()) return;

        _form = new NodeEditVm(group, _session.Categories, _session.LocationName);
        _form.PropertyChanged += Form_PropertyChanged;
        _editingGroupId = group.Id;
        _editingNodeId = null;
        flyout.DataContext = _form;
        flyout.Visibility = Visibility.Visible;
        flyout.FocusCode();
    }

    private void Form_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NodeEditVm.IsDirty)) Safe(NotifyDirty);
    }

    /// <summary>Web confirmDiscardEdits.</summary>
    private bool ConfirmDiscardEdits()
    {
        if (_form == null || !_form.IsDirty || flyout.Visibility != Visibility.Visible) return true;
        var choice = MessageBox.Show(Window.GetWindow(this),
            $"Discard unsaved changes to \"{_form.Code}\"?",
            "CTR — Unsaved Edits", MessageBoxButton.YesNo, MessageBoxImage.Question);
        return choice == MessageBoxResult.Yes;
    }

    private void CloseFlyout(bool force)
    {
        if (flyout.Visibility != Visibility.Visible) return;
        if (!force && !ConfirmDiscardEdits()) return;
        if (_form != null) _form.PropertyChanged -= Form_PropertyChanged;
        _form = null;
        _editingNodeId = null;
        _editingGroupId = null;
        flyout.DataContext = null;
        flyout.Visibility = Visibility.Collapsed;
        NotifyDirty();
        Editor.Focus();
    }

    /// <summary>Web applyNodeEditForm + saveModal / saveGroupModal.</summary>
    private bool ApplyFlyout()
    {
        if (_session == null || _form == null) return false;
        if (_form.IsGroup)
        {
            var group = FindGroup(_editingGroupId);
            if (group == null) { SetStatus("That group no longer exists.", error: true); return false; }
            return _session.ApplyGroupEdit(group, _form);
        }
        var node = FindNode(_editingNodeId);
        if (node == null) { SetStatus("That node no longer exists.", error: true); return false; }
        return _session.ApplyNodeEdit(node, _form);
    }

    private void FlyoutSave()
    {
        if (ApplyFlyout()) CloseFlyout(force: true);
    }

    /// <summary>Web duplicateFromEditor: save, clone below, open the clone.</summary>
    private void FlyoutDuplicate()
    {
        if (_session == null || _form == null || _form.IsGroup) return;
        if (!ApplyFlyout()) return;
        var node = FindNode(_editingNodeId);
        CloseFlyout(force: true);
        if (node == null) return;
        var clone = _session.DuplicateBelow(node);
        if (clone != null) OpenEdit(clone);
    }

    private void FlyoutDelete()
    {
        if (_session == null || _form == null) return;
        if (_form.IsGroup)
        {
            var group = FindGroup(_editingGroupId);
            CloseFlyout(force: true);
            if (group != null) _session.DeleteGroups(new[] { group });
            return;
        }
        var node = FindNode(_editingNodeId);
        CloseFlyout(force: true);
        if (node != null) _session.DeleteNodes(new[] { node });
    }

    private void EditCategories()
    {
        if (_session == null) return;
        if (CatalogueDialogs.EditCategories(Window.GetWindow(this), _session))
            _form?.RefreshCategories(_session.Categories);
    }

    private void EditLocations()
    {
        if (_session == null) return;
        if (CatalogueDialogs.EditLocations(Window.GetWindow(this), _session))
            _form?.RefreshLocationNames();
    }

    // -------------------------------------------------------------------------
    // Editing glue
    // -------------------------------------------------------------------------

    /// <summary>Nodify raises this once per completed drag (any number of items).</summary>
    private void Editor_ItemsMoved(object sender, ItemsMovedEventArgs e) => Safe(() => _session?.CommitMoves());

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        Safe(() =>
        {
            bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            bool inText = e.OriginalSource is TextBoxBase || e.OriginalSource is System.Windows.Controls.ComboBox;
            bool inFlyout = e.OriginalSource is DependencyObject d && FindAncestor<NodeEditPanel>(d) != null;

            if (ctrl && e.Key == Key.S)
            {
                e.Handled = true;
                if (btnSave.IsEnabled) _ = SaveAsync();
            }
            else if (inFlyout)
            {
                // The flyout owns its keys except Escape outside a field (Cancel) and Ctrl+Enter (Save).
                if (e.Key == Key.Escape && !inText) { e.Handled = true; CloseFlyout(force: false); }
                else if (ctrl && e.Key == Key.Enter) { e.Handled = true; FlyoutSave(); }
            }
            else if (ctrl && e.Key == Key.Z && !shift)
            {
                e.Handled = true;
                _session?.Undo();
            }
            else if ((ctrl && e.Key == Key.Y) || (ctrl && shift && e.Key == Key.Z))
            {
                e.Handled = true;
                _session?.Redo();
            }
            else if (ctrl && e.Key == Key.G)
            {
                e.Handled = true;
                _session?.GroupNodes(SelectedNodes());
            }
            else if (ctrl && e.Key == Key.D)
            {
                e.Handled = true;
                _session?.DuplicateNodes(SelectedNodes());
            }
            else if (ctrl && e.Key == Key.C && !inText)
            {
                e.Handled = true;
                _session?.CopyNodes(SelectedNodes());
            }
            else if (ctrl && e.Key == Key.V && !inText)
            {
                e.Handled = true;
                _session?.Paste();
            }
            else if (e.Key == Key.F1)
            {
                e.Handled = true;
                HelpRequested?.Invoke();
            }
            else if (e.Key == Key.Delete && !inText)
            {
                if (_session == null) return;
                e.Handled = true;
                if (_session.Vm.Connections.Any(c => c.IsSelected))
                {
                    _session.RemoveSelectedConnections();
                }
                else
                {
                    var nodes = SelectedNodes();
                    if (nodes.Any(n => n.Id == _editingNodeId) || _session.Vm.Groups.Any(g => g.IsSelected && g.Id == _editingGroupId))
                        CloseFlyout(force: true);
                    _session.DeleteSelected();
                }
            }
            else if (e.Key == Key.Enter && !inText)
            {
                var nodes = SelectedNodes();
                if (nodes.Count == 1) { e.Handled = true; OpenEdit(nodes[0]); }
            }
            else if (e.Key == Key.Escape && flyout.Visibility == Visibility.Visible)
            {
                e.Handled = true;
                CloseFlyout(force: false);
            }
        });
    }

    // -------------------------------------------------------------------------
    // Save
    // -------------------------------------------------------------------------

    private void UpdateSaveEnabled()
    {
        bool sessionDirty = _session?.IsDirty == true;
        btnSave.IsEnabled = sessionDirty && !_saveBlocked && !_saving && _initialized;
        btnSave.ToolTip = _saveBlocked ? "Saving is blocked — the active project does not match this editor"
                        : sessionDirty ? "Save the graph to the model (Ctrl+S)"
                        : "No unsaved changes";
    }

    private void BtnSave_Click(object sender, RoutedEventArgs e) => Safe(() => _ = SaveAsync());

    /// <summary>Exports the graph on the WPF thread, then writes it into the
    /// model inside a queued op (one transaction). Completes on the WPF thread
    /// with true on success; the host awaits this from its close prompt. An
    /// open flyout with edits is applied first (web saveAllDirty behaviour).</summary>
    public Task<bool> SaveAsync()
    {
        var tcs = new TaskCompletionSource<bool>();
        if (_session == null || _handler == null || _externalEvent == null || _saveBlocked || _saving)
        {
            tcs.SetResult(false);
            return tcs.Task;
        }

        if (_form != null && _form.IsDirty && flyout.Visibility == Visibility.Visible)
        {
            if (ApplyFlyout()) CloseFlyout(force: true);
        }
        if (!ConfirmDuplicates("save"))
        {
            tcs.SetResult(false);
            return tcs.Task;
        }

        JsonObject export;
        try
        {
            export = _session.Export();
        }
        catch (Exception ex)
        {
            SetStatus("Export failed: " + ex.Message, error: true);
            tcs.SetResult(false);
            return tcs.Task;
        }

        var session = _session;
        var catalogues = _session.Vm.Registry;
        _saving = true;
        UpdateSaveEnabled();
        SetStatus("Saving to the model…");

        _handler.Queue(app =>
        {
            JsonObject? merged = null;
            string? error = null;
            try
            {
                var doc = BindOrGetDoc(app);
                string? raw = ExtensibleStorageManager.LoadRaw(doc);
                var stored = raw == null ? null : JsonNode.Parse(raw) as JsonObject;
                merged = GraphRegistryWriter.MergeIntoStored(stored, export, catalogues);
                string json = merged.ToCompactJson();

                using var txn = new Transaction(doc, "CT | Revit: Save Logic Graph");
                txn.Start();
                ExtensibleStorageManager.SaveRaw(doc, json);
                if (txn.Commit() != TransactionStatus.Committed)
                    throw new InvalidOperationException("Revit refused to commit the save transaction.");
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            Dispatcher.InvokeAsync(() => Safe(() =>
            {
                _saving = false;
                if (error == null && merged != null)
                {
                    if (ReferenceEquals(session, _session)) session.MarkSaved(merged);
                    UpdateSaveEnabled();
                    SetStatus($"Saved to the model at {DateTime.Now:HH:mm:ss}.");
                    Saved?.Invoke();
                    tcs.TrySetResult(true);
                    QueueCensus();
                }
                else
                {
                    UpdateSaveEnabled();
                    SetStatus("Save failed: " + error, error: true);
                    tcs.TrySetResult(false);
                }
            }));
        });
        _externalEvent.Raise();
        return tcs.Task;
    }

    // -------------------------------------------------------------------------
    // Toolbar
    // -------------------------------------------------------------------------

    private void BtnReload_Click(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (IsDirty)
        {
            var choice = MessageBox.Show(Window.GetWindow(this),
                "Reloading discards the unsaved edits on this tab.\n\nReload anyway?",
                "CTR — Unsaved Changes", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (choice != MessageBoxResult.Yes) return;
        }
        QueueLoad();
    });

    private void BtnFit_Click(object sender, RoutedEventArgs e) => Safe(() => Editor.FitToScreen());
    private void BtnZoomIn_Click(object sender, RoutedEventArgs e) => Safe(() => Editor.ZoomIn());
    private void BtnZoomOut_Click(object sender, RoutedEventArgs e) => Safe(() => Editor.ZoomOut());

    private void TglFlow_Changed(object sender, RoutedEventArgs e) => Safe(() =>
    {
        if (_session != null) _session.Vm.FlowAnimation = tglFlow.IsChecked == true;
    });

    private void Map_Zoom(object sender, ZoomEventArgs e) => Safe(() =>
        Editor.ZoomAtPosition(e.Zoom, e.Location));

    // -------------------------------------------------------------------------
    // Theme — values mirror common.css tokens (see LogicGraphWindow.ApplyTheme)
    // -------------------------------------------------------------------------

    public void ApplyTheme(string theme)
    {
        Safe(() =>
        {
            _dark = theme == "dark";
            LgPalette.Apply(Resources, _dark);
        });
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private void ShowOverlay(string title, string? detail)
    {
        txtOverlayTitle.Text = title;
        txtOverlayDetail.Text = detail ?? string.Empty;
        overlay.Visibility = Visibility.Visible;
    }

    private void SetStatus(string text, bool error = false)
    {
        txtStatus.Text = text;
        txtStatus.Foreground = error
            ? new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44))
            : (Brush)FindResource("LgTextTertiary");
    }

    private void Safe(Action body)
    {
        try { body(); }
        catch (Exception ex)
        {
            try { SetStatus("Error: " + ex.Message, error: true); }
            catch { /* give up quietly */ }
        }
    }
}

// =============================================================================
// Spark connection
// =============================================================================

/// <summary>Nodify's bezier Connection whose DIRECTIONAL arrows are drawn as
/// dots — the web editor's flow "sparks" (its arrowheads were removed
/// 2026-09-20). BaseConnection.ArrowShape only affects the END arrows;
/// DrawDirectionalArrowheadGeometry always draws a triangle, hence the override.</summary>
public class SparkConnection : Nodify.Connection
{
    /// <summary>Extra clickable band either side of the wire, in graph units.
    /// The stroke is only 1.5 px, so without this the cursor has to land on
    /// the exact pixel to hover, select or right-click a wire.</summary>
    private const double HitPadding = 6.0;

    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters)
    {
        var geometry = DefiningGeometry;
        if (geometry != null)
        {
            var pen = new Pen(null, StrokeThickness + HitPadding * 2);
            if (geometry.StrokeContains(pen, hitTestParameters.HitPoint))
                return new PointHitTestResult(this, hitTestParameters.HitPoint);
        }
        return base.HitTestCore(hitTestParameters);
    }

    protected override void DrawDirectionalArrowheadGeometry(StreamGeometryContext context,
                                                             Vector direction, Point location)
    {
        double r = Math.Max(1.5, ArrowSize.Width / 2);
        var left = new Point(location.X - r, location.Y);
        var right = new Point(location.X + r, location.Y);
        var radius = new Size(r, r);
        context.BeginFigure(left, isFilled: true, isClosed: true);
        context.ArcTo(right, radius, 0, false, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: true);
        context.ArcTo(left, radius, 0, false, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: true);
    }
}

// =============================================================================
// Converters
// =============================================================================

/// <summary>PortTone → frozen brush (web .port.option / .suboption / .port-required / .port-logic / .port-dependent).</summary>
internal sealed class PortToneBrushConverter : IValueConverter
{
    private static readonly Brush Option     = Frozen("#0097BC");
    private static readonly Brush SubOption  = Frozen("#A0CE67");
    private static readonly Brush Required   = Frozen("#EF4444");
    private static readonly Brush Logic      = Frozen("#F97316");
    private static readonly Brush Dependent  = Frozen("#6B7280");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        PortTone.SubOption => SubOption,
        PortTone.Required => Required,
        PortTone.Logic => Logic,
        PortTone.Dependent => Dependent,
        _ => Option,
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();

    internal static Brush Frozen(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }
}

/// <summary>Node accent name → frozen brush for the top bar.</summary>
internal sealed class AccentBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => (value as string) switch
    {
        "required" => PortToneBrushConverter.Frozen("#EF4444"),
        "logic" => PortToneBrushConverter.Frozen("#F97316"),
        "dependent" => PortToneBrushConverter.Frozen("#6B7280"),
        "suboption" => PortToneBrushConverter.Frozen("#A0CE67"),
        _ => PortToneBrushConverter.Frozen("#0097BC"),
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
