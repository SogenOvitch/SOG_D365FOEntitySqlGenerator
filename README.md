# D365 Entity → SQL Generator

A Windows desktop tool (WPF, .NET 8) that reads **Dynamics 365 Finance & Operations** data-entity metadata directly from a local `PackagesLocalDirectory` and generates a ready-to-adapt **T-SQL `SELECT`** that mirrors the entity: the datasource joins, the field-to-column mapping (`Source.Field AS EntityField`), company (`DataAreaId`) filtering, date-effectivity, per-field import/edit annotations, and a primary-key row index.

It was built to speed up **data migrations into D365** — instead of opening an entity in Visual Studio and hand-writing the joins and field mappings for every entity you need to stage and import, you pick the entity and get the scaffold instantly, then repoint the `FROM` tables to your source/staging database.

> Migration context: the generated table names are the AOT/D365 names (which for an AX2012 source are mostly identical). You do the final edits to point them at your actual source tables, or extend the tool with source-profile mappings later.

---

## Demo

![alt text](screenshots/01_select.png)
![alt text](screenshots/02_from_joins.png)

## Features

- **Metadata-driven.** Parses `AxDataEntityView` and `AxTable` XML from `PackagesLocalDirectory` — no running AOS, database, or Visual Studio required. The reading itself comes from the [`D365KnowledgeBase.Metadata`](https://www.nuget.org/packages/D365KnowledgeBase.Metadata) package.
- **Search** by entity name, root datasource table, or any datasource table (three dropdowns).
- **VS-style entity tree** showing the datasource hierarchy and the fields.
- **Entity label.** The entity node and the SQL header (`-- Label   :`) show the entity's label reference and its en-US text, e.g. `CustCustomerV3Entity (@AccountsReceivable:CustCustomerV3EntityLabel = Customers V3)`, legacy ids (`@SYS4006424`) included. A label that is plain text is shown as is, a reference missing from its label file as `= <label not found>`. Resolution comes from the [`D365KnowledgeBase.Labels`](https://www.nuget.org/packages/D365KnowledgeBase.Labels) package.
- **Generated `SELECT`** with:
  - Datasource **aliases = entity datasource names** (so multiple datasources over the same table stay distinct).
  - **Joins** resolved from the entity query the way the platform's own SQL views show: explicit field pairs, then the table relation, base tables included. Without `UseRelations` the named relation is looked up on the parent's side first, then the child's, then by `RelatedTableRole`; with `UseRelations` (also when the datasource has no relation at all) the child's relation to its parent is used. A relation picked by table where a name matched nothing, or among several candidates, is flagged `(verify)`. Checked against the entity views of a devbox: 98.6% of the joins match. `JoinMode` mapped to `INNER JOIN` / `LEFT JOIN`.
  - **`DataAreaId`** woven into joins and the root `WHERE` for company-specific tables (`SaveDataPerCompany`), nested entities and views, skipped for global ones. Under a global root, a joined table links to its nearest company-specific parent, else to `@DataAreaId`; a nested entity or view with no company-specific parent is read across companies, as the entity's SQL view does.
  - **Physical SQL names.** A field named after a keyword uses its real column (`Plan` → `Plan_`, `Comment` → `Comment_`), an output alias T-SQL reserves is bracketed (`AS [Key]`), and `TableId`, which is not a SQL column, becomes `InstanceRelationType` on inheritance tables or an `@TableId_<Table>` variable elsewhere.
  - **Datasource ranges** added to the relevant `ON` / `WHERE`, translated from X++ range syntax and typed by the field: lists (`A, B` → `IN`, `!A, !B` → `NOT IN`), `a..b` → `BETWEEN`, `>a`, `abc*` → `LIKE`, `""` → `= ''`, `!""` → `<> ''`, dates, and enum values written by name or label. A range in parentheses is either an X++ boolean expression (`(A.Field == 0) || (B.Field != "")` → SQL) or a call to a helper method, which is evaluated when its body is a single static return (`SysQuery::value(tableNum(X))`, `strFmt`, `enum2int`...); table and field ids become `@TableId_<Table>` / `@FieldId_<Table>_<Field>` header variables. `lessThanUtcNow()`, `lessThanDate(n)` and the like compare with `@DateExecution`. Anything that needs the X++ runtime (lists, sets, parameters, queries) stays as a comment.
  - **Date-effectivity**: `ApplyDateFilter` datasources get `@DateExecution BETWEEN ValidFrom AND ValidTo`.
  - **Fields grouped by datasource**, in tree order, indented by depth, entity field order preserved, blank line between groups.
  - **Computed / view-method fields** flagged and pushed to the end (`NULL AS …`).
  - **Root system fields** last, all `RDD_`: `CreatedDateTime` / `ModifiedDateTime` when the root table or one of its base tables keeps them, then `RecId` as the very last field (root tables only, not views or nested entities).
  - **Derived tables.** A table that extends another has no SQL table, so `FROM` / `JOIN` target the root of its hierarchy, keeping the datasource alias, and filter on `InstanceRelationType` (`IN (...)` for an intermediate or abstract table). Table ids differ per environment: the header lists each `@TableId_<Table>` the script uses as a commented `DECLARE` to fill in.
  - **Primary-key row index.** The whole query is wrapped in an outer `SELECT` that adds `ROW_NUMBER() OVER (PARTITION BY <key> ORDER BY <key>) AS RDD_INDEX_DISTINCT` as the first column (from the entity's `PrimaryKey`), followed by `*`. See [Primary-key row index](#primary-key-row-index).
- **Import annotations.** Fields not importable on create are prefixed **`RDD_`** with a parenthetical reason. A field is flagged when `AllowEditOnCreate = No` in **any** of three places — entity field, staging table field, target (backing) table field or one of its base tables — or when the entity is read-only. An explicit `AllowEditOnCreate = Yes` on the entity or staging field overrides the levels below it, and a field of a read-only datasource stays importable when its table authorizes it, or its nested entity within the **Nested levels** set in the top bar (default `1`, `0` = none); both keep the restriction as an end-of-line comment, without the prefix. An explicit `Yes` over a table `No` on a writable datasource also gets `verify: no skipDataSourceValidateField` when the entity's own code doesn't skip that validation, because the import can then still reject a non-default value.
- **Tree signalling.** Red nodes for read-only entities, read-only datasources, and entities not enabled for data management (no staging table).
- **Datasource filters in the tree.** A datasource that carries query ranges or date-effectivity shows a non-checkable, expandable **Filters** subnode listing each filter (e.g. `EmploymentType = Employee`, `@DateExecution BETWEEN ValidFrom AND ValidTo`).
- **Toggle datasources** on/off with checkboxes: a disabled datasource (and its children) is dimmed in the tree and dropped from the generated SQL, which regenerates instantly.
- **SQL pane** with syntax highlighting, **Ctrl+F** find (with match count and highlight), **Copy** and **Save as** (`.sql`, defaulting to the entity name).
- **Font multiplier** in the top bar (default `1.2`, `1` = WPF's normal size, from 0.5 to 4): scales every text of the window, the SQL editor included, and is remembered between launches.
- **Dark theme.**

---

## Requirements

- Windows
- [.NET 8 SDK](https://dotnet.microsoft.com/download) (or the .NET 8 Desktop Runtime to run a published build)
- A local D365 F&O `PackagesLocalDirectory` (typically on a developer VM, e.g. `C:\AOSService\PackagesLocalDirectory` or `K:\AosService\PackagesLocalDirectory`)

## Build & run

```bash
dotnet build
dotnet run --project D365EntitySqlGenerator
```

Or build the portable version: `.\publish.ps1` writes `publish\single\D365EntitySqlGenerator.exe`, one
self-contained file (win-x64) that runs without .NET installed, plus the same as a zipped folder for machines that
block programs unpacking to `%TEMP%`.

The dark theme, the settings file and the window placement come from the
[WpfKit](https://www.nuget.org/packages/WpfKit) package, shared with the author's other WPF tools.

## Usage

1. Click **Browse…** and select your `PackagesLocalDirectory`. The path is remembered per machine; on a new box you select it again.
2. The tool scans the folder and builds a datasource search index in the background (cached, so subsequent launches are instant).
3. Type in the search box; pick an entity from one of the three dropdowns (by entity name / root datasource / datasource under root).
4. Read the tree on the left and the generated SQL on the right. Untick datasources you don't want. **Copy** or **Save as** the script.

The generated SQL uses two parameters your ETL is expected to supply:

- `@DataAreaId` — the company to migrate.
- `@DateExecution` — the as-of date for date-effective datasources (typically `GETUTCDATE()`).

## How joins are resolved

For each embedded datasource the tool determines the `ON` conditions by, in order:

1. an explicit `Field` / `RelatedField` pair on the entity relation;
2. a table relation whose **name** matches the `JoinRelationName` (on the child or parent table);
3. a table relation whose **`RelatedTableRole`** matches;
4. as a fallback, the single relation between the two datasource tables — emitted with a `-- note: … (verify)` because it is a best guess;
5. otherwise a `-- TODO` marker so you can complete it by hand.

**Nested entities** (a datasource whose table is itself another entity) are kept opaque: they are emitted with their own name and fields and a `-- nested entity` comment, on the assumption that you stage those entities beforehand.

## Primary-key row index

The whole generated query is wrapped so the first output column is a deterministic per-key row number, handy for de-duplication and staging:

```sql
SELECT
    ROW_NUMBER() OVER(
        PARTITION BY <primary-key fields> -- Insert key fields here --
        ORDER BY <primary-key fields> -- Insert order fields here --
    ) AS RDD_INDEX_DISTINCT,
    *
FROM (
    <the entity query>
) AS RDD_SOURCE
```

The key fields come from the entity's `PrimaryKey` → `AxDataEntityViewKey` → `AxDataEntityViewKeyField`, referenced by their **output column name** (so an `RDD_`-prefixed key column stays valid). `PARTITION BY` and `ORDER BY` are both pre-filled with the key fields and keep their placeholder comments so you can adjust the ordering by hand. Edge cases are annotated:

- **No primary key** → `PARTITION BY 1` / `ORDER BY (SELECT NULL)`, flagged `-- Missing primary key index`. (`ORDER BY (SELECT NULL)` is used because SQL Server rejects a constant such as `ORDER BY 1` inside a window `ORDER BY`.)
- **A key field on a datasource you toggled off** (so its column isn't in the subquery) is kept in `PARTITION BY` and the line is flagged `-- Missing field in primary key index`.

## Where settings live

- `%AppData%\D365EntitySqlGenerator\settings.json` — the remembered `PackagesLocalDirectory`, font multiplier (`FontScale`), nested levels (`NestedEntityLevels`) and the window's size, position and maximized state (`Window`; a monitor that is gone opens it centred).
- `%AppData%\D365EntitySqlGenerator\index-cache.json` — the cached datasource search index (keyed to the packages path; use **Re-index** to rebuild it).
- `%AppData%\D365EntitySqlGenerator\label-cache.json` — which en-US label file each label file id points to, so the scan of every label file descriptor (a few seconds) only runs once. Keyed to the packages path; **Re-index** rebuilds it too. Label texts themselves are read fresh from the label files at each launch.
- `%AppData%\D365EntitySqlGenerator\inheritance-cache.json` — the table inheritance hierarchies, so the scan of every table only runs once. Keyed to the packages path; **Re-index** rebuilds it too.

## Project layout

```
D365EntitySqlGenerator/
├─ Converters/   the font-scale converter
├─ Models/       the search index entry
├─ Services/     settings, metadata index + search cache, label and inheritance caches, SQL names, join & editability resolvers, SQL generator
├─ ViewModels/   MVVM (main view model, tree nodes)
└─ Views/        MainWindow, SQL highlighter
```

The dark theme comes from the [WpfKit](https://www.nuget.org/packages/WpfKit) package.

The metadata model and its reading — `AxTable` and `AxDataEntityView` parsers, the name → file index, the lookup that
finds the table relation behind a named join, the label text of a reference — come from the NuGet packages
[`D365KnowledgeBase.Metadata`](https://www.nuget.org/packages/D365KnowledgeBase.Metadata),
[`D365KnowledgeBase.Labels`](https://www.nuget.org/packages/D365KnowledgeBase.Labels) and
[`D365KnowledgeBase.Devbox`](https://www.nuget.org/packages/D365KnowledgeBase.Devbox). This tool keeps what it does with them:
the search index, the caches, the SQL, the `RDD_` editability rules, how a label is displayed.

## Limitations / notes

- Generated table names are AOT names; repoint the `FROM` side to your source for anything that differs.
- Enum values in joins and ranges are written as integers with an end-of-line comment naming them (`= 1  -- NoYes::Yes`). The integers of an **extensible** enum differ per environment, so the header lists each `@Enum_<Enum>_<Value>` as a commented `DECLARE` to fill in from `ENUMVALUETABLE`.
- Table and field ids differ per environment: fill the header's `@TableId_<Table>` from `TABLEIDTABLE` and `@FieldId_<Table>_<Field>` from `SQLDICTIONARY`.
- On a system table with no metadata (e.g. `UserInfo`) a range word is compared as text; a negated one stays a comment.
- Named relations resolved by the table-pair fallback are marked `(verify)`; a join with no key link stays visible as `ON 1 = 1 -- TODO`, because it multiplies rows.
- Table **extensions** and full **entity recursion** are not currently merged/expanded (nested entities are kept opaque by design).

## License

[MIT](LICENSE)
