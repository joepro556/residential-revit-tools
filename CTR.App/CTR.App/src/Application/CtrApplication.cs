// =============================================================================
// CTR.App — Ribbon Application
// =============================================================================
// IExternalApplication entry point. Builds the CT | Revit ribbon at Revit
// startup. Tools are organised by panel; each Add{Panel}Tools method is the
// single registration point for everything on that panel.
//
// Panel layout (left → right on the ribbon, top → bottom in each method):
//
//   Project   : Level Manager · [stack: Text Updater / Crop Visibility /
//                Copy Views] · Smart Filter · — slide-out — Create Worksets
//   Options   : Logic Graph · Schema · Containers · Option Browser ·
//               Container Tools · Option Solver
//   Content   : Content Browser / Family Templates · ACA Import (+ Map Editor)
//               · CabSpec · | · Pipe Systems · 3D Wiring · Flex Duct Skin
//   Edit      : Facade Join · Edge Trim · Swap Family
//   Layout    : Auto Dimensions · [stack: Keynotes / Keynote Editor /
//               Keynote Schedules] · Base House SPLIT (Base House · Option 3D
//               Views) · Align Viewports · Drawing Package
//   (Interop panel — the Export pulldown and LumberLineup Import — removed 2026-12-08)
//   Manage    : Parameter Copy (Family Editor) · Family Check
//
// To add a new tool: write the IExternalCommand, drop a {ToolName}_32.png
// and {ToolName}_16.png into Resources/Icons/, then add one
// RibbonHelper.AddPushButton<TCommand>(...) call to the appropriate
// Add{Panel}Tools method below — registration order = on-ribbon order.
// =============================================================================

using System;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using CTR.App.Commands;
using CTR.App.DockablePanes;
using CTR.App.UI;

namespace CTR.App.Application;

public sealed class CtrApplication : IExternalApplication
{

	internal const string TabName = "CT-R";

	// Panel keys — kept as constants so multiple Add*Tools methods can target
	// the same panel without typo risk. Add new entries as we port more tools.
	internal const string AdminPanel = "Admin";
	internal const string ProjectPanel = "Project";
	internal const string OptionsPanel = "Options";
	internal const string ContentPanel = "Content";
	internal const string EditPanel = "Edit";
	internal const string LayoutPanel = "Layout";
	internal const string ManagePanel = "Manage";

    /// <summary>
    /// Persistent GUID for the Option Sets Browser dockable pane. NEVER change
    /// this — Revit caches the user's pane position by this GUID across
    /// sessions and a changed value orphans those preferences.
    /// </summary>
    public static readonly Guid OptionSetsBrowserPaneGuid =
        new("f3d8a4b2-7e5c-4d29-9c1f-2b8e6a4d7c91");

    /// <summary>Persistent GUID for the Family Browser dockable pane.</summary>
    public static readonly Guid FamilyBrowserPaneGuid =
        new("a5e29c1d-4f87-4b62-9d34-8c7a1e6f2b58");

    private static OptionSetsBrowserPane? _optionSetsBrowserPane;
    private static FamilyBrowserPane?     _familyBrowserPane;

    /// <summary>Source PushButton for the contextual-tab clone — captured at
    /// OnStartup but only consumed in ApplicationInitialized, after Revit
    /// finishes wiring the underlying AdWindows.RibbonButton CommandHandler.</summary>
    private static PushButton? _assignOptionButton;

    /// <summary>Id of the Assign Option clone on the Modify tab. Its host
    /// panel is hidden unless a model group is selected (see the
    /// SelectionChanged wiring in OnStartup / ContextualRibbonHelper).</summary>
    private const string AssignOptionCloneName = "CTR_AssignOption_GroupCtx";

    /// <summary>The live Family/Content Browser pane instance, or null before
    /// OnStartup has run. Lets commands drive the pane (e.g. the Family
    /// Templates button switching it to the Templates tab).</summary>
    public static FamilyBrowserPane? FamilyBrowserPane => _familyBrowserPane;

    /// <summary>The live Option Sets Browser pane instance, or null before
    /// OnStartup has run. Lets commands refresh it after they change the
    /// container data it displays (e.g. Generate Containers).</summary>
    public static OptionSetsBrowserPane? OptionSetsBrowserPane => _optionSetsBrowserPane;

    // Browser ribbon buttons live in RadioButtonGroups, with a hidden
    // ToggleButton as the "off-state sink". RadioButtonGroup enforces
    // "exactly one selected", so we can't deselect by setting Current = null
    // — instead Current is moved between the visible toggle(s) and the
    // off-sink. Drivers: OnDockableFrameVisibilityChanged (open/close) and,
    // for the Content Browser, the pane's ModeChanged event (tab switches).
    //
    // The Option Sets Browser group has one visible toggle. The Content
    // Browser group has two — Content Browser and Family Templates — which
    // act as Families/Templates tab selectors.
    private static RadioButtonGroup? _optionsBrowserGroup;
    private static ToggleButton?     _optionsBrowserToggle;
    private static ToggleButton?     _optionsBrowserOffToggle;
    private static RadioButtonGroup? _familyBrowserGroup;
    private static ToggleButton?     _familyBrowserToggle;      // Families tab
    private static ToggleButton?     _familyTemplatesToggle;    // Templates tab
    private static ToggleButton?     _familyBrowserOffToggle;

    public Result OnStartup(UIControlledApplication application)
    {
		// FIRST: move what earlier builds left under the old brand to the CTR
		// folders, before anything below reads settings. Never throws.
		LegacyFileMigration.Run();

		// Revit's process doesn't probe the add-in directory for transitive
		// NuGet dependencies (Nodify, gong-wpf-dragdrop) on .NET 8. Wire up a
		// resolver early so the runtime can find them.
		// this is particualrly needed when running from the bin\Debug folder though when debugging
		string addinDir = System.IO.Path.GetDirectoryName(typeof(CtrApplication).Assembly.Location)!;
		System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (ctx, assemblyName) =>
		{
			string candidate = System.IO.Path.Combine(addinDir, assemblyName.Name + ".dll");
			return System.IO.File.Exists(candidate) ? ctx.LoadFromAssemblyPath(candidate) : null;
		};



		//  deal with the ribon creation and button wiring
		try
		{
            RibbonHelper.EnsureTab(application, TabName);

			   AddAdminTools(RibbonHelper.EnsurePanel(application, TabName, AdminPanel));
			   AddProjectTools(RibbonHelper.EnsurePanel(application, TabName, ProjectPanel));
            AddOptionsTools(RibbonHelper.EnsurePanel(application, TabName, OptionsPanel));
            AddContentTools(RibbonHelper.EnsurePanel(application, TabName, ContentPanel));
            AddEditTools(RibbonHelper.EnsurePanel(application, TabName, EditPanel));
            AddLayoutTools(RibbonHelper.EnsurePanel(application, TabName, LayoutPanel));
            AddManageTools(RibbonHelper.EnsurePanel(application, TabName, ManagePanel));

            // Dockable panes — must be registered in OnStartup and use a
            // permanent GUID per pane.
            _optionSetsBrowserPane = new OptionSetsBrowserPane();
            application.RegisterDockablePane(
                new DockablePaneId(OptionSetsBrowserPaneGuid),
                "Option Sets Browser",
                _optionSetsBrowserPane);

            _familyBrowserPane = new FamilyBrowserPane();
            application.RegisterDockablePane(
                new DockablePaneId(FamilyBrowserPaneGuid),
                "Content Browser",
                _familyBrowserPane);

            // Re-sync the Content Browser toggle highlight when the user
            // switches the dock's Families/Templates tab from inside the pane.
            _familyBrowserPane.ModeChanged += OnContentBrowserModeChanged;

            // Update the browser-toggle highlights whenever Revit shows or
            // hides a dockable frame. Fires once per visibility change with
            // the pane id + new shown/hidden state — free sync with the X
            // button and the Window menu, no polling required.
            application.DockableFrameVisibilityChanged += OnDockableFrameVisibilityChanged;

            // Base House button state is per-document (model storage), so
            // re-sync it whenever the active document changes. BaseHouseUi
            // skips the storage read when the document is unchanged.
            application.ViewActivated += (_, e) =>
            {
                try { UI.BaseHouseUi.OnViewActivated(e.Document); }
                catch { /* cosmetic — never throw into Revit's event */ }
            };

            // Container tracker: a moved / resized model-based OptBox writes
            // its container record (and carries its groups) in the same
            // transaction. Runs first in the DMU cycle (see its priority).
            try { Containers.ContainerMoveUpdater.Register(application); }
            catch (Exception ex)
            {
                Debug.WriteLine("Container move updater registration failed: " + ex.Message);
            }

            // Live "default workset per category" — an optional DMU updater
            // that moves newly created elements onto their mapped workset
            // (Settings → Project Standards → Category Worksets). Best-effort:
            // a registration failure just means no auto-assign this session.
            try { Worksets.WorksetAssignUpdater.Register(application); }
            catch (Exception ex)
            {
                Debug.WriteLine("Workset updater registration failed: " + ex.Message);
            }

            // Crown molding: rebuild/move a crown DirectShape when its
            // Crown.Material / Crown.Elevation parameter is edited.
            try { Casework.CrownMoldingUpdater.Register(application); }
            catch (Exception ex)
            {
                Debug.WriteLine("Crown molding updater registration failed: " + ex.Message);
            }

            // Flex duct skins: rebuild a skin DirectShape when its flex duct
            // changes, delete it when the duct goes.
            try { FlexSkin.FlexSkinUpdater.Register(application); }
            catch (Exception ex)
            {
                Debug.WriteLine("Flex skin updater registration failed: " + ex.Message);
            }

            // Wall trim: rebuild a base/crown trim piece when one of its
            // Trim.* parameters (elevation, material, extend/square ends) is edited.
            // The panes need UIApplication to query the active document, but
            // UIApplication only becomes available after Revit's UI is up.
            // The contextual-tab clone of Assign Option also lives here:
            // the underlying AdWindows.RibbonButton.CommandHandler isn't
            // populated until after OnStartup completes — cloning earlier
            // produces a button with a null/half-wired handler that renders
            // as grayed out.
            application.ControlledApplication.ApplicationInitialized += (sender, _) =>
            {
                // Show the CT | Revit splash now that Revit's own splash has closed
                // and the main window is up. Best-effort + non-modal so it can
                // never block or break startup.
                UI.SplashWindow.ShowSplash();

                try
                {
                    var revitApp = sender as Autodesk.Revit.ApplicationServices.Application;
                    if (revitApp == null) return;
                    var uiApp = new UIApplication(revitApp);
                    _optionSetsBrowserPane?.SetUiApp(uiApp);
                    _familyBrowserPane?.SetUiApp(uiApp);
                }
                catch
                {
                    // Best-effort wiring — the panes have a Refresh button as fallback.
                }

                try
                {
                    if (_assignOptionButton != null
                        && sender is Autodesk.Revit.ApplicationServices.Application ctxApp)
                    {
                        var uiApp = new UIApplication(ctxApp);

                        // Wrap AssignOptionCommand.RunWithUiApp in an
                        // ExternalEvent so the contextual button gets a
                        // real Revit API context on click. Sharing the
                        // source button's CommandHandler instead would
                        // leave the clone permanently grayed-out (see
                        // ContextualCommandBridge for why).
                        var handler = new ActionEventHandler(
                            AssignOptionCloneName,
                            app => AssignOptionCommand.RunWithUiApp(app));
                        var externalEvent = ExternalEvent.Create(handler);
                        var iCommand = new RaiseExternalEventCommand(externalEvent);

                        ContextualRibbonHelper.AddCloneToContextualTab(
                            sourceButton:       _assignOptionButton,
                            contextualTabTitle: "Modify | Model Groups",
                            panelTitle:         "CT | Revit",
                            cloneName:          AssignOptionCloneName,
                            overrideHandler:    iCommand,
                            // The clone lands on Revit's shared Modify tab, so
                            // it would otherwise show for every selection (and
                            // with no doc). Gate its panel on the selection:
                            // evaluate now for the first group-select, then keep
                            // it in sync via SelectionChanged below.
                            initiallyVisible:   () => IsModelGroupSelected(uiApp));

                        // Reveal / hide the clone's panel as the selection
                        // changes. Read-only selection query — safe inside the
                        // SelectionChanged event.
                        uiApp.SelectionChanged += (_, _) =>
                            ContextualRibbonHelper.SetClonePanelVisible(
                                AssignOptionCloneName, IsModelGroupSelected(uiApp));
                    }
                }
                catch
                {
                    // Best-effort — failure here just means no contextual button.
                }
            };


			// Error guard: an exception escaping one of our WPF handlers is caught
			// and explained instead of ending Revit. (The crash capture + bug
			// reports and the usage dashboard tracking were removed 2026-12-08.)
			ErrorGuard.Install();

			// No licence check: the sign-in and the per-panel licence gate were removed
			// 2026-12-08 (user: "anybody can use the tools without signing in"), so
			// every panel stays enabled.

			return Result.Succeeded;
        }
        catch (Exception ex)
        {
            TaskDialog.Show("CT | Revit Startup Error",
                $"Failed to initialise CT | Revit ribbon:\n\n{ex.Message}");
            return Result.Failed;
        }
    }

    public Result OnShutdown(UIControlledApplication application)
    {
        ErrorGuard.Shutdown();
        Containers.ContainerMoveUpdater.Unregister();
        Worksets.WorksetAssignUpdater.Unregister();
        Casework.CrownMoldingUpdater.Unregister();
        FlexSkin.FlexSkinUpdater.Unregister();
        return Result.Succeeded;
    }

    /// <summary>
    /// True when the current selection is one or more model groups (and
    /// nothing else) — the condition under which the Assign Option clone
    /// should be visible on the Modify tab. Read-only and exception-safe so
    /// it's cheap to call from the SelectionChanged event.
    /// </summary>
    private static bool IsModelGroupSelected(UIApplication uiApp)
    {
        try
        {
            var uiDoc = uiApp.ActiveUIDocument;
            if (uiDoc == null) return false;

            var doc = uiDoc.Document;
            var ids = uiDoc.Selection.GetElementIds();
            return ids.Count > 0 && ids.All(id => doc.GetElement(id) is Autodesk.Revit.DB.Group);
        }
        catch
        {
            return false;
        }
    }

    // -------------------------------------------------------------------------
    // Dockable-pane button highlight (RadioButtonGroup.Current)
    // -------------------------------------------------------------------------
    // Revit renders whichever child is RadioButtonGroup.Current with its
    // standard pressed-state highlight. We drive Current to mirror dock state:
    //   • Option Sets Browser — one toggle: highlighted when the pane shows.
    //   • Content Browser — two toggles (Content Browser / Family Templates):
    //     the highlighted one tracks BOTH "dock is open" AND which tab is
    //     active. Hidden off-sink = dock closed.

    private static void OnDockableFrameVisibilityChanged(
        object? sender, DockableFrameVisibilityChangedEventArgs e)
    {
        try
        {
            if (e.PaneId.Guid == OptionSetsBrowserPaneGuid)
            {
                DeferSetCurrent(_optionsBrowserGroup,
                    e.DockableFrameShown ? _optionsBrowserToggle : _optionsBrowserOffToggle);

                // Reload the container tree each time the pane is shown so it
                // reflects the current project — covers re-opening the pane
                // after Generate Containers ran or after switching documents.
                if (e.DockableFrameShown)
                {
                    var pane = _optionSetsBrowserPane;
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(
                        new Action(() => { try { pane?.LoadContainers(); } catch { } }),
                        System.Windows.Threading.DispatcherPriority.Background);
                }
            }
            else if (e.PaneId.Guid == FamilyBrowserPaneGuid)
            {
                DeferSetCurrent(_familyBrowserGroup,
                    e.DockableFrameShown ? CurrentContentBrowserToggle() : _familyBrowserOffToggle);
            }
        }
        catch
        {
            // Best-effort visual update — never throw out of an event handler
            // back into Revit's UI thread.
        }
    }

    /// <summary>
    /// The dock's active tab switched (from inside the pane). The dock is
    /// shown by definition when this fires, so just re-point Current at the
    /// toggle for the now-active tab.
    /// </summary>
    private static void OnContentBrowserModeChanged()
    {
        try { DeferSetCurrent(_familyBrowserGroup, CurrentContentBrowserToggle()); }
        catch { /* best-effort */ }
    }

    /// <summary>The Content Browser toggle for the pane's active tab.</summary>
    private static ToggleButton? CurrentContentBrowserToggle()
        => _familyBrowserPane?.IsTemplatesTabActive == true
            ? _familyTemplatesToggle
            : _familyBrowserToggle;

    /// <summary>
    /// Set <paramref name="group"/>.Current on the next dispatcher pass.
    /// When the user clicks a toggle, Revit's RadioButtonGroup click pipeline
    /// auto-sets Current = clickedToggle AFTER the IExternalCommand runs and
    /// AFTER the visibility event fires — a synchronous set here would be
    /// overwritten. Background-priority dispatch lets the auto-set land first,
    /// then we assert the correct final value. Harmless on the X-button path
    /// where no auto-set happens.
    /// </summary>
    private static void DeferSetCurrent(RadioButtonGroup? group, ToggleButton? target)
    {
        if (group is null || target is null) return;
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(
            new Action(() => { try { group.Current = target; } catch { } }),
            System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>
    /// Park the Content Browser RadioButtonGroup back on its hidden off-sink.
    /// Used by the Family Browser / Family Templates commands when they
    /// abort on the start screen (no active doc) — without this the clicked
    /// toggle would stay highlighted as if the dock were open.
    /// </summary>
    public static void ResetContentBrowserHighlight()
        => DeferSetCurrent(_familyBrowserGroup, _familyBrowserOffToggle);

	// -------------------------------------------------------------------------
	// Per-panel registration
	// -------------------------------------------------------------------------


	private static void AddAdminTools(RibbonPanel panel)
	{
		// (The Login / Logout split was removed 2026-12-08 with the sign-in.)

		// 1. Settings
		RibbonHelper.AddPushButton<SettingsCommand>(
			panel,
			name:     "CTR_Settings",
			text:     "Settings",
			iconBase: "Settings",
			toolTip:  "Open the CT | Revit Settings dialog.",
			longDescription:
				"Manage CT | Revit configuration: Container Tools, View Controls, "
			  + "and the local-override JSON file. Settings are stored in the "
			  + "active project and shared with all users.");

		// 2. Help — opens the CT | Revit ribbon help site in the default browser.
		RibbonHelper.AddPushButton<HelpCommand>(
			panel,
			name:     "CTR_Help",
			text:     "Help",
			iconBase: "Help",
			toolTip:  "Open the CT | Revit ribbon help site in your default browser.",
			longDescription:
				"Launches the online ribbon-help documentation. Requires an "
			  + "internet connection.");

		// (Report Bug + Bug Reports were removed 2026-12-08.)
	}



	private static void AddProjectTools(RibbonPanel panel)
    {
        // 1. Level Manager — manage levels, elevations, and per-level view ranges.
        RibbonHelper.AddPushButton<LevelManagerCommand>(
            panel,
            name:     "CTR_LevelManager",
            text:     "Level\nManager",
            iconBase: "LevelManager",
            toolTip:  "Manage project levels and their plan view ranges.",
            longDescription:
                "Add, rename, re-elevation, or delete levels. Edit each "
              + "level's view-range offsets (Top / Cut Plane / Bottom) and "
              + "optionally create a plan view for any new level. All edits "
              + "apply in a single transaction.");

        // 2. Three-button stack (small, vertical, Revit OOTB "Cope/Cut/Join"
        //    layout) for the lighter project-wide tools:
        //      • Text Updater    (font + color sweep across annotations)
        //      • Crop Visibility (toggle CropBoxVisible on Section views)
        //      • Copy Views      (clone viewports/schedules onto other sheets)
        //    The class names retain their original mapping (FontMatchCommand /
        //    ToggleCropBoxCommand / CopyViews2SheetCommand) — the rename is
        //    purely the user-facing button text + tooltip.
        RibbonHelper.AddStackedItems(
            panel,
            RibbonHelper.BuildPushButton<FontMatchCommand>(
                name:     "CTR_FontMatch",
                text:     "Text Updater",
                iconBase: "FontMatch",
                toolTip:  "Standardize annotation fonts and (optionally) colors across the project.",
                longDescription:
                    "Pick a target font; the tool sweeps Text, Dimension, Spot "
                  + "Dimension, and Label types in the current project and rewrites "
                  + "their font (and optionally TEXT_COLOR / LINE_COLOR). Optionally "
                  + "round-trips every loaded annotation family (Tags, Symbols, "
                  + "Generic Annotations) via EditFamily so the change propagates."),
            RibbonHelper.BuildPushButton<ToggleCropBoxCommand>(
                name:     "CTR_ToggleCropBox",
                text:     "Crop Visibility",
                iconBase: "ToggleCrop",
                toolTip:  "Toggle crop box visibility on all Section views.",
                longDescription:
                    "Flips CropBoxVisible across every Section view in the project. "
                  + "If all sections currently show their crop box, all are turned "
                  + "off; if any are hidden, all are turned on. Elevations and "
                  + "detail views are not affected."),
            RibbonHelper.BuildPushButton<CopyViews2SheetCommand>(
                name:     "CTR_CopyViews2Sheet",
                text:     "Copy Views",
                iconBase: "CopyViews",
                toolTip:  "Copy viewports and schedules from the active sheet onto other sheets.",
                longDescription:
                    "Pick target sheets, then pick viewports + schedules from the "
                  + "active sheet. Each picked item is cloned onto every target. "
                  + "If an item with the same source view (or schedule) is already "
                  + "on a target sheet, its location and type are updated rather "
                  + "than creating a duplicate. Views bound to a single sheet "
                  + "(plans, sections, 3D, …) are skipped with a warning."));

        // 3. Smart Filter — narrow a selection by category + parameter values.
        RibbonHelper.AddPushButton<SmartFilterCommand>(
            panel,
            name:     "CTR_SmartFilter",
            text:     "Smart\nFilter",
            iconBase: "SmartFilter",
            toolTip:  "Select elements by category and parameter values.",
            longDescription:
                "Check one or more categories from the active view (or start "
              + "from an existing selection), pick a type and/or instance "
              + "parameter and the value to match, then Filter to preview the "
              + "count and Apply to make the matches the active selection. "
              + "Re-run the tool on the applied selection to narrow by further "
              + "parameters.");

        // ---------------------------------------------------------------------
        // Slide-out panel — project-setup tools used once per project, not
        // daily (same treatment as Wall Type Mapper on the Options panel).
        // ---------------------------------------------------------------------
        panel.AddSlideOut();

        // 4. Create Worksets — autofill the office-standard worksets into the project.
        RibbonHelper.AddPushButton<CreateWorksetsCommand>(
            panel,
            name:     "CTR_CreateWorksets",
            text:     "Create\nWorksets",
            iconBase: "Worksets",
            toolTip:  "Create the office-standard worksets in this project.",
            longDescription:
                "Creates every workset from the standard list that doesn't "
              + "already exist in the project (defaults: Arch, E-Pwr, E-Ltg, "
              + "P-Gas, P-Supply, P-DWV, P-Fire, Mech). The list is edited in "
              + "Settings → Project Standards → Worksets and shared through "
              + "the family library. If the project isn't workshared yet, "
              + "you're offered to enable worksharing first. Existing "
              + "worksets are never renamed or removed, so re-running is "
              + "always safe.");

        // Settings and Help used to live here — they moved to the Admin panel
        // (see AddAdminTools) so all the non-modelling, app-level tools sit
        // together.
    }

    private static void AddOptionsTools(RibbonPanel panel)
    {
        // 1. Logic Graph — native WPF authoring tool for Options,
        //    SubOptions, Containers and Actions.
        RibbonHelper.AddPushButton<LogicGraphCommand>(
            panel,
            name:     "CTR_LogicGraph",
            text:     "Logic\nGraph",
            iconBase: "LogicGraph",
            toolTip:  "Open the visual Logic Graph editor.",
            longDescription:
                "Opens a node-based editor for defining option dependencies, "
              + "values, containers, and recorded actions. Saves directly to "
              + "the Revit model via Extensible Storage.");

        // 2. Schema split-button: Viewer is the visible primary, Purge is
        //    buried in the dropdown so it can't be triggered by accident.
        RibbonHelper.AddSplitButton(
            panel,
            name:    "CTR_Schema",
            text:    "Schema",
            primary: RibbonHelper.BuildPushButton<SchemaViewerCommand>(
                name:     "CTR_SchemaViewer",
                text:     "Schema\nViewer",
                iconBase: "SchemaViewer",
                toolTip:  "View and export CT | Revit data stored in the active project.",
                longDescription:
                    "Opens a tabbed read-only viewer over Options, SubOptions, "
                  + "Containers, Groups, Settings, Wall Mappings, and the raw "
                  + "JSON document. Includes Copy and Export."),
            others: new[]
            {
                RibbonHelper.BuildPushButton<PurgeSchemaCommand>(
                    name:     "CTR_PurgeSchema",
                    text:     "Purge\nSchema",
                    iconBase: "PurgeSchema",
                    toolTip:  "Selectively purge CT | Revit schema data from the active project.",
                    longDescription:
                        "Removes Options, SubOptions, Groups, Graph Layout, Containers, "
                      + "Container Settings, Actions, Settings, and/or OPT_ views from "
                      + "the current model. This action cannot be undone.")
            });

        // 3. Containers split-button: Generate is the primary; the re-draw
        //    helper (ContainerBoxes) sits in the dropdown.
        RibbonHelper.AddSplitButton(
            panel,
            name:    "CTR_Containers",
            text:    "Containers",
            primary: RibbonHelper.BuildPushButton<GenerateContainersCommand>(
                name:     "CTR_GenerateContainers",
                text:     "Generate\nContainers",
                iconBase: "GenerateContainers",
                toolTip:  "Generate spatial containers from CT | Revit data.",
                longDescription:
                    "Reads the Options/SubOptions defined in the project and "
                  + "creates a per-option floor-plan view (OPT_*) and a "
                  + "master overview (_OptionSets). Container coordinates "
                  + "are saved back to the CT | Revit schema so all downstream "
                  + "tools see the same layout."),
            others: new[]
            {
                RibbonHelper.BuildPushButton<ContainerBoxesCommand>(
                    name:     "CTR_ContainerBoxes",
                    text:     "Container\nBoxes",
                    iconBase: "ContainerBoxes",
                    toolTip:  "Re-draw container boundaries in the active plan view.",
                    longDescription:
                        "Places OptBox family instances (or detail-line "
                      + "fallback boundaries) at every stored container "
                      + "location in the active plan view. Useful for "
                      + "recreating the _OptionSets master view or "
                      + "visualising container extents in any working "
                      + "plan view."),
                RibbonHelper.BuildPushButton<SyncContainersCommand>(
                    name:     "CTR_SyncContainers",
                    text:     "Sync\nContainers",
                    iconBase: "SyncContainers",
                    toolTip:  "Update container records from moved OptBox elements.",
                    longDescription:
                        "Compares every OptBox element with its stored container "
                      + "and, where a box was moved or resized, updates the "
                      + "record, carries the groups that were inside it, and "
                      + "re-crops the OPT_ views. Normally automatic (the box "
                      + "tracker updater); run this after editing the model "
                      + "without CT | Revit loaded, or when Generate Containers "
                      + "reports moved boxes.")
            });

        // 4. Option Sets Browser — dockable pane listing every container by
        //    category, with right-click actions for navigate / update / add /
        //    move-to-core. A single-toggle RadioButtonGroup so the button can
        //    render Revit's standard pressed-state highlight while the pane is
        //    visible — driven by DockableFrameVisibilityChanged.
        var optionsBrowserData = RibbonHelper.BuildToggleButtonData<OptionSetsBrowserCommand>(
            name:     "CTR_OptionsBrowser",
            text:     "Option\nBrowser",
            iconBase: "OptionsBrowser",
            toolTip:  "Toggle the Option Sets Browser dockable pane.",
            longDescription:
                "A dockable pane listing every option container grouped by "
              + "category, with right-click actions to navigate to the "
              + "container's view, update or add its group, or move groups "
              + "back to Core.");
        var (optionsGroup, optionsToggles, optionsOff) =
            RibbonHelper.AddRadioToggleGroup(panel, "CTR_OptionsBrowserGroup", optionsBrowserData);
        _optionsBrowserGroup    = optionsGroup;
        _optionsBrowserToggle   = optionsToggles[0];
        _optionsBrowserOffToggle = optionsOff;
        // Park selection on the hidden off-sink so the visible button starts
        // unhighlighted. Setting Current to the visible toggle later will
        // highlight it; switching back to the off-sink unhighlights again.
        try { _optionsBrowserGroup.Current = _optionsBrowserOffToggle; } catch { }

        // 5. Container Tools split-button: Move (single group → chosen
        //    container) is the visible primary; Copy-to-All is buried in the
        //    dropdown.
        var containerToolsSplit = RibbonHelper.AddSplitButton(
            panel,
            name:    "CTR_ContainerTools",
            text:    "Container Tools",
            primary: RibbonHelper.BuildPushButton<AssignOptionCommand>(
                name:     "CTR_AssignOption",
                text:     "Assign\nOption",
                iconBase: "AssignOption",
                toolTip:  "Move a selected group to a chosen option container.",
                longDescription:
                    "Pick a destination Option:Value from a categorised "
                  + "picker and move the selected group there. Position is "
                  + "preserved relative to the source container's bottom-"
                  + "left corner. Optionally keeps a copy in the source "
                  + "location."),
            others: new[]
            {
                RibbonHelper.BuildPushButton<AssignAllCommand>(
                    name:     "CTR_AssignAll",
                    text:     "Assign\nAll",
                    iconBase: "AssignAll",
                    toolTip:  "Copy a selected group to every option container.",
                    longDescription:
                        "Copies the selected model group to every other "
                      + "option container, preserving its position relative "
                      + "to the source container's bottom-left corner.")
            });

        // 5b. Mirror Assign Option onto Revit's "Modify | Model Groups"
        //     contextual tab — actual wiring is deferred to
        //     ApplicationInitialized (see OnStartup), because the source
        //     PushButton's underlying AdWindows.RibbonButton.CommandHandler
        //     isn't populated until after OnStartup completes. We just stash
        //     the source PushButton here for the deferred wire-up to use.
        _assignOptionButton = containerToolsSplit.GetItems()
            .OfType<PushButton>()
            .FirstOrDefault(b => b.Name == "CTR_AssignOption");

        // 6. Option Solver — pick option values, validate dependencies, and
        //    resolve the model by moving selected option groups to Core and
        //    deleting groups in unselected option containers.
        RibbonHelper.AddPushButton<OptionSolverCommand>(
            panel,
            name:     "CTR_OptionSolver",
            text:     "Option\nSolver",
            iconBase: "OptionSolver",
            toolTip:  "Solve option values and resolve the model.",
            longDescription:
                "Pick a value for each option, validate that all required options "
              + "have selections, and run Solve to commit. Selected option groups "
              + "are moved into Core; unselected option containers are deleted. "
              + "Use Preview first to inspect the result before committing.");

        // ---------------------------------------------------------------------
        // Slide-out panel — Solver-prep tools that the user opens occasionally
        // (configuration), not on every Solve. Anything below this line lives
        // behind the panel's slide-out arrow.
        // ---------------------------------------------------------------------
        panel.AddSlideOut();

        // 7. Wall Type Mapper — edits the WallTypeMappingsData rules the
        //    Solver's WallTypeMapper stage applies. Project-scoped (saves to
        //    Extensible Storage), so it's specific to the active project's
        //    options rather than a global setting.
        RibbonHelper.AddPushButton<WallTypeMapperCommand>(
            panel,
            name:     "CTR_WallTypeMapper",
            text:     "Wall Type\nMapper",
            iconBase: "WallMapper",
            toolTip:  "Configure the placeholder-wall retyping rules used by the Option Solver.",
            longDescription:
                "Edit the WallTypeMappings rules: per (OptionValue, MaterialID) "
              + "tuple, choose the wall type a placeholder wall should be "
              + "switched to during Solve. Rules with a blank Material ID act "
              + "as the per-OptionValue default for any unmatched wall.");
    }

    private static void AddContentTools(RibbonPanel panel)
    {
        // 1 + 2. Content Browser + Family Templates — two toggles in ONE
        //    RadioButtonGroup. They behave as tab selectors for the Content
        //    Browser dock: the highlighted one shows both that the dock is
        //    open AND which tab (Families vs Templates) is active. Clicking
        //    the inactive button switches tabs; clicking the active one
        //    closes the dock. Current is driven tab-aware by
        //    OnDockableFrameVisibilityChanged + the pane's ModeChanged event.
        var contentBrowserData = RibbonHelper.BuildToggleButtonData<FamilyBrowserCommand>(
            name:     "CTR_FamilyBrowser",
            text:     "Content\nBrowser",
            iconBase: "FamilyBrowser",
            toolTip:  "Show the Content Browser dock (Families tab).",
            longDescription:
                "A dockable browser over a configured family library. Pick a "
              + "family from the tree, then double-click or click 'Insert "
              + "Selected' to load and place it. Right-click for more actions "
              + "(Load Only, Open in Explorer, Update Thumbnail).");
        var familyTemplatesData = RibbonHelper.BuildToggleButtonData<FamilyTemplatesCommand>(
            name:     "CTR_FamilyTemplates",
            text:     "Family\nTemplates",
            iconBase: "Templates",
            toolTip:  "Show the Content Browser dock (Templates tab).",
            longDescription:
                "Browse the family/project templates under "
              + "<library>\\_FamilyTemplates. Double-click a template (or use "
              + "Open Template) to create a new family or project from it; "
              + "per-template instructions render in the dock's bottom panel.");
        // Family Templates stays enabled with no active doc — the command
        // shows a floating FamilyTemplatesWindow in that state (Revit's
        // dockable panes can't render until a document has been opened).
        // Content Browser stays at Revit's default availability so it greys
        // out naturally when there's no doc — its dock genuinely can't open
        // and there's nothing meaningful for it to do on the start screen.
        familyTemplatesData.AvailabilityClassName = typeof(AlwaysAvailable).FullName;

        var (contentGroup, contentToggles, contentOff) = RibbonHelper.AddRadioToggleGroup(
            panel, "CTR_FamilyBrowserGroup", contentBrowserData, familyTemplatesData);
        _familyBrowserGroup     = contentGroup;
        _familyBrowserToggle    = contentToggles[0];   // Content Browser → Families tab
        _familyTemplatesToggle  = contentToggles[1];   // Family Templates → Templates tab
        _familyBrowserOffToggle = contentOff;
        // Start unhighlighted — see OptionsBrowserGroup above.
        try { _familyBrowserGroup.Current = _familyBrowserOffToggle; } catch { }

        // 3. ACA Import split-button: the importer (Cad2Revit) is the visible
        //    primary; the Map Editor that maintains its JSON map files sits
        //    in the dropdown so it's one click away when an import surfaces a
        //    bad mapping.
        RibbonHelper.AddSplitButton(
            panel,
            name:    "CTR_AcaImport",
            text:    "ACA Import",
            primary: RibbonHelper.BuildPushButton<Cad2RevitCommand>(
                name:     "CTR_Cad2Revit",
                text:     "ACA\nImport",
                iconBase: "Dwg2Rvt",
                toolTip:  "Import an ACA DWG as native Revit walls / openings / fixtures.",
                longDescription:
                    "Convert one ACA DWG (single floor) to native Revit walls, "
                  + "doors, windows, and fixtures. Pick the DWG, target level, "
                  + "and which categories to import. Wall types are copied from "
                  + "WallTypes.rvt (in <library>\\_RevitStandards\\); door/window/fixture families are loaded "
                  + "from the configured Content Browser library using the JSON "
                  + "maps maintained in Map Editor. Unmapped styles are auto-"
                  + "added as placeholders so they can be edited and re-imported."),
            others: new[]
            {
                RibbonHelper.BuildPushButton<MapEditorCommand>(
                    name:     "CTR_MapEditor",
                    text:     "Map\nEditor",
                    iconBase: "MapEditor",
                    toolTip:  "Edit CAD2Revit family-mapping JSON files.",
                    longDescription:
                        "Visual editor for the JSON map files the ACA Import "
                      + "pipeline uses to convert ACA doors, windows, fixtures, "
                      + "and wall styles into Revit families and types. Browses "
                      + "the same library configured in Content Browser and "
                      + "lists wall types from WallTypes.rvt on demand.")
            });

        // 3b. CabSpec: the casework family generator (2026-10-16) — a wizard that
        //    configures a hand-built master (Base_Cab_Std for every base drawer
        //    layout) and writes one family with a type per width. Library
        //    content, so it sits with the library tools. Enabled with no
        //    document open: a loadable family needs no project.
        var cabSpecData = RibbonHelper.BuildPushButton<CabSpecCommand>(
            name:     "CTR_CabSpec",
            text:     "Cab\nSpec",
            iconBase: "CabSpec",
            toolTip:  "Generate casework families: pick a cabinet type, style and sizes, get one family with a type per size.",
            longDescription:
                "A step-by-step wizard (Type → Style → Size → Overrides → Review → Generate) that "
              + "configures a master casework family — every base drawer layout comes from "
              + "Base_Cab_Std — and writes ONE family with a type per chosen width. Save it as a "
              + "loadable family (with a type catalog) or load it straight into an open project. "
              + "Review checks every value against the master's real parameters first. Masters and "
              + "the type/style catalog (CabSpec.json) live in the masters folder.");
        cabSpecData.AvailabilityClassName = typeof(AlwaysAvailable).FullName;
        panel.AddItem(cabSpecData);

        // Visual gap between the import/library tools and the project-content
        // tools (Pipe Systems, Frame Walls). Revit renders this as a thin
        // vertical line between the buttons.
        panel.AddSeparator();

        // 4. Pipe tools split-button: Pipe Systems (copy curated systems /
        //    types / fittings from the shared standards .rvt) is the visible
        //    primary; Calc Runs (stamp Run.Id + Run.Length onto flagged pipes /
        //    fittings) sits in the dropdown below it. Both are one-shot push
        //    buttons whose results render in a TaskDialog.
        RibbonHelper.AddSplitButton(
            panel,
            name:    "CTR_PipeTools",
            text:    "Pipe Systems",
            primary: RibbonHelper.BuildPushButton<PipeSystemsCommand>(
                name:     "CTR_PipeSystems",
                text:     "Pipe\nSystems",
                iconBase: "PipeSystem",
                toolTip:  "Copy pipe systems, types, and fittings from the standards library into this project.",
                longDescription:
                    "Opens PipeSystems.rvt (under <library>\\_RevitStandards\\) as a "
                  + "background document and copies its pipe systems (MEPSystemType), "
                  + "pipe types (PipeType), and pipe fitting families (OST_PipeFitting) "
                  + "into the active project. Items that already exist by name are "
                  + "overwritten with the library version — instances are re-typed "
                  + "to the new version automatically."),
            others: new[]
            {
                RibbonHelper.BuildPushButton<PipeRunCalcCommand>(
                    name:     "CTR_PipeRunCalc",
                    text:     "Calc\nRuns",
                    iconBase: "PipeCalc",
                    toolTip:  "Calculate the total developed length of each flagged pipe run.",
                    longDescription:
                        "Flag the pipes and fittings that make up each run with the "
                      + "'incl.PipeRun' (Yes/No) shared parameter, then run this tool. "
                      + "It builds a connectivity graph over the flagged elements, "
                      + "identifies each continuous run (open chains and closed loops), "
                      + "and writes a 1-based 'Run.Id' plus the total developed length "
                      + "'Run.Length' (feet — pipe center-to-center lengths plus fitting "
                      + "bend lengths) onto every element in the run. The three shared "
                      + "parameters must already be bound to the Pipes and Pipe Fittings "
                      + "categories; the tool reports any that are missing and makes no "
                      + "changes.")
            });

        // 5. Wiring tools split-button: 3D Wiring (draw every circuit's wires
        //    as conduit runs from how Revit's wires connect the devices) is the
        //    visible primary; Draw from Lines (a run along detail lines the user
        //    sketched) and Circuit Report (the read-only JSON dump of the same
        //    data, and the check that the circuiting is complete enough to
        //    route) sit in the dropdown.
        RibbonHelper.AddSplitButton(
            panel,
            name:    "CTR_WiringTools",
            text:    "3D Wiring",
            primary: RibbonHelper.BuildPushButton<Wiring3DCommand>(
                name:     "CTR_Wiring3D",
                text:     "3D\nWiring",
                iconBase: "Wiring3D",
                toolTip:  "Draw each circuit's wires as 3D cables, routed the way a house is wired.",
                longDescription:
                    "Reads how Revit's wires connect each circuit's devices and which device carries "
                  + "the homerun arrow, then draws every wire as a run of real conduit (the type and size "
                  + "you pick, bends at every corner): inside the wall between devices in the same or a "
                  + "joined wall, otherwise up the wall into the ceiling space (or down into the floor "
                  + "joists on upper floors), across and back down; homeruns are bundled per quadrant and "
                  + "run to the top of the panel. Jogs too short to bend are straightened and runs that "
                  + "cross sit at different heights. Box heights come from each device's Device.Elevation. "
                  + "Every piece carries Wire.Circuit, Wire.Panel, Wire.Run, Wire.From and Wire.To for "
                  + "schedules. Edit the runs afterwards with Revit's own conduit tools; re-running "
                  + "replaces the ticked circuits' runs except those marked Wire.Edited."),
            others: new[]
            {
                RibbonHelper.BuildPushButton<DrawWiringCommand>(
                    name:     "CTR_DrawWiring",
                    text:     "Draw from\nLines",
                    iconBase: "WireDraw",
                    toolTip:  "Draw a wiring run as conduit along detail lines you sketched in plan.",
                    longDescription:
                        "Sketch detail lines in plan from a device to the panel (or between two devices on one "
                      + "circuit), select them and click Draw from Lines. Each chain of lines becomes a conduit run "
                      + "at the 3D Wiring height above the ceiling (or in the floor below), dropping into the "
                      + "device's box and the top of the panel. It replaces the run between the same two ends, "
                      + "uses the conduit last chosen in 3D Wiring, is kept when 3D Wiring runs again "
                      + "(Wire.Edited = Yes), and the lines are deleted once drawn."),
                RibbonHelper.BuildPushButton<CircuitReportCommand>(
                    name:     "CTR_CircuitReport",
                    text:     "Circuit\nReport",
                    iconBase: "CircuitReport",
                    toolTip:  "Write every circuit's panel, devices, wire connections and homerun device to a JSON report.",
                    longDescription:
                        "Read-only. For each electrical circuit the report records the panel, every "
                      + "device, how Revit's wires connect the devices, and which device carries the "
                      + "homerun arrow back to the panel — plus each device's wall, room, level and "
                      + "height, and the walls, rooms, ceilings and floors of the model. The results "
                      + "dialog lists circuits that aren't ready to route: no panel, no wires, no "
                      + "homerun arrow, or devices the wires never reach. Nothing in the model changes.")
            });

        // 6. Flex Duct Skin: a pleated DirectShape skin around each flex duct
        //    (what a Fabrication flex duct looks like, without Fabrication) with
        //    a flat plate inside it for plan views; FlexSkinUpdater keeps the
        //    skins in step with their ducts. Beside 3D Wiring by user request;
        //    FlexDuct_* icons are a generated placeholder until the user's own
        //    arrive.
        RibbonHelper.AddPushButton<FlexDuctSkinCommand>(
            panel,
            name:     "CTR_FlexDuctSkin",
            text:     "Flex Duct\nSkin",
            iconBase: "FlexDuct",
            toolTip:  "Wrap flex ducts in a pleated skin — corrugated in 3D, a clean pleated outline in plan.",
            longDescription:
                "Builds a pleated skin (a DirectShape) around each flex duct, following its centreline "
              + "and diameter the way a Fabrication flex duct looks — the Revit flex duct stays the design "
              + "element and sits inside the skin. A flat plate inside the skin draws the pleated outline "
              + "in plan with a clean centre that hides what is under the duct: hide Flex Ducts and the "
              + "pleats subcategory in plan view templates. Skins are pinned, follow their duct when it is "
              + "moved, resized or deleted, and go away with Remove All Skins.");

        // (Swap Family used to be #6 here — it moved to the Edit panel, where
        // the model-editing tools live. See AddEditTools.)
    }

    private static void AddEditTools(RibbonPanel panel)
    {
        // 1. Facade tools split-button: Facade Join (join exterior finish/
        //    veneer walls to the structural walls they sit against so hosted
        //    openings cut through both) is the visible primary; Bake Openings
        //    (freeze those join-cut holes as real hosted Wall Openings before
        //    the wall gets grouped) sits in the dropdown below it. Later
        //    facade-cleanup stages join the same dropdown.
        RibbonHelper.AddSplitButton(
            panel,
            name:    "CTR_FacadeTools",
            text:    "Facade Join",
            primary: RibbonHelper.BuildPushButton<FacadeJoinCommand>(
                name:     "CTR_FacadeJoin",
                text:     "Facade\nJoin",
                iconBase: "FacadeJoin",
                toolTip:  "Join exterior finish walls to their backing walls so openings cut through both.",
                longDescription:
                    "Finds each finish/veneer wall sitting face-to-face against a "
                  + "structural wall and joins the pair, so doors and windows in "
                  + "the host wall cut matching openings in the finish wall — and "
                  + "keep them in sync when openings move or are added later. "
                  + "Select walls first to scope the run (any wall function); with "
                  + "nothing selected the whole model is scanned and only pairs "
                  + "involving an Exterior-function wall type are joined. "
                  + "Already-joined pairs are skipped, so re-running is safe."),
            others: new[]
            {
                RibbonHelper.BuildPushButton<BakeOpeningsCommand>(
                    name:     "CTR_BakeOpenings",
                    text:     "Bake\nOpenings",
                    iconBase: "BakeOpenings",
                    toolTip:  "Turn the holes a join cuts through a wall into real wall openings that travel with the wall.",
                    longDescription:
                        "Doors and windows in a joined wall cut through the finish wall "
                      + "only while the join exists — group the finish wall without its "
                      + "partner, or move that group into an option container, and the "
                      + "holes vanish. This tool measures each hole the join currently "
                      + "cuts through the selected walls and creates a matching "
                      + "rectangular Wall Opening (the same element as Architecture > "
                      + "Opening > Wall), hosted by the wall, so the holes stay with the "
                      + "wall wherever it goes. Run it before grouping. With nothing "
                      + "selected every joined wall in the model is measured and you "
                      + "confirm the count first. Holes that already have a matching "
                      + "opening are skipped, so re-running is safe — do so after moving "
                      + "or adding doors and windows, since baked openings don't follow "
                      + "later edits. Arched heads become their bounding rectangle.")
            });

        // 2. Trim tools split-button (2026-09-15; rebuilt 2026-09-27; merged
        //    2026-10-08, renamed 2026-10-09): Manual Trim — Crown Molding's
        //    modeless sketch-and-finish window carrying the old Manual Trim's
        //    base / crown modes, placement preview, pick-walls and draw-lines
        //    inputs, every piece an instance of the office Trim_BaseCrown
        //    family (Trim/TrimFamily.cs, Trim/MoldingPlanner.cs) — is the
        //    visible primary; the dropdown holds Wall Sweep (native wall
        //    sweeps on the selected walls, 2026-10-15), Auto Trim (rooms; was
        //    "Add Trim" until 2026-10-09) and Edge Trim (launches Revit's
        //    native Wall Sweep tool). Crown Molding (DirectShape crown) and the old
        //    Manual Trim command were REMOVED 2026-10-08; the DirectShape
        //    trim tools went 2026-09-27 (git history has them).
        RibbonHelper.AddSplitButton(
            panel,
            name:    "CTR_TrimTools",
            text:    "Manual Trim",
            primary: RibbonHelper.BuildPushButton<ManualTrimCommand>(
                name:     "CTR_ManualTrim",
                text:     "Manual\nTrim",
                iconBase: "ManualTrim",
                toolTip:  "Base or crown molding from a loaded profile: sketch its path, pick walls or pick casework edges.",
                longDescription:
                    "Choose Base or Crown, a profile family loaded in the project (or "
                  + "load one with the … button), its placement and the elevation "
                  + "above the level, then give it a path: Sketch Lines starts Revit's "
                  + "Model Line tool (draw with the standard Draw panel, then click "
                  + "Finish Sketch), Pick Walls takes a wall and the side the molding "
                  + "goes on, Pick Edges takes casework edges. Generate turns every "
                  + "connected run into one Slab Edge (a Revit hosted sweep) on model "
                  + "lines, so Revit miters its corners; move or stretch a host line to "
                  + "move the trim, Add/Remove Segments to extend it, swap the type to "
                  + "change the profile. The sketch lines are replaced by the host "
                  + "lines; the window stays open for the next run."),
            others: new[]
            {
                // Wall Sweep (2026-10-15): a native Revit wall sweep on each
                // selected wall — no host lines, edited with Revit's own
                // wall sweep tools (Trim/WallSweepPlacer.cs).
                RibbonHelper.BuildPushButton<WallSweepCommand>(
                    name:     "CTR_WallSweep",
                    text:     "Wall\nSweep",
                    iconBase: "WallSweep",
                    toolTip:  "Put a Revit wall sweep (base or crown trim) on each selected wall.",
                    longDescription:
                        "Select walls (or pick them when asked), then choose base or crown, "
                      + "the wall sweep type — the project's or one from the office library — "
                      + "the height above the wall's base or below its top, and the side: "
                      + "the sides that face a room, interior, exterior or both. Each wall "
                      + "gets a real Revit wall sweep: it moves with the wall, doors and "
                      + "windows cut it when its type says so, and Revit's own tools edit "
                      + "it (Add/Remove Walls, Modify Returns, end grips, Properties). "
                      + "Works in plan views too; walls that already carry the sweep are skipped."),
                RibbonHelper.BuildPushButton<AutoTrimCommand>(
                    name:     "CTR_AutoTrim",
                    text:     "Auto\nTrim",
                    iconBase: "AutoTrim",
                    toolTip:  "Base or crown trim along every wall of the selected rooms, corners cut, doors skipped.",
                    longDescription:
                        "Select rooms (or pick them when asked), then choose the profile, "
                      + "placement and elevation. Each room's walls get trim along the "
                      + "finish face, doors and openings cut out; every connected run is "
                      + "one Slab Edge (a Revit hosted sweep) on model lines, so Revit "
                      + "miters its corners and its own tools edit it afterwards. "
                      + "For a single wall, a closet with no room or a path drawn by hand, use Manual Trim."),
                RibbonHelper.BuildPushButton<EdgeTrimCommand>(
                    name:     "CTR_EdgeTrim",
                    text:     "Edge\nTrim",
                    iconBase: "EdgeTrim",
                    toolTip:  "Place profile trim (wall sweeps) on walls with Revit's Wall Sweep tool.",
                    longDescription:
                        "Starts Revit's Wall Sweep tool: pick the trim profile from "
                      + "the type selector in the Properties palette, choose "
                      + "Horizontal or Vertical on the ribbon, then click walls to "
                      + "place the sweep. Wall sweeps move with their wall, follow "
                      + "curved walls, and can be cut around doors and windows. "
                      + "Requires a 3D, elevation, or section view."),
            });

        // 3. Swap Family — replace one whole family with another, in place.
        //    The pick list is scoped to the active view; the swap itself is
        //    model-wide and covers every type inside the family.
        RibbonHelper.AddPushButton<FamilySwapCommand>(
            panel,
            name:     "CTR_FamilySwap",
            text:     "Swap\nFamily",
            iconBase: "SwapFamily",
            toolTip:  "Replace one family with another everywhere in the model, preserving location.",
            longDescription:
                "Pick a family placed in the active view (or click an instance with "
              + "the Pick button), then the loaded family to replace it with — or load "
              + "a new one from disk. Every type in the family, and every instance of "
              + "those types in the model, is swapped, preserving location, rotation, "
              + "host and flip state. Types are matched by name; if any have no "
              + "counterpart you're asked whether to fall back to the target family's "
              + "first type or cancel. Same-category swaps re-type in place and keep "
              + "their tags, dimensions and schedule references; cross-category swaps "
              + "delete and recreate each instance, which drops those references.");
    }

    private static void AddManageTools(RibbonPanel panel)
    {
        // 1. Parameter Copy — Family Editor only. Copies chosen parameters (and
        //    their formulas) from a nested family up into the family being
        //    edited and links the nested instances' same-named parameters to
        //    the new parent parameters, so the parent drives them. Family-
        //    management tools that follow go on this panel too.
        RibbonHelper.AddPushButton<ParameterCopyCommand>(
            panel,
            name:     "CTR_ParameterCopy",
            text:     "Parameter\nCopy",
            iconBase: "ParameterCopy",
            toolTip:  "Copy parameters and formulas from a nested family into this family, and link them.",
            longDescription:
                "Family Editor only. Pick a nested family (from the list or by clicking "
              + "an instance), choose the parameters to bring up, and Apply creates them "
              + "in this family with their values and formulas — any parameter a formula "
              + "needs comes along. With Map Parameters on, each nested instance's "
              + "same-named parameter is linked to the new parent parameter. A nested "
              + "parameter driven by a formula cannot be linked: Priority Map moves that "
              + "formula up to the parent so the link can be made; Priority Formula "
              + "leaves the nested formula alone and skips the link.");

        // 2. Family Check — checks the open family (or every family in a folder)
        //    against the office family standard captured from a golden family:
        //    family settings, parameters (data type / group / instance / shared
        //    GUID / formula), named reference planes, labelled dimensions, nested
        //    family links, materials and subcategories, identity fields, and flex
        //    tests that prove the driving parameters move the geometry.
        RibbonHelper.AddPushButton<FamilyCheckCommand>(
            panel,
            name:     "CTR_FamilyCheck",
            text:     "Family\nCheck",
            iconBase: "FamilyChecker",
            toolTip:  "Check a family against the office family standard, fix its parameters, or capture a standard from a golden family.",
            longDescription:
                "Checks the family open in the Family Editor (or every .rfa in a folder) "
              + "against a standard from <library>\\_RevitStandards\\FamilyStandards.json: "
              + "family settings, the parameters it must carry (data type, group, "
              + "instance or type, shared GUID, formula), the named reference planes and "
              + "their Is Reference / Defines Origin settings, which parameter labels a "
              + "dimension between which planes, the nested families and how their "
              + "parameters are linked, materials by parameter, subcategories, identity "
              + "fields, and flex tests that set each driving parameter and measure the "
              + "geometry (rolled back). Fix parameters applies the automated parameter "
              + "repairs; Capture writes a new standard from a golden family.");
    }

    private static void AddLayoutTools(RibbonPanel panel)
    {
        // 1. Auto Dimensions — automatically adds dimension strings to the
        //    active plan view. Pick categories + elements in a dialog, choose
        //    the dimension type / style / alignment / direction, and the engine
        //    places the strings in a single transaction.
        RibbonHelper.AddPushButton<AutoDimensionsCommand>(
            panel,
            name:     "CTR_AutoDimensions",
            text:     "Auto\nDimensions",
            iconBase: "AutoDims",
            toolTip:  "Automatically dimension selected elements in the active plan view.",
            longDescription:
                "Opens a dialog to pick element categories (walls, grids, columns, "
              + "doors, windows, casework, light fixtures) and the specific model "
              + "elements to dimension, then choose how the strings are built: "
              + "Dimension Type, Style (Multi Combo / Multi Category / Single), "
              + "Alignment (Outside / Aligned / Offset), and Direction "
              + "(Perpendicular / North-South / East-West, with Include All). "
              + "Strings are placed in the active plan view in one transaction; "
              + "Erase All removes the dimensions the tool created.");

        // 2. Keynotes stack — the CT-R keynote system (bypasses Revit
        //    keynotes: keys live in the Key.Tag shared parameter on the
        //    element, displayed by a multi-category tag, scheduled per sheet
        //    via Note Block schedules). Palette / editor / schedule sweep as
        //    three small stacked buttons (was a split button until
        //    2026-08-31, per user request).
        RibbonHelper.AddStackedItems(
            panel,
            RibbonHelper.BuildPushButton<KeynotePaletteCommand>(
                name:     "CTR_Keynotes",
                text:     "Keynotes",
                iconBase: "Tag",
                toolTip:  "Place office keynotes from a palette: pick a keynote, click elements, ESC, pick the next.",
                longDescription:
                    "Opens the keynote palette listing the office keynote database. "
                  + "Double-click a keynote and click elements in the view to tag "
                  + "them; ESC ends the run. Clicking an element (or its keynote tag) "
                  + "that already has a keynote adds the new one to the SAME tag, kept "
                  + "in numerical order — comma-separated or stacked per Settings → "
                  + "Keynotes. Remove mode takes a keynote off instead. Keys are "
                  + "stored in the element's Key.Tag parameter and shown by the "
                  + "office keynote tag family (a Multi-Category Tag)."),
            RibbonHelper.BuildPushButton<KeynoteEditorCommand>(
                name:     "CTR_KeynoteEditor",
                text:     "Keynote Editor",
                iconBase: "KeynoteEdit",
                toolTip:  "Edit the office keynote database (categories, keys, descriptions).",
                longDescription:
                    "Database-style editor for the shared Keynotes.json: categories "
                  + "nested by key prefix on the left, an editable grid of keys, "
                  + "descriptions, notes and retired flags on the right. Imports and "
                  + "exports Revit's tab-delimited keynote table format."),
            RibbonHelper.BuildPushButton<UpdateKeynoteSchedulesCommand>(
                name:     "CTR_KeynoteSchedules",
                text:     "Keynote Schedules",
                iconBase: "KeySchedule",
                toolTip:  "Rebuild the per-sheet keynote schedules from the keynote tags in the model.",
                longDescription:
                    "Collects the keynote tags visible in each sheet's views and "
                  + "maintains one keynote schedule per sheet (key + description, "
                  + "sorted numerically), placing new schedules on their sheets and "
                  + "removing ones whose sheet no longer carries keynotes. Re-run "
                  + "after tagging; existing schedules keep their position."));

        // 3. Base House SPLIT — Base House is the face, Option 3D Views sits in
        //    the dropdown (split since 2026-09-14; Base House was a
        //    RadioButtonGroup toggle from 2026-08-31 until then; Solve All shared
        //    the dropdown until its removal on 2026-09-21). A SplitButton only
        //    holds push buttons, so BaseHouseUi paints the on-state as an "(ON)"
        //    text suffix + green status dot after each command and on document
        //    switches. The face is pinned to Base House
        //    (IsSynchronizedWithCurrentItem off) so it never repaints as the
        //    dropdown item after that was used.
        var bhSplit = RibbonHelper.AddSplitButton(
            panel,
            name: "CTR_BaseHouseTools",
            text: "Base\nHouse",
            primary: RibbonHelper.BuildPushButton<BaseHouseToggleCommand>(
                name:     "CTR_BaseHouse",
                text:     "Base\nHouse",
                iconBase: "BldgBase",
                toolTip:  "Temporarily move all base option groups into the Core (halftoned) for documentation. Click again to return them.",
                longDescription:
                    "Toggles Base House mode for the active model: ON moves every "
                  + "group in a base-flagged option container (values marked 'Is "
                  + "Base Option' in Assign Option or the Logic Graph editor) into "
                  + "the Core and halftones it, so plans and packages document the "
                  + "base configuration; OFF returns them to their containers "
                  + "exactly. Move-only and fully reversible — no wall type mapping "
                  + "or recorded actions run. Solve and Solve Preview turn the mode "
                  + "off automatically before solving so base options never "
                  + "conflict with the chosen options. The state is saved in the "
                  + "model and travels with it."),
            others: new[]
            {
                // Option 3D Views (2026-09-21): DX_ views built where the
                // groups already sit — no move, no toggle, no state.
                RibbonHelper.BuildPushButton<OptionViewsCommand>(
                    name:     "CTR_OptionViews",
                    text:     "Option 3D Views",
                    iconBase: "OptionViews",
                    toolTip:  "Create one DX_ 3D view per option value IN PLACE — each shows only that value's groups at its container location — plus DX_Core. Nothing is moved.",
                    longDescription:
                        "Creates the office's DX_ 3D views from the groups sitting in "
                      + "their containers: 'DX_<option> - <value>' per "
                      + "option value whose container holds groups (only those groups "
                      + "visible — the Core and every other value are hidden with Revit's "
                      + "permanent per-view hide) and 'DX_Core' (every option group hidden), "
                      + "all filed under View.Group = OPT-3D when the project has that "
                      + "parameter. Nothing moves and no state is saved — the views are "
                      + "ordinary views you keep, export or delete. Re-running offers to "
                      + "replace same-named views. Refuses to run while Base House is on, "
                      + "because the base groups are then in the Core.")
            });
        try { bhSplit.IsSynchronizedWithCurrentItem = false; } catch { /* best effort */ }
        try
        {
            var bhItems = bhSplit.GetItems();
            if (bhItems.Count >= 1)
                UI.BaseHouseUi.Attach(bhItems[0]);
        }
        catch { /* ribbon state feedback is best effort — the commands still work */ }

        // 4. Align Viewports (2026-10-09) — line viewports on other sheets up
        //    with a reference viewport: same model position (plans stack
        //    exactly) or same box centre; optional crop + title match.
        RibbonHelper.AddPushButton<AlignViewportsCommand>(
            panel,
            name:     "CTR_AlignViewports",
            text:     "Align\nViewports",
            iconBase: "AlignVP",
            toolTip:  "Line viewports on other sheets up with a reference viewport so the model sits in the same place on every sheet.",
            longDescription:
                "Select a viewport on a sheet (or pick one after starting the tool), "
              + "then tick the viewports on other sheets to line up with it. 'Same "
              + "model position' moves each viewport so the model under the "
              + "reference viewport's centre lands at the same spot on every sheet — "
              + "plans at the same scale stack exactly when you flip between sheets, "
              + "whatever their crops or annotations. 'Same viewport centre' matches "
              + "the box centres instead and works for legends and drafting views. "
              + "Optionally copies the reference crop region and view title position. "
              + "One undo step; nothing is drawn on the sheets.");

        // 5. Drawing Package — wizard that assembles a sheet package from the
        //    active model: pick sheet types + titleblock, select plan and
        //    elevation views (thumbnail previews), generate cropped option
        //    views (with copied Core context) and option sections, arrange
        //    each sheet's viewports on a layout canvas, then create all
        //    sheets in one transaction.
        RibbonHelper.AddPushButton<DrawingPackageCommand>(
            panel,
            name:     "CTR_DrawingPackage",
            text:     "Drawing\nPackage",
            iconBase: "DrawingPackage",
            toolTip:  "Step-by-step wizard that builds a drawing package (sheets + viewports) from the active model.",
            longDescription:
                "Walks through creating a complete drawing package: choose "
              + "which sheet types to generate (Plans, Elevations, Options, "
              + "MEP isometrics) and the titleblock, pick views with thumbnail previews, "
              + "generate cropped option views with surrounding Core context "
              + "plus optional section views, arrange viewports on each sheet "
              + "with the layout editor, then create every sheet in a single "
              + "undoable transaction.");
    }
}
