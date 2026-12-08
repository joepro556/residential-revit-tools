# CT | Revit

**[Help page](https://joepro556.github.io/residential-revit-tools/help/ribbon-help.html)** · **[Download the installer](https://github.com/joepro556/residential-revit-tools/releases)**

A Revit 2025 add-in for residential design, from **CTR | Community Tools Revit**. It adds a **CT-R** tab to Revit's ribbon with tools for house options (the Logic Graph, option containers and the option solver), content, trim, wiring, keynotes, drawing packages and family checks. The **Help** button on that tab opens the same help page.

License: GNU AGPL v3.0, see [LICENSE](LICENSE).

## Install

1. Close Revit.
2. Download `CT-R_Installer_<version>.exe` from the latest release and run it. It installs for your Windows user only and needs no admin rights.
3. The installer isn't code-signed yet, so Windows may say "Windows protected your PC". Click **More info**, then **Run anyway**. If Smart App Control is turned on, Windows blocks unsigned installers outright.
4. Start Revit 2025 and open the **CT-R** tab.

**Requirements:** Windows 10 or 11, Autodesk Revit 2025. ACA Import also needs AutoCAD Architecture.

The installer puts the manifest `CTR.App.addin` in `%APPDATA%\Autodesk\Revit\Addins\2025\` and everything else in the `CTR\` folder beside it. Uninstall from **Settings › Apps › CT | Revit**.

## What's on the ribbon

| Panel | Tools |
|---|---|
| Admin | Settings · Help |
| Project | Level Manager · Text Updater · Crop Visibility · Copy Views · Smart Filter · Create Worksets |
| Options | Logic Graph · Schema Viewer · Purge Schema · Generate Containers · Container Boxes · Sync Containers · Option Browser · Assign Option · Assign All · Option Solver · Wall Type Mapper |
| Content | Content Browser · Family Templates · ACA Import · Map Editor · Cab Spec · Pipe Systems · Calc Runs · 3D Wiring · Draw from Lines · Circuit Report · Flex Duct Skin |
| Edit | Facade Join · Bake Openings · Manual Trim · Wall Sweep · Auto Trim · Edge Trim · Swap Family |
| Layout | Auto Dimensions · Keynotes · Keynote Editor · Keynote Schedules · Base House · Option 3D Views · Align Viewports · Drawing Package |
| Manage | Parameter Copy · Family Check |

## Build from source

You need Windows, the .NET 8 SDK and Revit 2025. The projects reference `RevitAPI.dll`, `RevitAPIUI.dll`, `AdWindows.dll` and `UIFramework.dll` from `C:\Program Files\Autodesk\Revit 2025`; if Revit is installed elsewhere, add `-p:RevitApiPath=<folder>` to the build.

```powershell
dotnet build CTR.App/CTR.App.sln -c Release
```

The output lands in `CTR.App/CTR.App/src/bin/Release/net8.0-windows/`. To try it in Revit, see [Running a build in Revit](#running-a-build-in-revit).

**Version.** The repo-root `Directory.Build.props` holds the one version number (`CtrVersion`). It flows into both DLLs and the installer. Don't set `<Version>` in the project files.

**Installer.** Install [Inno Setup 6](https://jrsoftware.org/isinfo.php), build Release, then compile the script:

```powershell
& "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" CTR.App\CTR.App\installer\CTR.App.iss
```

That writes `CTR.App/CTR.App/installer/Output/CTR.App.Setup-<version>.exe`; releases rename it to `CT-R_Installer_<version>.exe`. The installer packs everything in the build output's `Resources` folder, so build releases from a clean clone; an old build folder can still hold files from removed tools.

## Repository layout

| Path | What it is |
|---|---|
| `CTR.App/CTR.App.sln` | The solution: the add-in and the Core library. |
| `CTR.App/CTR.App/src` | The add-in (`CTR.App.dll`): ribbon, commands, WPF windows, the Logic Graph and the tools. |
| `CTR.Core/CTR.Core/src` | The Core library (`CTR.Core.dll`): the option data model, model storage, containers, layout and the option solver. See its [README](CTR.Core/CTR.Core/src/README.md). |
| `CTR.App/CTR.App/installer` | Inno Setup script and installer artwork. |
| `CTR.App/CTR.App/tools/NativeGraphHarness` | Runs the Logic Graph without Revit, for tests and screenshots. |
| `deploy/help` | The help page, published to GitHub Pages by `.github/workflows/help-pages.yml`. |
| `deploy` (other files) | The retired browser version of the Logic Graph. The add-in doesn't use it. |
| `Tools/OptionListConverter.html` | Browser tool that turns an option list into a Logic Graph registry. |

---

# Developer notes

Patterns to follow when adding or changing tools. Anything that needs looking up regularly belongs here; anything that's obvious from the code doesn't.

## Adding a new ribbon button

Three steps:

1. **Write the command**: an `IExternalCommand` in `Commands/`. Use
   `[Transaction(TransactionMode.Manual)]` and own your transactions.
2. **Drop the icons**: `Resources/Icons/{ToolName}_32.png` and
   `Resources/Icons/{ToolName}_16.png`. DPI doesn't matter; the loader
   rebases everything to 96 DPI on import.
3. **Register the button**: add one `RibbonHelper.AddPushButton<TCommand>(...)`
   call inside `CtrApplication.Add{Panel}Tools`.

Example:
```csharp
RibbonHelper.AddPushButton<MyToolCommand>(
    panel,
    name:     "CTR_MyTool",
    text:     "My\nTool",
    iconBase: "MyTool",
    toolTip:  "One-line description.",
    longDescription: "Optional multi-line tooltip body.");
```

The `name` must be unique across the whole add-in (Revit uses it to
de-duplicate on reload). Convention: `CTR_{ToolName}` with no spaces.

Split buttons (`RibbonHelper.AddSplitButton`), stacks (`RibbonHelper.AddStackedItems`) and slide-outs (`panel.AddSlideOut()`) follow the same pattern; `CtrApplication.cs` has an example of each.

**The help page mirrors the ribbon.** When you add, move or rename a button, update `deploy/help/ribbon-help.html` too: its panels, split buttons and slide-outs follow the ribbon's own order.

## Stateful (toggle) ribbon buttons

For a button whose pressed-state visual mirrors some external state — typically a dockable pane that's open vs. closed — use `RibbonHelper.AddRadioToggleGroup<TCommand>`. The two browser buttons (Option Browser → Option Sets pane, Content Browser → Family Browser pane) are the canonical examples; pattern lives in `CtrApplication.OnDockableFrameVisibilityChanged`.

**Why it's not a `PushButton`:** Revit's public ribbon API exposes no `Checked` / `IsPressed` / `Background` property on `PushButton`. Reaching into `Autodesk.Windows.RibbonCommandItem.IsChecked` via `m_RibbonItem` reflection works compile-wise but doesn't actually drive the visual highlight from external code. The Revit-supported path is a `RadioButtonGroup` (which renders its `Current` child with the standard pressed-state highlight).

**Why two ToggleButtons in the group, not one:** `RadioButtonGroup` enforces "exactly one selected" — a single-child group always paints its only child as `Current` and silently rejects `Current = null`. The helper adds a hidden second `ToggleButton` (`Visible = false`) as the "off-state sink"; we switch `Current` between the visible toggle (highlighted) and the hidden one (visible toggle reads as deselected).

**Why the dispatcher defer in the visibility handler:** when the user clicks the visible toggle, Revit's `RadioButtonGroup` click pipeline auto-sets `Current = clickedToggle` *after* our `IExternalCommand` runs and *after* the `DockableFrameVisibilityChanged` event fires. Setting `Current = offToggle` synchronously inside the event handler gets overwritten. Running on `Dispatcher.BeginInvoke(..., DispatcherPriority.Background)` lets the auto-set land first, then we override.

**Wiring sketch:**

```csharp
// Registration (CtrApplication.AddOptionsTools / AddContentTools)
(_optionsBrowserGroup, _optionsBrowserToggle, _optionsBrowserOffToggle) =
    RibbonHelper.AddRadioToggleGroup<OptionSetsBrowserCommand>(
        panel, groupName: "CTR_OptionsBrowserGroup",
               toggleName: "CTR_OptionsBrowser",
               text: "Option\nBrowser", iconBase: "OptionsBrowser", ...);
// Park selection on the off-sink so the button starts unhighlighted.
_optionsBrowserGroup.Current = _optionsBrowserOffToggle;

// In OnStartup:
application.DockableFrameVisibilityChanged += OnDockableFrameVisibilityChanged;

// Handler: defer to next dispatcher pass to win the post-click race.
private static void OnDockableFrameVisibilityChanged(object? s, DockableFrameVisibilityChangedEventArgs e)
{
    // ...match e.PaneId.Guid to the right (group, onToggle, offToggle) trio...
    var target = e.DockableFrameShown ? onToggle : offToggle;
    System.Windows.Application.Current?.Dispatcher.BeginInvoke(
        new Action(() => { try { group.Current = target; } catch { } }),
        System.Windows.Threading.DispatcherPriority.Background);
}
```

`DockableFrameVisibilityChanged` covers all close paths uniformly — clicking the toggle, the pane's X, or the Window menu all fire it with the same `(PaneId, DockableFrameShown)` payload, so one handler keeps the highlight in sync with reality.

**Gotchas worth remembering:**

- `ToggleButtonData(name, text, ...)` rejects null / empty / whitespace `text`. The hidden off-sink still needs a real label (the helper passes `"{visibleText} (Off)"`).
- The group `name` and the two toggle `name`s must all be unique across the panel. Convention: `CTR_{Tool}Group`, `CTR_{Tool}`, `CTR_{Tool}_Off`.
- The hidden off-sink binds to the same `IExternalCommand` as the visible toggle; the binding never fires because `Visible = false` makes the button unclickable, but `ToggleButtonData` requires a valid command class.

## Mirroring a button onto a contextual tab

The public `Autodesk.Revit.UI` surface doesn't let you add panels to Revit's contextual tabs (`Modify | Walls`, `Modify | Model Groups`, etc.). The undocumented `Autodesk.Windows` / **AdWindows API** does — and that's what [ContextualRibbonHelper.cs](CTR.App/CTR.App/src/UI/ContextualRibbonHelper.cs) + [ContextualCommandBridge.cs](CTR.App/CTR.App/src/UI/ContextualCommandBridge.cs) wrap. The canonical example is the **Assign Option** button on the **Modify | Model Groups** tab.

**Wiring template** — inside the `ApplicationInitialized` handler in [CtrApplication.cs](CTR.App/CTR.App/src/Application/CtrApplication.cs), after stashing the source `PushButton` from `OnStartup`:

```csharp
var handler = new ActionEventHandler(
    name:   "CTR_AssignOption_GroupCtx",
    action: app => AssignOptionCommand.RunWithUiApp(app));
var iCommand = new RaiseExternalEventCommand(ExternalEvent.Create(handler));

ContextualRibbonHelper.AddCloneToContextualTab(
    sourceButton:       _assignOptionButton,
    contextualTabTitle: "Modify | Model Groups",
    panelTitle:         "CTR",
    cloneName:          "CTR_AssignOption_GroupCtx",
    overrideHandler:    iCommand);
```

**Three things to do for each new mirror:**

1. Refactor the command body into a `public static Result RunWithUiApp(UIApplication app)` on the command class. The existing `Execute` becomes a one-liner: `=> RunWithUiApp(commandData.Application);`. The `RunWithUiApp` path is what the contextual clone calls (via the `ExternalEvent`); the original `Execute` path is what the CT-R tab button calls. Both share the same body.
2. Stash the regular Revit `PushButton` (the source for the clone) on a static field during `OnStartup` — it comes back from `RibbonHelper.AddPushButton` / from `SplitButton.GetItems().OfType<PushButton>().FirstOrDefault(...)` for split-button children.
3. In `ApplicationInitialized`, build the `ExternalEvent` + `RaiseExternalEventCommand` + call `ContextualRibbonHelper.AddCloneToContextualTab` with `overrideHandler:` set. Don't try to do this in `OnStartup`.

**Why each of those three steps:**

- **Why a static `RunWithUiApp` instead of sharing the source button's `CommandHandler`:** the obvious shortcut — extract the source `PushButton`'s underlying `Autodesk.Windows.RibbonButton.CommandHandler` and assign it to the clone — leaves the clone *permanently grayed out*. Revit's internal `CommandHandler.CanExecute` does a tab-context check that fails when the click comes from a tab the command wasn't registered on. The `ExternalEvent`-fronted `ICommand` (`RaiseExternalEventCommand`) always reports `CanExecute = true` and dispatches the work through a real Revit API context. The command's own logic surfaces "nothing selected" / "no CTR data" via `TaskDialog`.
- **Why defer the wire-up to `ApplicationInitialized`:** the source `PushButton`'s underlying `Autodesk.Windows.RibbonButton.CommandHandler` (which we need to reflect on for image / tooltip / size) isn't populated until after `OnStartup` completes. Cloning earlier produces a button with a half-wired handler. `_assignOptionButton` is set in `OnStartup`; the actual `AddCloneToContextualTab` call happens in the existing `ApplicationInitialized` lambda.
- **Why the AdWindows references in the csproj:** the helper reaches into `Autodesk.Windows.ComponentManager.Ribbon` (in `AdWindows.dll`) and reflects on Revit's `PushButton.m_RibbonItem` field. Both `AdWindows.dll` and `UIFramework.dll` are referenced with `Private="false"` so they're never redeployed — Revit loads its own copies.

**Tab lifecycle.** Contextual tabs are created lazily by Revit — usually the first time the user selects an element of the matching category. `AddCloneToContextualTab` handles both cases: if the tab already exists at call time, the panel is added immediately; otherwise the helper subscribes to `ComponentManager.ItemInitialized` and adds the panel when the tab shows up, then unsubscribes.

**Tab matching must be strict.** Revit has a *persistent* `Modify` tab (always shown when anything is selected) AND *contextual* `Modify | <Category>` tabs (per-category). The matching in `ContextualRibbonHelper` requires `IsContextualTab == true` (no "starts with Modify" fallback) AND exact title equality after stripping whitespace + pipe characters (no `Contains` fuzziness). An earlier fuzzy version of the matcher hit the persistent `Modify` tab, which made the CTR panel show up on *every* selection regardless of category. Don't loosen the matcher.

**Caveat — undocumented surface.** AdWindows is undocumented; Autodesk doesn't promise the field names (`m_RibbonItem`) or class shapes stay stable. If a future Revit upgrade breaks this, the symptom is usually either a build-time error on a property name or a runtime no-op (button appears but does nothing) — start with the reflection in `ContextualRibbonHelper.GetUnderlyingAdwButton`.

## Icons

| Variant       | Size  | Purpose                                  | Required |
|---------------|-------|------------------------------------------|----------|
| `_32.png`     | 32×32 | LargeImage (default ribbon view)         | Yes      |
| `_16.png`     | 16×16 | Image (collapsed/menu states)            | Yes      |
| `_96.png`     | 96×96 | ToolTipImage (hover preview, optional)   | No       |

The DPI rebase in `RibbonIcons.Load` means **a PNG saved at 72 DPI will render identically to one saved at 96 DPI**. You don't have to think about this.

Source PNGs live under `Resources/Icons/` in the project source tree. Every build copies `Resources/` into its output, and the installer packs it from there.

## WPF dialogs from a command

Always use the `ShowAsRevitDialog()` extension instead of `Window.ShowDialog()`:

```csharp
var dialog = new MyDialog(...);
if (dialog.ShowAsRevitDialog() != true)
    return Result.Cancelled;
```

This sets Revit's main window as the owner, so the dialog stays modal-on-top and behaves correctly on multi-monitor setups. Modeless windows use `ShowAsRevitModeless()` (both in `UI/DialogHelper.cs`).

**Never let an exception escape a WPF event handler.** Inside Revit an unhandled exception on the UI thread ends Revit itself. `Application/ErrorGuard.cs` catches exceptions that come from our own code and shows a message instead, but handlers should still catch their own failures. Two traps that have crashed Revit before:

- **Never call `Close()` inside a window's `Closing` handler.** WPF throws when `Close()` runs while the window is already closing. Post it instead: `Dispatcher.BeginInvoke(new Action(Close), DispatcherPriority.Background)`.
- **Commit pending DataGrid edits before refreshing its collection view.** `Refresh()` throws while a row is still in edit mode.

## Modeless windows that mutate the model more than once

A **modal** dialog that runs Revit transactions directly works the *first* time but throws

> Starting a transaction from an external application running outside of API context is not allowed.

on the *second* run — if in between it pumped Revit's message loop (e.g. a "preview" blocker via `DispatcherFrame.PushFrame` that lets the user navigate the model). Pumping Revit's loop ends the command's original API context, so the next `Transaction.Start()` / `TransactionGroup.Start()` has nothing valid to start in. This bit the Option Solver's **Solve Preview** — it could only be previewed once per dialog open.

**Rule of thumb:** if a window stays open and mutates the model more than once, make it **modeless** and route every model op through an `ExternalEvent`. Each `.Raise()` is dispatched by Revit during idle with a *fresh, valid API context*, so the op repeats fine. The Logic Graph window and the Content Browser pane both work this way.

**Wiring template:**

```csharp
// Command (Commands/MyToolCommand.cs) — modeless, with a static ref so the
// window isn't garbage-collected while open.
private static MyDialog? _window;

public Result Execute(...)
{
    if (_window != null && _window.IsVisible) { _window.Activate(); return Result.Succeeded; }
    // ...validation / data load (no API context needed for reads)...
    _window = new MyDialog(uiApp, ...);
    _window.Closed += (_, _) => _window = null;
    _window.ShowAsRevitModeless();   // DialogHelper — Show() owned by Revit's main window
    return Result.Succeeded;
}
```

```csharp
// Dialog code-behind — hand model work to the ExternalEvent.
private readonly DelegateExternalEventHandler _handler = new();   // UI/DelegateExternalEventHandler.cs
private readonly ExternalEvent _externalEvent;

public MyDialog(...)
{
    _externalEvent = ExternalEvent.Create(_handler);
    Closed += (_, _) => _externalEvent.Dispose();
}

private void OnSomeButton(...)
{
    // Plain Windows UI (TaskDialog, SaveFileDialog) and Document property reads
    // need NO API context — gather decisions here, then queue + raise the model work.
    _handler.Queue(app => RunInContext(app, args));
    _externalEvent.Raise();
}

private void RunInContext(UIApplication app, ...)  // valid API context every call
{
    var doc = app.ActiveUIDocument.Document;
    using var t = new Transaction(doc, "My Op");
    t.Start();
    // ...mutate...
    t.Commit();
}
```

`DelegateExternalEventHandler` keeps a first-in, first-out queue and runs every queued op on each `Execute`, so two clicks before Revit gets idle both run.

**Gotchas worth remembering:**

- **Create the `ExternalEvent` in an API context.** `ExternalEvent.Create` throws when called from a WPF or WebView callback. Create it in the command's `Execute` (or in a window constructor that runs inside it) and hand it to anything opened later.
- **Commit-then-rollback for previews.** Inside `Execute` you *can* use a `TransactionGroup`: commit the inner `Transaction` so the edits draw with the view's normal graphics (Revit draws *uncommitted* edits with a selected/wireframe "edit-pending" highlight — that was the second Solve Preview bug), block on the preview window, then `TransactionGroup.RollBack()` to undo. The whole group lives in one `Execute` — a `TransactionGroup` **cannot** span multiple `ExternalEvent.Execute` calls.
- **Don't close the window synchronously inside `Execute`** if `Closed` disposes the `ExternalEvent` — you'd be disposing the event mid-dispatch. Defer with `Dispatcher.BeginInvoke(...)` so the close runs after `Execute` unwinds (see `OptionSolverDialog.RunSolveInContext`).
- **App-level calls are exempt.** `Document.Save` / `SaveAs` / `Application.OpenAndActivateDocument` still need a valid context (so keep them inside `Execute`), but they don't need a transaction. Pure property *reads* (`doc.IsModified`, `doc.PathName`) are fine from the click handler.
- **Revit steals keys from modeless windows.** Revit's message loop checks every key press against its own shortcuts before a modeless WPF window sees it, so Delete, Esc or Ctrl+Z can run Revit commands instead. `UI/KeyboardMessageGuard.cs` hands key presses aimed at the window straight to it; install it in `OnSourceInitialized` and dispose it in `OnClosed` (the Logic Graph window does).

## Launching templates (start-screen / zero-doc UI)

Creating a new family or project from a `.rft` / `.rte` template on Revit's start screen (no active document) needs more than the obvious one-liner. `TemplateLauncher.Launch(uiApp, templatePath)` in `DockablePanes/TemplateLauncher.cs` is the canonical entry point — both the start-screen `FamilyTemplatesWindow` and the dock's `FamilyOperationHandler.ExecuteLaunchTemplate` call through it.

**Why the SaveAs round-trip is mandatory.** `Application.NewFamilyDocument(path)` / `NewProjectDocument(path)` return a `Document` but do NOT make it the active `UIDocument`. With no doc previously open, the new doc is effectively invisible — Revit stays in zero-doc state, the ribbon doesn't switch, and the user sees nothing happen. The public Revit API has no documented way to activate an unsaved doc: `UIApplication.OpenAndActivateDocument` requires a file path.

**The dance:**

1. `NewFamilyDocument` / `NewProjectDocument` from the template path.
2. `SaveAs` to `Documents\CTR Drafts\{templateName}-{yyyyMMdd-HHmmss}.{rfa|rvt}` with `OverwriteExistingFile = true`.
3. `newDoc.Close(false)` to release the in-memory handle.
4. `app.OpenAndActivateDocument(draftPath)` — Revit now shows the doc.

User-visible behavior: first **Save** silently overwrites the draft in place; the user does **Save As** (Ctrl+Shift+S) to commit to a real location. This is the closest the public API gets to Revit's internal File → New → Family behavior.

**Don't "simplify" this back to a bare `NewFamilyDocument` call.** It was tried — status reported success but nothing appeared in Revit on the start screen. The SaveAs + reopen is load-bearing.

**ExternalEvent vs direct call.** Application-level calls (`NewFamilyDocument`, `SaveAs`, `OpenAndActivateDocument`) are safe to invoke directly from a WPF event handler — no `ExternalEvent` needed. The start-screen path *can't* use `ExternalEvent` anyway: the event pump effectively doesn't fire until a document context exists. The dock path goes through `FamilyOperationHandler` for consistency with the other family operations, but the launcher body is identical.

**Floating window vs dockable pane on the start screen.** Revit dockable panes are lazy-created on first document open — `UIApplication.GetDockablePane` throws "The requested dockable pane has not been created yet" on the start screen. So the Content Browser dock simply can't render there. The Templates half of the Content panel falls back to a regular `Window` (`FamilyTemplatesWindow`) for the zero-doc case; the Families half is left with default availability so its ribbon button greys out until a doc is open. Once a doc opens, `FamilyTemplatesCommand` closes the floating window and routes through the dock.

**Drafts folder housekeeping.** Drafts accumulate over time. If that becomes a problem, add a startup-time cleanup of `Documents\CTR Drafts\` older than N days rather than removing the SaveAs step.

## Revit / WPF namespace collisions

`Autodesk.Revit.DB` defines several types whose names clash with common
.NET / WPF types. When a file uses both namespaces, the compiler binds to the Revit type and you get cryptic errors like:

> 'Visibility' cannot be accessed with an instance reference; qualify it
> with a type name instead.

Resolve with a `using` alias at the top of the file. Known offenders so far:

```csharp
using Binding    = System.Windows.Data.Binding;       // vs DB.Binding
using Visibility = System.Windows.Visibility;         // vs DB.Visibility
```

`Categories` (DB) collides with our own `CTR.Core.Schema.OptionCategories` in Core — already renamed there for the same reason. Other Revit types to watch for in WPF code: `View`, `Color`, `Document`. Alias as needed.

The add-in project also enables Windows Forms (for one color picker), and its implicit `System.Windows.Forms` / `System.Drawing` usings are removed in the csproj for the same reason. Write those types fully qualified.

## Storage access

Every command that reads or writes the option data goes through
`CTR.Core.Storage.ILogicGraphStorage`:

```csharp
var storage = new LogicGraphStorage();
var data    = storage.Load(doc);              // typed
var json    = storage.LoadAsJson(doc);        // raw JsonObject

// Inside a transaction:
storage.Save(doc, data);
storage.SaveJson(doc, json);
```

Use the typed API when you need strong types (e.g. the Solver). Use
`LoadAsJson` / `SaveJson` for tools that just inspect or rewrite top-level sections — it's robust to POCO drift and round-trips unknown fields.

Read methods do NOT need a transaction. Write methods (`Save`, `Set*`,
`Update*`, `Delete*`, `SaveJson`) DO. Caller owns the transaction.

**Turning JSON into text: use `JsonNodeText`.** Call `ToIndentedJson()` / `ToCompactJson()` (in `CTR.Core/src/Storage/JsonNodeText.cs`), never `JsonNode.ToJsonString(...)`. Another add-in loaded into the same Revit can switch off reflection-based `System.Text.Json`, and then `ToJsonString` throws.

**Names from before the rename.** The add-in was renamed, and models and settings written by older versions carry the old names: a different ExtensibleStorage schema, element stamps, a settings folder. `CTR.Core/src/Compat/LegacyNames.cs` is the one file that spells them. Old names are read, converted the first time something is saved, and never written. A new stored name goes in its CTR form only.

## Logic Graph

The Logic Graph window (`LogicGraph/UI/LogicGraphWindow`) is native WPF with three tabs:

| Tab | Panel | What it does |
|---|---|---|
| Logic Graph | `LogicGraph/Native/GraphPanel` | Node editor for options, values, groups and their connections. The canvas is [Nodify](https://github.com/miroiu/nodify) 7.3.0 (MIT; pinned, because 7.x minors still break things). |
| Logic Tree | `LogicGraph/Native/TreePanel` | The same graph as a parent → child tree, with drag and drop from [gong-wpf-dragdrop](https://github.com/punker76/gong-wpf-dragdrop) 4.0.0 (BSD-3). |
| Action Builder | `LogicGraph/UI/ActionBuilderPanel` | Records model edits as actions on an option value (`LogicGraph/Handlers/ActionRecorder.cs`). |

Third-party notices ship in `Resources/Licenses/`. The old WebView2/HTML version of the Logic Graph is retired; the add-in no longer uses WebView2 at all.

**The JSON is the model.** `GraphRegistryReader` builds the view models from the registry JSON stored in the model, and each node, group and connection keeps its own JSON object. Every edit goes through `GraphEditSession`: it changes the working JSON, then `Commit()` exports it and rebuilds the view models through the reader, so statuses and colours always recompute the same way a load does. Undo and redo are snapshots of that JSON. The Logic Tree tab shares the graph's session: one working copy, one undo stack, one Save.

**Save touches only the graph's sections.** `GraphRegistryWriter.Export` plus `MergeIntoStored` replace `Options`, `SubOptions`, `Groups` and `GraphLayout`, plus the `Categories`, `Locations` and `TreeRoots` catalogues, in the stored data. Actions, containers and settings are left alone. The Action Builder saves the actions itself.

**Revit access.** The panels never call the Revit API directly. Anything that reads or changes the model (load, save, the per-value census of groups, elements and actions, selecting groups, opening views) is a queued op on a `DelegateExternalEventHandler`, bound to the document the window was opened on. The census refreshes after load and save, and shortly after the model changes (a debounced `DocumentChanged`).

**Theme and zoom.** `LgPalette` holds the light and dark palettes for all three tabs. The theme and each tab's zoom are remembered in `%APPDATA%\CTR\Revit\LogicGraphUi.json`.

**Offline harness.** `CTR.App/CTR.App/tools/NativeGraphHarness` runs the graph code without Revit. Build the add-in in Debug first (the harness references `src/bin/Debug`), then build the harness and run its exe:

| Command | What it does |
|---|---|
| `edit <registry.json> <script.txt> <out.json>` | Drives `GraphEditSession` with a line script and checks the `expect-*` lines; exits non-zero on a mismatch. The `edit_script*.txt` files are the regression scripts, and each names its sample registry in its first lines, e.g. `edit registry_layout.json edit_script.txt out.json`. |
| `roundtrip <registry.json> <out.json>` | Reads a registry and writes it back out. `verify/` holds a frozen copy of the retired web editor and the scripts used to check that the native save matches what the web editor wrote. |
| `render`, `rendertree`, `renderhelp` | Renders the graph panel, tree panel or help window to a PNG. |

The header of `Program.cs` documents every script command.

## Help page

`deploy/help/ribbon-help.html` is the help page the ribbon's Help button opens. It's one self-contained HTML file plus `icons/` and `img/`. Pushing a change under `deploy/help/` to `main` republishes it to GitHub Pages through `.github/workflows/help-pages.yml`.

`deploy/help/ribbon-help-editor.html` is a visual editor for that page. It isn't published, and its Save no longer works because the server functions it saved through are gone. Edit the HTML directly for now.

## Running a build in Revit

**Day-to-day testing** uses a hand-edited "dev" manifest at `%APPDATA%\Autodesk\Revit\Addins\2025\CTR.App.addin`
whose `<Assembly>` points straight at `src\bin\<Config>\net8.0-windows\CTR.App.dll`, so a plain
`dotnet build` is the deploy.

**`DeployToRevit`** is an OPT-IN target in `CTR.App.csproj` that mirrors the installer layout into
the add-ins folder (manifest at `Addins\2025\`, everything else under `Addins\2025\CTR\`):

```powershell
dotnet build CTR.App/CTR.App/src/CTR.App.csproj -c Release -p:DeployToRevit=true
```

It never runs on its own, and it OVERWRITES the manifest — so it is mutually exclusive with the dev
manifest above. Close Revit before building or the file copy will fail with "in use" — Revit holds an
exclusive lock on `CTR.App.dll` while it's loaded.

**Shipping builds** go through the installer; see [Build from source](#build-from-source).
