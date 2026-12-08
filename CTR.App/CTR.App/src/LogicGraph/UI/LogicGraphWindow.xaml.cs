// =============================================================================
// CTR Logic Graph — WPF Window Code-Behind (native-only since 2026-09-21)
// =============================================================================
// Hosts the three native panels behind a tab strip:
//   Logic Graph    Native.GraphPanel        (Nodify node editor; owns the session)
//   Logic Tree     Native.TreePanel         (same session as a hierarchy)
//   Action Builder ActionBuilderPanel       (record / replay model actions)
//
// The WebView2 SPA (Graph Visualizer, Logic Tree, Database Manager tabs) and
// its JSON message bridge were RETIRED on 2026-09-21 — RevitInteropHandler and
// Resources/Web are gone with it. What the SPA owned now lives natively:
//   theme     UiPrefs.Theme (light | dark) → ApplyTheme on the chrome + every panel
//   help      HelpWindow (floating, non-modal; F1 / the ? button) + the online page
//
// API context rule (still the important one): every ExternalEvent pair is
// created HERE, in the ribbon command's Execute context, and handed to the
// panels; the panels touch the Revit API only inside queued ops.
// =============================================================================

using System.Windows;
using System.Windows.Input;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using CTR.App.LogicGraph.Handlers;
using CTR.App.LogicGraph.Native;
using CTR.App.UI;

namespace CTR.App.LogicGraph.UI;

public partial class LogicGraphWindow : Window
{
    private readonly UIApplication _uiApp;
    private bool _forceClose;

    private readonly ActionBuilderPanel _actionBuilder;
    private readonly DelegateExternalEventHandler _actionBuilderHandler;
    private readonly ExternalEvent _actionBuilderEvent;

    private readonly DelegateExternalEventHandler _nativeGraphHandler;
    private readonly ExternalEvent _nativeGraphEvent;
    private readonly GraphPanel _nativeGraph;
    private readonly TreePanel _nativeTree;

    private HelpWindow? _help;
    private KeyboardMessageGuard? _keyGuard;
    private string _theme = "light";

    /// <summary>Active tab key: graph | tree | actions.</summary>
    private string _activeTabKey = "graph";

    // Document binding: the project this window was opened for.
    private readonly string _boundDocumentPath;
    private readonly string _boundDocumentTitle;
    private bool _documentMismatch;

    public LogicGraphWindow(UIApplication uiApp)
    {
        InitializeComponent();
        _uiApp = uiApp;

        _actionBuilderHandler = new DelegateExternalEventHandler("CT | Revit Action Builder");
        _actionBuilderEvent = ExternalEvent.Create(_actionBuilderHandler);
        _actionBuilder = new ActionBuilderPanel();
        _actionBuilder.Initialize(uiApp, _actionBuilderHandler, _actionBuilderEvent);
        _actionBuilder.ActionsSaved += OnActionBuilderSaved;
        _actionBuilder.RecordingUiStarted += OnDuckStarted;
        _actionBuilder.RecordingUiEnded += OnDuckEnded;
        actionBuilderHost.Child = _actionBuilder;

        _nativeGraphHandler = new DelegateExternalEventHandler("CT | Revit Logic Graph");
        _nativeGraphEvent = ExternalEvent.Create(_nativeGraphHandler);
        _nativeGraph = new GraphPanel();
        _nativeGraph.Initialize(uiApp, _nativeGraphHandler, _nativeGraphEvent);
        _nativeGraph.DirtyChanged += OnGraphDirtyChanged;
        _nativeGraph.Saved += OnGraphSaved;
        _nativeGraph.PickUiStarted += OnDuckStarted;
        _nativeGraph.PickUiEnded += OnDuckEnded;
        _nativeGraph.HelpRequested += ShowHelp;
        nativeGraphHost.Child = _nativeGraph;

        _nativeTree = new TreePanel();
        _nativeTree.AttachTo(_nativeGraph);
        nativeTreeHost.Child = _nativeTree;

        var activeDoc = uiApp.ActiveUIDocument?.Document;
        _boundDocumentPath = activeDoc?.PathName ?? "";
        _boundDocumentTitle = activeDoc?.Title ?? "No Document";
        txtDocName.Text = _boundDocumentTitle;

        uiApp.ViewActivated += OnViewActivated;
        PreviewKeyDown += (_, e) => { if (e.Key == Key.F1) { ShowHelp(); e.Handled = true; } };

        // An Escape no panel wanted (the flyout, a TextBox, the tree) must do
        // NOTHING — swallow it at the window so it can never close the editor.
        KeyDown += (_, e) => { if (e.Key == Key.Escape) e.Handled = true; };

        // Window-level undo/redo fallback: the panels' own Preview handlers only
        // see keys while focus sits INSIDE them (canvas, tree) — with focus on
        // the chrome, a toolbar button or nothing at all, Ctrl+Z died here.
        // Bubbling KeyDown keeps priority order: a TextBox's text undo and the
        // panels' handled keys never reach this.
        KeyDown += OnUndoRedoShortcut;
    }

    private void OnUndoRedoShortcut(object sender, KeyEventArgs e)
    {
        try
        {
            if (_activeTabKey is not ("graph" or "tree")) return;    // Action Builder has no undo stack
            if (e.OriginalSource is System.Windows.Controls.Primitives.TextBoxBase
                or System.Windows.Controls.ComboBox) return;         // text editing keeps its own undo
            for (var d = e.OriginalSource as DependencyObject; d != null; d = System.Windows.Media.VisualTreeHelper.GetParent(d))
                if (d is Native.NodeEditPanel) return;               // the flyout owns its keys (GraphPanel rule)

            bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            if (ctrl && e.Key == Key.Z && !shift) { _nativeGraph.Session?.Undo(); e.Handled = true; }
            else if ((ctrl && e.Key == Key.Y) || (ctrl && shift && e.Key == Key.Z)) { _nativeGraph.Session?.Redo(); e.Handled = true; }
        }
        catch { /* a key handler must never throw inside Revit */ }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Keep Revit's message pump off our keyboard: without the guard, Revit
        // pre-translates keys pressed in this modeless window against its own
        // shortcuts (Delete fires Revit's Delete command and drops the window
        // behind Revit; Esc closes the window).
        try { _keyGuard = new KeyboardMessageGuard(this); } catch { _keyGuard = null; }
    }

    protected override void OnClosed(EventArgs e)
    {
        try { _keyGuard?.Dispose(); } catch { }
        _keyGuard = null;
        base.OnClosed(e);
    }

    // =========================================================================
    // Lifecycle
    // =========================================================================

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            ApplyTheme(UiPrefs.Theme);
            ActivateTab("graph");
            UpdateStatus("Ready.");
        }
        catch (Exception ex) { UpdateStatus("Startup error: " + ex.Message); }
    }

    private async void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        // Async dirty check: cancel THIS close synchronously, decide, then
        // re-enter Close() with _forceClose set (WPF reads e.Cancel at the
        // first await, so a prompt after an await never blocked the close).
        // RULE (field crash 2026-09-21): Close() must NEVER run synchronously
        // inside this handler — WPF's Window.Close throws "cannot perform this
        // operation while the window is closing" while OnClosing is on the
        // stack, and an exception escaping a WPF handler kills Revit. The
        // re-entry is always posted to the dispatcher after we return. The
        // whole body is also try/caught for the same reason.
        try
        {
            await CloseCore(e);
        }
        catch (Exception ex)
        {
            try { UpdateStatus("Close error: " + ex.Message); } catch { }
        }
    }

    private async Task CloseCore(System.ComponentModel.CancelEventArgs e)
    {
        if (!_forceClose)
        {
            e.Cancel = true;

            // Esc must never close the editor (field report 2026-10-05). The
            // keyboard guard stops Revit turning the keypress into a close,
            // but if a close arrives anyway while Esc is still physically down
            // (the close cascade runs synchronously), veto it outright. The
            // title-bar X, Alt+F4 and the prompts below are unaffected.
            if (Keyboard.IsKeyDown(Key.Escape)) return;

            if (_actionBuilder.HasUnsavedFailure)
            {
                var abChoice = MessageBox.Show(this,
                    "The Action Builder's last change could not be saved to the Revit model.\n\nClose anyway and lose it?",
                    "CTR — Unsaved Actions", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (abChoice != MessageBoxResult.Yes) return;
            }

            _nativeTree.ApplyOpenEdit();
            if (_nativeGraph.IsDirty)
            {
                var choice = MessageBox.Show(this,
                    "The Logic Graph has unsaved changes.\n\nSave them to the Revit model before closing?",
                    "CTR — Unsaved Changes", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);
                if (choice == MessageBoxResult.Cancel) return;
                if (choice == MessageBoxResult.Yes)
                {
                    bool ok = await _nativeGraph.SaveAsync();
                    if (!ok)
                    {
                        var again = MessageBox.Show(this,
                            "The Logic Graph could not be saved. Close anyway and lose the changes?",
                            "CTR — Save Failed", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                        if (again != MessageBoxResult.Yes) return;
                    }
                }
            }

            _forceClose = true;
            _ = Dispatcher.BeginInvoke(new Action(() => { try { Close(); } catch (Exception ex) { UpdateStatus("Close error: " + ex.Message); } }),
                                       System.Windows.Threading.DispatcherPriority.Background);
            return;
        }

        try { _help?.Close(); } catch { }
        try
        {
            _actionBuilder.OnHostClosing();
            _actionBuilder.ActionsSaved -= OnActionBuilderSaved;
            _actionBuilder.RecordingUiStarted -= OnDuckStarted;
            _actionBuilder.RecordingUiEnded -= OnDuckEnded;
        }
        catch { }
        try
        {
            _nativeGraph.DirtyChanged -= OnGraphDirtyChanged;
            _nativeGraph.Saved -= OnGraphSaved;
            _nativeGraph.PickUiStarted -= OnDuckStarted;
            _nativeGraph.PickUiEnded -= OnDuckEnded;
            _nativeGraph.HelpRequested -= ShowHelp;
            _nativeGraph.OnHostClosing();
            _nativeTree.OnHostClosing();
        }
        catch { }
        try { _uiApp.ViewActivated -= OnViewActivated; } catch { }
    }

    // =========================================================================
    // Document binding
    // =========================================================================

    private void OnViewActivated(object? sender, ViewActivatedEventArgs e)
    {
        var newDoc = e.Document;
        if (newDoc == null) return;
        string newPath = newDoc.PathName ?? "";
        string newTitle = newDoc.Title ?? "";

        bool isSameDoc = !string.IsNullOrEmpty(_boundDocumentPath) && !string.IsNullOrEmpty(newPath)
            ? string.Equals(_boundDocumentPath, newPath, StringComparison.OrdinalIgnoreCase)
            : string.Equals(_boundDocumentTitle, newTitle, StringComparison.OrdinalIgnoreCase);

        bool wasMismatched = _documentMismatch;
        _documentMismatch = !isSameDoc;
        if (_documentMismatch == wasMismatched) return;

        Dispatcher.InvokeAsync(() =>
        {
            try
            {
                if (_documentMismatch)
                {
                    docMismatchBanner.Visibility = Visibility.Visible;
                    txtMismatchDetail.Text = $"Active project is \"{newTitle}\" — this editor is bound to \"{_boundDocumentTitle}\".";
                    statusDot.Fill = System.Windows.Media.Brushes.OrangeRed;
                    statusDot.ToolTip = "Document mismatch — save/load disabled";
                }
                else
                {
                    docMismatchBanner.Visibility = Visibility.Collapsed;
                    statusDot.Fill = Rgb(0xA0, 0xCE, 0x67);
                    statusDot.ToolTip = "Connected to Revit model";
                }
                _nativeGraph.SetSaveBlocked(_documentMismatch);
                _nativeTree.SetSaveBlocked(_documentMismatch);
            }
            catch { /* cosmetic */ }
        });
    }

    // =========================================================================
    // Tab strip
    // =========================================================================

    private void TabButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string key = ReferenceEquals(sender, btnTabTree) ? "tree"
                       : ReferenceEquals(sender, btnTabActions) ? "actions"
                       : "graph";
            ActivateTab(key);
        }
        catch (Exception ex) { UpdateStatus($"Tab switch failed: {ex.Message}"); }
    }

    private void ActivateTab(string key)
    {
        if (_documentMismatch && key != _activeTabKey)
        {
            UpdateStatus("Tab switch blocked: the active project does not match this editor.");
            return;
        }

        nativeGraphHost.Visibility = key == "graph" ? Visibility.Visible : Visibility.Collapsed;
        nativeTreeHost.Visibility = key == "tree" ? Visibility.Visible : Visibility.Collapsed;
        actionBuilderHost.Visibility = key == "actions" ? Visibility.Visible : Visibility.Collapsed;
        _activeTabKey = key;

        btnTabGraph.Tag = key == "graph" ? "active" : null;
        btnTabTree.Tag = key == "tree" ? "active" : null;
        btnTabActions.Tag = key == "actions" ? "active" : null;

        switch (key)
        {
            case "graph": _nativeGraph.EnsureActivated(); break;
            case "tree": _nativeGraph.EnsureActivated(); _nativeTree.EnsureActivated(); break;   // shared session loads in the graph panel
            case "actions": _actionBuilder.EnsureActivated(); break;
        }
    }

    private void OnGraphDirtyChanged(bool dirty)
    {
        try
        {
            badgeGraph.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
            badgeTree.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        }
        catch { /* cosmetic */ }
    }

    private void OnGraphSaved() => UpdateStatus($"Logic Graph saved to the model at {DateTime.Now:HH:mm:ss}.");

    /// <summary>The Action Builder saved actions — the graph's census badges
    /// count them, so re-read it.</summary>
    private void OnActionBuilderSaved(string actionsJson)
    {
        try { _nativeGraph.RefreshCensus(); } catch { /* cosmetic */ }
    }

    // While a recording or a Revit pick runs, this window is the big thing
    // covering the canvas — duck for the duration, come back afterwards.
    private void OnDuckStarted()
    {
        try { WindowState = WindowState.Minimized; } catch { }
    }

    private void OnDuckEnded()
    {
        try
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        }
        catch { }
    }

    // =========================================================================
    // Help + theme (native owners since the SPA retired)
    // =========================================================================

    private void BtnHelp_Click(object sender, RoutedEventArgs e) => ShowHelp();

    private void ShowHelp()
    {
        try
        {
            if (_help == null || !_help.IsLoaded)
            {
                _help = new HelpWindow { Owner = this };
                _help.Closed += (_, _) => _help = null;
                _help.ApplyTheme(_theme);
                _help.Show();
            }
            else
            {
                _help.ApplyTheme(_theme);
                if (_help.WindowState == WindowState.Minimized) _help.WindowState = WindowState.Normal;
                _help.Activate();
            }
        }
        catch (Exception ex) { UpdateStatus("Help failed to open: " + ex.Message); }
    }

    private void BtnTheme_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string next = _theme == "dark" ? "light" : "dark";
            UiPrefs.Theme = next;
            ApplyTheme(next);
        }
        catch (Exception ex) { UpdateStatus("Theme switch failed: " + ex.Message); }
    }

    /// <summary>Light / dark on the chrome and every panel. Values mirror the
    /// Lg* palette (LgPalette) so the chrome reads as the panels' own.</summary>
    private void ApplyTheme(string theme)
    {
        Dispatcher.Invoke(() =>
        {
            _theme = theme == "dark" ? "dark" : "light";
            bool dark = _theme == "dark";

            var bgWindow  = dark ? Rgb(0x1F, 0x1F, 0x23) : SystemColors.WindowBrush;
            var bgChrome  = dark ? Rgb(0x2A, 0x2A, 0x2E) : SystemColors.WindowBrush;
            var fgPrimary = dark ? Rgb(0xE6, 0xE6, 0xE9) : SystemColors.WindowTextBrush;
            var fgMuted   = dark ? Rgb(0xA0, 0xA0, 0xAA) : Rgb(0x66, 0x66, 0x66);
            var border    = dark ? Rgb(0x3A, 0x3A, 0x40) : Rgb(0xCC, 0xCC, 0xCC);

            Background               = bgWindow;
            headerBorder.Background  = bgChrome;
            footerBorder.Background  = bgChrome;
            footerBorder.BorderBrush = border;
            txtDocName.Foreground     = fgPrimary;
            txtStatusLabel.Foreground = fgPrimary;
            txtStatus.Foreground      = fgMuted;
            txtSchema.Foreground      = fgMuted;

            Resources["LgTabBarBg"]    = dark ? Rgb(0x1A, 0x1A, 0x1E) : Rgb(0xFF, 0xFF, 0xFF);
            Resources["LgTabFg"]       = dark ? Rgb(0xA0, 0xA0, 0xB0) : Rgb(0x4A, 0x4A, 0x5A);
            Resources["LgTabFgActive"] = dark ? Rgb(0xF0, 0xF0, 0xF2) : Rgb(0x1A, 0x1A, 0x2E);
            Resources["LgTabHover"]    = dark ? Rgb(0x2A, 0x2A, 0x30) : Rgb(0xED, 0xF0, 0xF3);
            Resources["LgTabBorder"]   = dark ? Rgb(0x2A, 0x2A, 0x30) : Rgb(0xE5, 0xE7, 0xEB);
            btnTheme.Content = dark ? "☀" : "\U0001F313";
            btnTheme.ToolTip = dark ? "Switch to the light theme" : "Switch to the dark theme";

            _actionBuilder.ApplyTheme(_theme);
            _nativeGraph.ApplyTheme(_theme);
            _nativeTree.ApplyTheme(_theme);
            _help?.ApplyTheme(_theme);
        });
    }

    private static System.Windows.Media.SolidColorBrush Rgb(byte r, byte g, byte b)
        => new(System.Windows.Media.Color.FromRgb(r, g, b));

    private void UpdateStatus(string message)
    {
        try { Dispatcher.Invoke(() => txtStatus.Text = message); } catch { }
    }
}
