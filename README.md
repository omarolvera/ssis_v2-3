# SSIS Dependency Scanner

A .NET 9 command-line utility that scans local or Git-hosted SSIS repositories and generates:

- `SSIS_Inventory.xlsx`
- `PROD_Dependency_Validation.sql`

## Requirements

- Windows 10/11
- .NET 9 SDK
- Git for Windows (only for remote repository scanning)
- Visual Studio Community 2026 (optional; open `SSISDependencyScanner.sln`)

## Build

```powershell
dotnet restore
dotnet build .\SSISDependencyScanner.sln -c Release
```

## Run against a local repository

```powershell
dotnet run --project .\src\SSISDependencyScanner\SSISDependencyScanner.csproj -- scan `
  --path "C:\Repos\MySSISProject" `
  --output "C:\SSISScanner\Reports"
```

## Run against a Git repository

```powershell
dotnet run --project .\src\SSISDependencyScanner\SSISDependencyScanner.csproj -- scan `
  --repo "https://dev.azure.com/ORG/PROJECT/_git/REPOSITORY" `
  --branch "main" `
  --workdir "C:\SSISScanner\Source" `
  --output "C:\SSISScanner\Reports"
```

For private repositories, configure Git Credential Manager before running.

## Important limitations and production safety

This is a static scanner. It does not execute SSIS packages, connect to SQL Server, or modify databases. Connection strings are masked in the workbook.

Static analysis cannot reliably resolve all SSIS expressions, project parameters, environment references, Script Task code, dynamically assembled SQL, stored procedure internals, synonyms, linked servers, or dependencies that exist only inside external systems. Review the `Unresolved` worksheet and warnings before treating the inventory as complete.

**Production SQL validation:** the generated SQL is a reviewable starting point, not an unattended deployment gate. Verify database context, permissions, and generated statements in a non-production environment before running against PROD. Only run read-only validation scripts approved by your DBA. The scanner does not connect to PROD.

## Supported scan scope

- `.dtsx`, `.conmgr`, and `.sql` files
- Embedded SQL statements in common SSIS XML properties
- SQL table references parsed through Microsoft ScriptDom
- Connection strings with server/database metadata

## V2.1 - DTSID-based Execute SQL Task resolution

This revision fixes the SSIS XML parsing path for Execute SQL Tasks:

- Reads `DTSID` from each `ConnectionManager` and stores it with the connection metadata.
- Builds a DTSID lookup before processing SQL tasks.
- Reads `SQLTask:Connection` from `SQLTask:SqlTaskData` and resolves it against the ConnectionManager DTSID (GUID braces are normalized).
- Reads `SQLTask:SqlStatementSource` from its XML attribute (the common SSIS serialization), with element fallback.
- Associates each extracted dependency with task name, connection manager name, and connection DTSID.
- Adds those identifiers to the `Dependencies` and `Connections` Excel worksheets.
- Emits an `Unresolved` warning when a task's connection DTSID is not present in the same DTSX XML file.

Note: a package-level or project-level connection defined in a separate `.conmgr` file is not yet globally joined to a package reference by this revision. Such references will be marked unresolved rather than silently assigned to the wrong connection. Static analysis also cannot evaluate runtime connection expressions such as `@[User::MSDB_Conn]`; the static connection string is reported when present.

## V2.1.1 – SQLCommand / SQLCommandParam coverage

The package scanner also inspects SQL text stored in SSIS component/task properties named
`SQLCommand`, `SQLCommandParam`, and `CommandText`. It supports both XML elements and
`<Property Name="...">` representations, and reads either a `Value` attribute or element text.

The Dependencies worksheet now includes `Source Property` so each dependency identifies
whether it came from `SQLTaskData.SqlStatementSource`, `SQLCommand`, `SQLCommandParam`, or
`CommandText` (the Execute SQL task source is identified by its task processing path).
Only values that look like SQL statements are passed to the T-SQL parser; unrecognized or
non-SQL parameter values are skipped. Parser failures are written to the `Unresolved` sheet.


## V2.2 – Data Flow, variables and shared connection resolution

This revision extends the V2.1.1 static analysis without executing packages or connecting to SQL Server.

### Data Flow and component SQL
- Scans SQL-bearing properties including `SqlCommand`, `SQLCommand`, `SQLCommandParam`, `CommandText`, `SqlCommandVariable`, `SqlStatementSource`, `Query`, `SqlQuery`, `SqlStatement`, `OpenRowsetVariable`, and related property names.
- Handles XML `property` / `Property` nodes, property expressions, and supported SQL-bearing attributes.
- Labels sources as `Data Flow - OLE DB Source`, `Data Flow - OLE DB Command`, `Data Flow - Component`, or `SSIS Task / Package Property` where the component metadata identifies them.
- Attempts to resolve a component's connection using `connectionManagerID`, `ConnectionID`, or `DTSID`.

### Variables and expressions
- Reads package variables and project parameter values serialized in `.dtsx`, `.dtproj`, and `.params` XML.
- Resolves known `@[User::...]`, `@[Project::...]`, `@[Package::...]`, and `$Project::...` references where a static value is present.
- Inspects SQL stored directly in variable values and values referenced through `SqlCommandVariable`-style properties.
- Preserves static SQL fragments when an expression also contains unresolved runtime tokens; marks these dependencies as dynamic and lists referenced variables.

### Shared connection managers
- Scans `.conmgr` and `.dtproj` files before `.dtsx` files.
- Builds a scan-wide connection lookup so package references to shared connection manager DTSIDs can inherit server and database metadata.
- Connection strings with resolvable package/project variable tokens are parsed for server and database. Secrets remain masked in Excel.

### Excel changes
The `Dependencies` sheet now includes `Source Kind`, `Variables Referenced`, and `Is Dynamic` in addition to `Source Property`. Review `Unresolved` for SQL that was found but could not be parsed, unknown variables, missing connection IDs, or runtime-only values.

### Static-analysis boundaries
The scanner cannot evaluate SSIS runtime environments, catalog parameter overrides, secrets, expressions dependent on execution-time values, Script Task code, external stored procedure bodies, synonyms, or SQL assembled by arbitrary custom component code. A variable's design-time value may differ from its PROD runtime value. Treat server/database fields inferred from a design-time connection as candidates to verify, not as proof of the runtime target.

## V2.3 – PROD validation scripts grouped by mapped target server

V2.3 introduced PROD validation output grouped by server. With the environment mapping section below, the scanner groups by the explicitly configured PROD target server; source DEV/STG values are never silently assumed to be PROD destinations.

### Generated files
- `PROD_Dependency_Validation.sql`: master index and execution instructions. It is not the per-server query.
- `PROD_Dependency_Validation_ByServer/<PROD_TARGET_SERVER>_PROD_Validation.sql`: one read-only validation script per mapped PROD target server.
- `SERVER_NOT_MAPPED_PROD_Validation.sql`: review-only references that do not have a configured PROD server mapping.

### How to run
1. Supply the explicit mapping JSON with `--mapping`.
2. Open the master index and identify the PROD target-server groups.
3. In SSMS, connect manually to the mapped PROD instance.
4. Open and execute only the matching per-server script on that connection.
5. Compare `ExpectedTargetServer` with `ConnectedServer` in the results.

**The scanner does not auto-connect. It uses only the explicit DEV/STG-to-PROD mapping supplied with `--mapping`; without that file, validation remains review-only.**

### Validation behavior
- Checks whether each referenced database exists on the currently connected SQL Server (`DB_ID`).
- Checks the object in the specified schema and validates the expected type where the parser supplies it (table, view, procedure, synonym, or function; generic table/view references check both table and view).
- Deduplicates identical server/database/schema/object/type references and records the number of references plus source file, task/component, SQL property, and variable context.
- Reports `PASS`, `FAIL`, `MISSING_OR_NOT_VISIBLE`, or `REVIEW_DYNAMIC`.
- Includes a separate manual-review result set for unresolved database/object references and scanner warnings.

### Important interpretation
- `PASS` means the named object exists on the SQL Server instance to which SSMS is currently connected. It does not prove column compatibility, permissions, runtime connectivity, or stored procedure internals.
- `REVIEW_DYNAMIC` means a candidate object was found in the static SQL fragment, but the SQL depends on runtime variables/expressions and must be verified against the PROD runtime value.
- `FAIL` means the database exists but the expected schema/object/type was not found.
- `MISSING_OR_NOT_VISIBLE` means the database is absent or is not visible to the current login. `FAIL` can also mean the object is not visible to the current login.
- These scripts query SQL Server catalog metadata only. They do not execute package SQL, create persistent objects, or modify application data.

The scripts require sufficient metadata visibility to see the databases and objects being checked. Validate the scripts with your DBA and in a non-production environment before production use.

## V2.3.1 – explicit DEV/STG-to-PROD environment mapping

Use `--mapping` to supply the approved environment mapping. The mapping is applied once in `Program.cs` immediately after `PackageScanner.Scan()` and before both `ExcelReportWriter.Write()` and `ProdValidationScriptWriter.Write()`. This ensures the workbook and SQL scripts use the same target values.

Example:

```powershell
dotnet run --project .\src\SSISDependencyScanner\SSISDependencyScanner.csproj -- scan `
  --path "C:\Repos\MySSISProject" `
  --output "C:\SSISScanner\Reports" `
  --mapping "C:\SSISScanner\Config\prod-environment-mapping.json"
```

Start from `samples/prod-environment-mapping.example.json` and replace every sample value with the real values approved by your DBA/deployment team. `serverMappings` maps source server names to PROD server names. `databaseMappings` optionally maps database names; use an exact `sourceServer` for server-specific database mapping or `"*"` for a database mapping shared by all source servers. If a server has no mapping, it is marked `UNMAPPED_SERVER` and is excluded from automatic PROD object checks. If a server is mapped but its database has no explicit database mapping, the source database name is retained and the status is `SERVER_MAPPED_DB_UNCHANGED` (confirm that the database name is identical in PROD).

Excel keeps `Source Server` and `Source Database` and adds `PROD Target Server`, `PROD Target Database`, and `Mapping Status` on both `Dependencies` and `Connections`. The PROD SQL files are grouped by mapped target server and validate target database names. They also report `ExpectedTargetServer` and the actual `ConnectedServer`; compare these before relying on the results. The scanner never opens a SQL connection automatically.

If `--mapping` is omitted, all PROD target fields remain unmapped and the generated per-server SQL is review-only. This is intentional to prevent accidentally treating DEV/STG names as PROD destinations.
