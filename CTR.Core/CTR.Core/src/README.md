# CTR.Core

The foundation library for the CT | Revit add-in. It owns the ExtensibleStorage schema, typed reads and writes of the option data stored in each model, the option containers and their layout, the option solver, and shared helpers (units, value codes, settings, logging) that the tools depend on.

This project is a **class library**: it registers no ribbon and doesn't implement `IExternalApplication`. The add-in (`CTR.App`) references Core through a `<ProjectReference>` and supplies the `IExternalApplication`.

## Project layout

```
CTR.Core/CTR.Core/src/
├── CTR.Core.csproj
│
├── Schema/        The data model
│   ├── SchemaConstants.cs      Schema GUID, names, section keys, SchemaVersion
│   ├── OptionCategories.cs     STR / CAB / PLB / ...
│   └── LogicGraphData.cs       Root document and every nested type
│
├── Storage/       ExtensibleStorage I/O
│   ├── ExtensibleStorageManager.cs   Raw JSON read/write (owns the schema)
│   ├── ILogicGraphStorage.cs         Typed interface
│   ├── LogicGraphStorage.cs          Default implementation
│   └── JsonNodeText.cs               JsonNode → text without JsonSerializer
│
├── Containers/    Option containers: boxes, views, census, re-association
├── Layout/        Where generated containers go
├── Solver/        Option solver pipeline, Base House, option 3D views
├── Settings/      Settings service (model settings + local overrides)
├── Compat/        Names from before the rename (read-only)
└── Common/        Units, value codes, logging
```

## Compatibility contract (do not break)

These identifiers are stored inside Revit project files. Changing one strands the data in every existing model, so bump `SchemaVersion` and migrate instead.

| Identifier        | Value                                  |
|-------------------|----------------------------------------|
| Schema GUID       | 5a491012-a678-4a88-ba3f-1209c91d916a   |
| Schema name       | CTRLogicGraphStorage                   |
| DataStorage name  | CTR_LogicGraph                         |
| Field name        | LogicGraphDataJson                     |
| Vendor ID         | CTR                                    |

Models saved before the product was renamed carry an older schema (GUID F1E2D3C4-B5A6-4789-9ABC-DEF012345678) under the old names, which are kept in `Compat/LegacyNames.cs`. `ExtensibleStorageManager` reads the current store first and falls back to the old one; the first save writes the current store and deletes the old one. Revit refuses a changed schema name or vendor under an existing GUID, which is why the rename needed a new GUID.

## Transaction rules

- `Load*`, `Get*`, `Has*`: **no transaction**, no model changes.
- `Save`, `Set*`, `Update*`, `Delete*`: **transaction required**. The caller owns the transaction.
- The solver mutates the model, so the caller wraps it.

## Typed loads

mm-based fields on `ContainerData`, `ContainerSettingsData` and `OptionValue` are `double`, so values written with fractional precision round-trip cleanly. `Load()` throws `InvalidOperationException` when the stored JSON can't be parsed instead of returning null. Use `LoadAsJson()` for tools that don't need typed access (for example Purge Schema).
