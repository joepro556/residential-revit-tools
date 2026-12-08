# CTR.Core

Foundation class library for the CTR Revit add-in. Owns the
ExtensibleStorage schema, typed CRUD over the CTR JSON document,
the Option Solver engine, and the shared helpers (units, categories,
value codes, settings, logging) that every CTR tool depends on.

This project is a **class library** — it does not register a ribbon
or implement `IExternalApplication`. The add-in (`CTR.App`)
references Core via `<ProjectReference>` and supplies the
`IExternalApplication`.

## Project layout

```
CTR.Core/
├── CTR.Core.sln
└── CTR.Core/
    └── src/
        ├── CTR.Core.csproj
        │
        ├── Schema/                 ← The data model (POCOs + constants)
        │   ├── SchemaConstants.cs      Schema GUID, names, section keys
        │   ├── OptionCategories.cs     STR/CAB/PLB/...
        │   └── LogicGraphData.cs       Root document + every nested type
        │
        ├── Storage/                ← ExtensibleStorage I/O
        │   ├── ExtensibleStorageManager.cs   Raw JSON read/write (the schema owner)
        │   ├── ILogicGraphStorage.cs         Typed interface (mockable)
        │   └── LogicGraphStorage.cs          Default implementation
        │
        ├── Solver/                 ← Option Solver pipeline
        │   ├── ISolver.cs              Top-level Solve() contract
        │   ├── SolverEngine.cs         Validate → Expand → Execute
        │   ├── ActionExecutor.cs       Add/Move/Trim/Change/Swap/Remove
        │   └── SolverResult.cs         Results / Errors / Logs
        │
        ├── Settings/               ← Settings service
        │   ├── ISettingsService.cs
        │   └── SettingsService.cs       Model + local-override merge
        │
        └── Common/                 ← Cross-cutting helpers
            ├── Units.cs                Revit feet ↔ mm
            ├── ValueCodes.cs           "STR-BED-LOFT" + "Bedroom 6" → "str-bed-loft__bedroom-6"
            └── ICtrLogger.cs       Logging abstraction
```

## Compatibility contract (do not break)

These constants are baked into existing Revit project files. Changing any
of them is a one-way migration — bump `SchemaVersion` instead.

| Identifier        | Value                                  |
|-------------------|----------------------------------------|
| Schema GUID       | F1E2D3C4-B5A6-4789-9ABC-DEF012345678   |
| Schema name       | CTRLogicGraphStorage               |
| DataStorage name  | CTR_LogicGraph                     |
| Field name        | LogicGraphDataJson                     |
| Vendor ID         | CTR                                |

## Transaction rules

- `Load*`, `Get*`, `Has*` — **no transaction**, no model changes.
- `Save`, `Set*`, `Update*`, `Delete*` — **transaction REQUIRED**.
  Caller owns the transaction lifecycle.
- The `Solve()` pipeline mutates the model — caller must wrap it.

## Status

Draft — schema/storage/settings/solver-engine are complete and compileable;
`SolverEngine.ExpandRequiredChildren` is a pass-through stub awaiting the
GraphLayout connection-reading pass. Action executor is fully ported
from `lib/action_executor.py`.

## Resolved issues

- **Typed `Load()` numeric drift (fixed 2026-05-02).** mm-typed integer
  fields on `ContainerData`, `ContainerSettingsData`, and `OptionValue`
  were relaxed to `double` so JSON values written with fractional precision
  by the visualizer round-trip cleanly. `Load()` now throws
  `InvalidOperationException` on parse failure instead of silently
  returning null — failures are loud. Use `LoadAsJson()` for tools that
  don't need typed access (e.g. PurgeSchema).
