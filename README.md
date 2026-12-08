# CTR.App Conventions

Patterns to follow when porting more tools. Keep this file short — anything that needs to be looked up regularly should land here; anything that's self-evident from the code shouldn't.

## Adding a new ribbon button

Three steps:

1. **Write the command** — an `IExternalCommand` in `Commands/`. Use
   `[Transaction(TransactionMode.Manual)]` and own your transactions.
2. **Drop the icons** — `Resources/Icons/{ToolName}_32.png` and
   `Resources/Icons/{ToolName}_16.png`. DPI doesn't matter; the loader
   rebases everything to 96 DPI on import.
3. **Register the button** — add one `RibbonHelper.AddPushButton<TCommand>(...)`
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

1. Refactor the command body into a `public static Result RunWithUiApp(UIApplication app)` on the command class. The existing `Execute` becomes a one-liner: `=> RunWithUiApp(commandData.Application);`. The `RunWithUiApp` path is what the contextual clone calls (via the `ExternalEvent`); the original `Execute` path is what the CTR-tab button calls. Both share the same body.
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

Source PNGs are committed under `Resources/Icons/` in the project source tree and copied to the deploy folder by the `DeployToRevit` MSBuild target.

## WPF dialogs from a command

Always use the `ShowAsRevitDialog()` extension instead of `Window.ShowDialog()`:

```csharp
var dialog = new MyDialog(...);
if (dialog.ShowAsRevitDialog() != true)
    return Result.Cancelled;
```

This sets Revit's main window as the owner, so the dialog stays modal-on-top and behaves correctly on multi-monitor setups.

## Modeless windows that mutate the model more than once

A **modal** dialog that runs Revit transactions directly works the *first* time but throws

> Starting a transaction from an external application running outside of API context is not allowed.

on the *second* run — if in between it pumped Revit's message loop (e.g. a "preview" blocker via `DispatcherFrame.PushFrame` that lets the user navigate the model). Pumping Revit's loop ends the command's original API context, so the next `Transaction.Start()` / `TransactionGroup.Start()` has nothing valid to start in. This bit the Option Solver's **Solve Preview** — it could only be previewed once per dialog open.

**Rule of thumb:** if a window stays open and mutates the model more than once, make it **modeless** and route every model op through an `ExternalEvent`. Each `.Raise()` is dispatched by Revit during idle with a *fresh, valid API context*, so the op repeats fine. This is the same pattern `LogicGraphWindow` and `FamilyBrowserPane` already use.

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

**Gotchas worth remembering:**

- **Commit-then-rollback for previews.** Inside `Execute` you *can* use a `TransactionGroup`: commit the inner `Transaction` so the edits draw with the view's normal graphics (Revit draws *uncommitted* edits with a selected/wireframe "edit-pending" highlight — that was the second Solve Preview bug), block on the preview window, then `TransactionGroup.RollBack()` to undo. The whole group lives in one `Execute` — a `TransactionGroup` **cannot** span multiple `ExternalEvent.Execute` calls.
- **Don't close the window synchronously inside `Execute`** if `Closed` disposes the `ExternalEvent` — you'd be disposing the event mid-dispatch. Defer with `Dispatcher.BeginInvoke(...)` so the close runs after `Execute` unwinds (see `OptionSolverDialog.RunSolveInContext`).
- **App-level calls are exempt.** `Document.Save` / `SaveAs` / `Application.OpenAndActivateDocument` still need a valid context (so keep them inside `Execute`), but they don't need a transaction. Pure property *reads* (`doc.IsModified`, `doc.PathName`) are fine from the click handler.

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

## Storage access

Every command that reads or writes CTR data goes through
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

## Logic Graph web UI

Single-Page App shell. `index.html` is the only page C# navigates to; it holds all four tabs as `<section data-tab="graph|tree|database|actions">` blocks. The per-tab HTML files (`option_graph_editor.html`, `logic_tree.html`, etc.) still live under `Resources/Web/` for browser-only preview but are NOT loaded in Revit.

**Tab navigation:**
- `App.activateTab(name)` — never `window.location.href`. Persists the active tab in `localStorage.ctr-active-tab`.
- Each tab registers `window.Tabs.{Graph|Tree|Database|Actions} = { init, onActivate }`. `init` runs once on first activation; `onActivate` runs every time and is where a tab refreshes its in-memory state from localStorage (so changes made in sibling tabs are visible).
- Switching tabs flushes the outgoing tab's state via `CTRCache.runTabSave(outgoingTab)`. During the flush, `CTRCache._flushing` is true and `markDirty` is suppressed — without that flag the flush itself would re-dirty the section.

**CSS — two layers:**

```html
<link rel="stylesheet" href="common.css">           <!-- always first -->
<link rel="stylesheet" href="{tab_name}.css">       <!-- per-tab overrides -->
```

`common.css` holds theme variables (light + dark), tab-bar, theme-toggle, panel base, button system (one shape applied to all `.btn*`, color variants only set bg/border/text), modal-overlay base, toast container, save-bar, scrollbar. Anything used by 2+ tabs goes here. It defines both canonical (`--bg-app` / `--bg-panel`) and legacy aliases (`--bg-primary` / `--border-primary`) for backward compat with the Graph Visualizer.

**CSS class collisions across tabs.** All four tabs share one DOM and one cascade now, so a generic class name (`.tree-values`, `.table-item`, `.main-content`) can collide. Two fixes, in order of preference:
1. Rename in one tab if it's truly tab-specific (e.g. Logic Tree's `.main-content` → `.tree-main`).
2. Scope the loser with a parent selector (e.g. Graph's right-sidebar option list uses `#right-sidebar .tree-values` so it can't bleed onto the Logic Tree's value rows).

A subtler variant: when a per-tab CSS file overrides a rule for **shared chrome** (e.g. `logic_tree.css` setting `.toast-container { bottom: ...; flex-direction: column-reverse; }`), the override leaks globally because the toast container lives at body scope, not inside the Tree section. Scope tab-specific tweaks to a parent like `[data-tab="tree"]` or move them out of the tab's CSS file.

**Selection states vs `!important` accent-bar rules.** Node accent bars (`.graph-node.dependent`, `.has-and`, `.has-or`, `.required`) hard-set `box-shadow: ... !important` to force the colored bar to win. Anything that paints over the box-shadow on selection (the yellow `.selected` glow) must also use `!important` or it stays invisible on those node states. Symptom: clicking a dependent node enables toolbar buttons but no visual selection — that's an unflagged `!important` collision.

**Inline SVG over Unicode glyphs for icons.** Unicode symbols (`☰`, `⊞`, `⊙`) render with grid-aligned bitmap fonts at small sizes and look pixelated in WebView2 at non-100% DPI. Inline SVGs with `stroke="currentColor"` scale crisply, inherit theme colors automatically, and don't depend on the host's emoji/symbol font. Standard recipe:

```html
<svg width="16" height="16" viewBox="0 0 24 24" fill="none"
     stroke="currentColor" stroke-width="2" stroke-linecap="round"
     stroke-linejoin="round" aria-hidden="true">
    <!-- paths/lines here -->
</svg>
```

Keep `viewBox="0 0 24 24"` (matches Lucide / Feather / Heroicons coordinate space) and use `width`/`height` to size for the slot.

**Infinite canvas grid pattern.** Painting the grid on the inner content layer caps it at whatever size that layer was sized to (currently `.canvas-inner` is 20000×20000 — large but finite). Instead, paint the grid on the *static viewport* (`.graph-canvas`) and sync `background-position` + `background-size` with the canvas pan/zoom inside `updateCanvasTransform()`. The viewport is always visible no matter how far the user pans, so the grid appears infinite while still scrolling with world coordinates.

**JS — same two-layer pattern:**

```html
<script src="common.js"></script>          <!-- always first -->
<script src="shared_cache.js"></script>    <!-- cross-tab state, second -->
<script src="app.js"></script>             <!-- SPA shell controller -->
<!-- ...per-tab JS at end of body -->
```

`common.js` holds `toggleTheme`, `showToast`, `isWebView2`, `sendToRevit`, `hideLoadingScreen`. `shared_cache.js` holds cross-tab state (dirty tracking, propagation of rename/delete, C# close-check hooks). `app.js` holds the SPA controller (`App.activateTab`, `App.setConnectionInfo`, `App.tabReload` / `App.tabSave`, save-bar visibility, connection chip).

**Per-tab JS must be IIFE-wrapped** with explicit `Object.assign(window, {...})` exports:

```js
(function() {
    'use strict';
    // ...module code...
    function selectTable(name) { ... }      // private by default

    // Public API — anything referenced from inline onclick/oncontextmenu/
    // onchange in HTML (static OR generated via template strings), or from
    // sibling tabs, must be exported. Inline handlers resolve names against
    // `window`, NOT lexical scope.
    Object.assign(window, {
        selectTable: selectTable,
        showTableContextMenu: showTableContextMenu,
        // ...
    });

    window.Tabs = window.Tabs || {};
    window.Tabs.Database = { init: initApp, onActivate: refreshFromStorage };
})();
```

The IIFE wrap is what prevents cross-tab `let`/`var` collisions that would silently abort whole scripts at load time. **Exception:** `option_graph_editor.js` is intentionally NOT IIFE-wrapped because `database_integration.js` and `option_graph_editor_enhancements.js` patch its top-level functions (`renderAll`, `pushUndo`, etc.). Don't wrap it without also reworking the patchers.

**Symptom of a missing export:** hover styles work, clicks do nothing. The element's `onclick="foo()"` references a name that's trapped inside the IIFE. Grep for inline handlers in both `index.html` AND dynamically-emitted template strings inside the tab's JS — both have to be in the export list.

**WebView2 bridge — multi-tab dispatcher.** C# reads `Resources/Web/interop_bridge.js` from disk and injects it via `ExecuteScriptAsync` on `NavigationCompleted`. In SPA mode the bridge IS the canonical `window.receiveFromRevit` — a dispatcher that fans every C#-pushed `receiveFromRevit(data)` out to every tab that exposes a handler:

- Graph: `loadFromRegistry(data)` (top-level fn)
- Database: `DB.handleRevitData(data)`
- Action Builder: `ActionBuilder.handleRevitData(data)`

The bridge marks itself with `window.receiveFromRevit._isCtrDispatcher = true`. Per-tab bridges (`db_revit_bridge.js`, `action_builder.js`) take over `window.receiveFromRevit` directly ONLY if no dispatcher is present (i.e., standalone browser preview of a single tab page). This pattern means each tab can be opened standalone for development *and* coexist in the SPA without scripts stomping each other.

When adding a new tab that needs to receive data from C#, expose `MyTab.handleRevitData = ...` and add a fan-out call to it in `interop_bridge.js`.

**Bridge-injection timing.** `NavigationCompleted` fires after all scripts execute and after `window.load`. So per-tab scripts will briefly own `window.receiveFromRevit` before the dispatcher takes over. Anything that *re-asserts* on `load` must check `!window.receiveFromRevit._isCtrDispatcher` first, or it'll clobber the dispatcher.

## Deploy

**Shipping builds** go through the Inno Setup script `CTR.App/CTR.App/installer/CTR.App.iss`
(build Release, run `iscc`, rename the output to `CT-R_Installer_<ver>.exe`, zip). The version comes
from `Directory.Build.props` (`CtrVersion`) at the repo root and flows into both DLLs and the
installer. `installer\Output\` is gitignored.

**Day-to-day testing** uses a hand-edited "dev" manifest at `%APPDATA%\Autodesk\Revit\Addins\2025\CTR.App.addin`
whose `<Assembly>` points straight at `src\bin\<Config>\net8.0-windows\CTR.App.dll`, so a plain
`dotnet build` is the deploy.

**`DeployToRevit`** is an OPT-IN target in `CTR.App.csproj` that mirrors the installer layout into
the add-ins folder (manifest at `Addins\2025\`, everything else under `Addins\2025\CTR\`):

```powershell
dotnet build CTR.App.csproj -c Release -p:DeployToRevit=true
```

It never runs on its own, and it OVERWRITES the manifest — so it is mutually exclusive with the dev
manifest above. Close Revit before building or the file copy will fail with "in use" — Revit holds an
exclusive lock on `CTR.App.dll` while it's loaded.

**Hot-reload web assets while Revit is running.** When the change is JS/CSS/HTML only (no C# touched), there's no need to close Revit and rebuild. The C# host reads the bridge and HTML from disk at navigation time via `File.ReadAllTextAsync`, so just `cp` the modified file straight into the deployed `Resources\Web\` folder:

```powershell
cp "src\Resources\Web\option_graph_editor.js" `
   "$env:APPDATA\Autodesk\Revit\Addins\2025\CTR\Resources\Web\option_graph_editor.js"
```

Then close + reopen the Logic Graph window (or any other WebView2-hosted window) and the new asset loads. The source tree in `src/` is the source of truth — remember to also rebuild later so the deployed copies stay in sync with the project output.
