using System.Text;

namespace SSISDependencyScanner;

/// <summary>
/// Creates one read-only validation script per mapped PROD target server.
/// Source DEV/STG values are retained for traceability but are never used as PROD targets.
/// </summary>
public static class ProdValidationScriptWriter
{
    public static IReadOnlyList<string> Write(ScanResult result, string path)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Output path is required.", nameof(path));

        var fullPath = Path.GetFullPath(path);
        var outputDirectory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(outputDirectory);

        var runnableCount = result.Dependencies.Count(d =>
            !string.IsNullOrWhiteSpace(d.TargetServer) &&
            !string.IsNullOrWhiteSpace(d.TargetDatabase) &&
            !string.IsNullOrWhiteSpace(d.ObjectName));

        // Group only by mapped PROD target. Unmapped records go into a review-only group.
        var groups = result.Dependencies
            .GroupBy(d => NormalizeServer(d.TargetServer), StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var generated = new List<string>();
        var perServerDirectory = Path.Combine(outputDirectory, "PROD_Dependency_Validation_ByServer");
        Directory.CreateDirectory(perServerDirectory);
        foreach (var oldFile in Directory.GetFiles(perServerDirectory, "*_PROD_Validation.sql"))
            File.Delete(oldFile);

        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var targetServer = group.Key;
            var fileStem = string.IsNullOrWhiteSpace(targetServer) ? "SERVER_NOT_MAPPED" : SafeFileName(targetServer);
            var uniqueStem = fileStem;
            var suffix = 2;
            while (!usedNames.Add(uniqueStem)) uniqueStem = $"{fileStem}_{suffix++}";

            var serverPath = Path.Combine(perServerDirectory, $"{uniqueStem}_PROD_Validation.sql");
            var sourceServers = string.Join(", ", group.Select(d => d.Server)
                .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase));
            WriteServerScript(group.ToList(), result.Warnings, targetServer, sourceServers, serverPath);
            generated.Add(serverPath);
        }

        WriteMasterIndex(result, generated, fullPath, runnableCount);
        generated.Insert(0, fullPath);
        return generated;
    }

    private static void WriteMasterIndex(ScanResult result, IReadOnlyList<string> serverScripts, string path, int runnableCount)
    {
        using var w = NewWriter(path);
        w.WriteLine("-- SSIS Dependency Scanner V2.3.1 - PROD validation master index (environment mapping enabled)");
        w.WriteLine("-- This file is an index, not the per-server validation query.");
        w.WriteLine("-- Per-server files are grouped by the PROD TARGET SERVER from the mapping JSON.");
        w.WriteLine("-- Original DEV/STG values are retained in Excel and in each SQL result for traceability.");
        w.WriteLine("-- No SQL connection is opened automatically. Connect in SSMS to the target PROD server named in each file.");
        w.WriteLine();
        w.WriteLine($"-- Dependencies discovered: {result.Dependencies.Count}");
        w.WriteLine($"-- Dependencies eligible for PROD object checks (mapped target server + target database + object): {runnableCount}");
        w.WriteLine($"-- Dependencies requiring manual review (unmapped target or unresolved database/object): {result.Dependencies.Count - runnableCount}");
        w.WriteLine($"-- Scanner warnings: {result.Warnings.Count}");
        w.WriteLine();
        w.WriteLine("-- Generated target-server scripts:");
        foreach (var script in serverScripts)
            w.WriteLine($"-- {Path.GetFileName(script)}");
        w.WriteLine();
        w.WriteLine("-- Execution procedure:");
        w.WriteLine("-- 1. Check the PROD Target Server and PROD Target Database values against your deployment matrix.");
        w.WriteLine("-- 2. Connect manually in SSMS to the corresponding PROD Target Server.");
        w.WriteLine("-- 3. Execute only that target server's script and verify ConnectedServer in the output.");
        w.WriteLine("-- 4. Do not execute SERVER_NOT_MAPPED_PROD_Validation.sql as an object-validation script; it is review-only.");
        w.WriteLine("-- 5. Review the ManualReview result set and the Excel Unresolved worksheet.");
    }

    private static void WriteServerScript(List<Dependency> serverDependencies, List<ScanWarning> warnings,
        string targetServer, string sourceServers, string path)
    {
        var runnableGroups = serverDependencies
            .Where(d => !string.IsNullOrWhiteSpace(d.TargetServer) &&
                        !string.IsNullOrWhiteSpace(d.TargetDatabase) &&
                        !string.IsNullOrWhiteSpace(d.ObjectName))
            .GroupBy(d => new
            {
                Database = d.TargetDatabase.Trim(),
                Schema = string.IsNullOrWhiteSpace(d.Schema) ? "dbo" : d.Schema.Trim(),
                Object = d.ObjectName.Trim(),
                Type = NormalizeObjectType(d.ObjectType)
            })
            .Select(g => new
            {
                g.Key.Database,
                g.Key.Schema,
                g.Key.Object,
                g.Key.Type,
                IsDynamic = g.Any(x => x.IsDynamic),
                ReferenceCount = g.Count(),
                SourceServers = string.Join(", ", g.Select(x => x.Server).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase)),
                Sources = string.Join("; ", g.Select(SourceDescription).Distinct(StringComparer.OrdinalIgnoreCase).Take(12))
            })
            .OrderBy(x => x.Database, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Object, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var reviewDependencies = serverDependencies
            .Where(d => string.IsNullOrWhiteSpace(d.TargetServer) ||
                        string.IsNullOrWhiteSpace(d.TargetDatabase) ||
                        string.IsNullOrWhiteSpace(d.ObjectName))
            .ToList();

        using var w = NewWriter(path);
        w.WriteLine("-- SSIS Dependency Scanner V2.3.1 - PROD dependency validation");
        w.WriteLine("-- READ-ONLY: checks database and object metadata only; does not run application SQL.");
        w.WriteLine("-- Does not create or modify persistent database objects or data.");
        w.WriteLine($"-- EXPECTED PROD TARGET SERVER: {Comment(targetServer)}");
        w.WriteLine($"-- SOURCE SERVER(S) FROM SSIS: {Comment(sourceServers)}");
        w.WriteLine("-- Connect manually to the EXPECTED PROD TARGET SERVER before execution.");
        w.WriteLine("-- ConnectedServer in the result is the actual SQL Server instance handling this session.");
        w.WriteLine("-- If EXPECTED PROD TARGET SERVER is SERVER_NOT_MAPPED, this file is review-only.");
        w.WriteLine("SET NOCOUNT ON;");
        w.WriteLine();
       
w.WriteLine("DECLARE @Results TABLE (");
w.WriteLine("    SourceServer nvarchar(max) NULL,");
w.WriteLine("    ExpectedTargetServer nvarchar(512) NULL,");
w.WriteLine("    ConnectedServer nvarchar(512) NULL,");
w.WriteLine("    DatabaseName nvarchar(512) NOT NULL,");
w.WriteLine("    SchemaName nvarchar(512) NOT NULL,");
w.WriteLine("    ObjectName nvarchar(512) NOT NULL,");
w.WriteLine("    ExpectedObjectType nvarchar(100) NOT NULL,");
w.WriteLine("    Status nvarchar(50) NOT NULL,");
w.WriteLine("    ReferenceCount int NOT NULL,");
w.WriteLine("    SourceDetails nvarchar(max) NULL");
w.WriteLine(");");

        w.WriteLine("DECLARE @Review TABLE (");
        w.WriteLine("    SourceServer nvarchar(512) NULL, ExpectedTargetServer sysname NULL, SourceDatabase sysname NULL, TargetDatabase sysname NULL,");
        w.WriteLine("    SchemaName sysname NULL, ObjectName sysname NULL, MappingStatus varchar(40) NULL, Reason nvarchar(1000) NOT NULL, SourceDetails nvarchar(2000) NULL");
        w.WriteLine(");");
        w.WriteLine();

        if (string.IsNullOrWhiteSpace(targetServer))
            w.WriteLine("-- No PROD target server mapping was supplied for this group. No object checks will be executed.");
        else if (runnableGroups.Count == 0)
            w.WriteLine("-- No dependencies in this target-server group have a mapped database and object name.");

        int index = 0;
        foreach (var d in runnableGroups)
        {
            index++;
            var dbLit = Lit(d.Database);
            var schemaLit = Lit(d.Schema);
            var objectLit = Lit(d.Object);
            var typeLit = Lit(d.Type);
            var sourceLit = Lit(d.Sources);
            var sourceServerLit = Lit(d.SourceServers);
            var targetServerLit = Lit(targetServer);
            var foundVar = $"@Found{index}";
            var databaseQuoted = Q(d.Database);
            var connectedServer = "CONVERT(nvarchar(256), SERVERPROPERTY('ServerName'))";
            var typePredicate = BuildTypePredicate(d.Type);

            w.WriteLine($"-- {index}. {d.Database}.{d.Schema}.{d.Object} | expected type: {d.Type} | references: {d.ReferenceCount}");
            w.WriteLine($"DECLARE {foundVar} bit = 0;");
            w.WriteLine($"IF DB_ID(N'{dbLit}') IS NOT NULL");
            w.WriteLine("BEGIN");
            w.WriteLine($"    EXEC {databaseQuoted}.sys.sp_executesql");
            w.WriteLine($"        N'SELECT @found = CASE WHEN EXISTS (SELECT 1 FROM sys.objects AS o INNER JOIN sys.schemas AS s ON s.schema_id = o.schema_id WHERE s.name = N''{schemaLit}'' AND o.name = N''{objectLit}'' AND {typePredicate}) THEN 1 ELSE 0 END',");
            w.WriteLine("        N'@found bit OUTPUT',");
            w.WriteLine($"        @found = {foundVar} OUTPUT;");
            w.WriteLine("END;");
            w.WriteLine("INSERT INTO @Results (SourceServer, ExpectedTargetServer, ConnectedServer, DatabaseName, SchemaName, ObjectName, ExpectedObjectType, Status, ReferenceCount, SourceDetails)");
            w.WriteLine($"VALUES (NULLIF(N'{sourceServerLit}', N''), N'{targetServerLit}', {connectedServer}, N'{dbLit}', N'{schemaLit}', N'{objectLit}', N'{typeLit}',");
            w.WriteLine($"        CASE WHEN DB_ID(N'{dbLit}') IS NULL THEN 'MISSING_OR_NOT_VISIBLE' WHEN {foundVar} = 1 AND {(d.IsDynamic ? "1=1" : "1=0")} THEN 'REVIEW_DYNAMIC' WHEN {foundVar} = 1 THEN 'PASS' ELSE 'FAIL' END,");
            w.WriteLine($"        {d.ReferenceCount}, N'{sourceLit}');");
            w.WriteLine();
        }

        foreach (var d in reviewDependencies)
        {
            var reason = string.IsNullOrWhiteSpace(d.TargetServer)
                ? "No PROD target server mapping exists for this source server."
                : string.IsNullOrWhiteSpace(d.TargetDatabase)
                    ? "PROD target database could not be resolved."
                    : "Object name could not be resolved statically.";
            if (d.IsDynamic) reason += " SQL depends on runtime/dynamic values.";
            w.WriteLine("INSERT INTO @Review (SourceServer, ExpectedTargetServer, SourceDatabase, TargetDatabase, SchemaName, ObjectName, MappingStatus, Reason, SourceDetails)");
            w.WriteLine($"VALUES (NULLIF(N'{Lit(d.Server)}',N''), NULLIF(N'{Lit(d.TargetServer)}',N''), NULLIF(N'{Lit(d.Database)}',N''), NULLIF(N'{Lit(d.TargetDatabase)}',N''), NULLIF(N'{Lit(d.Schema)}',N''), NULLIF(N'{Lit(d.ObjectName)}',N''), N'{Lit(d.MappingStatus)}', N'{Lit(reason)}', N'{Lit(SourceDescription(d))}');");
        }

        w.WriteLine();
        w.WriteLine("-- Dependencies that could not be checked automatically");
        foreach (var warning in warnings.Where(x => string.IsNullOrWhiteSpace(x.File) || serverDependencies.Any(d => d.SourceFile.Equals(x.File, StringComparison.OrdinalIgnoreCase))))
            w.WriteLine($"INSERT INTO @Review (ExpectedTargetServer, Reason, SourceDetails) VALUES (NULLIF(N'{Lit(targetServer)}',N''), LEFT(N'{Lit(warning.Message)}', 1000), LEFT(N'{Lit(warning.File)}', 2000));");
        w.WriteLine();
        w.WriteLine("-- Object-level results");
        w.WriteLine("SELECT SourceServer, ExpectedTargetServer, ConnectedServer, DatabaseName, SchemaName, ObjectName, ExpectedObjectType, Status, ReferenceCount, SourceDetails");
        w.WriteLine("FROM @Results ORDER BY DatabaseName, SchemaName, ObjectName;");
        w.WriteLine();
        w.WriteLine("-- Manual review items (unmapped environment, dynamic SQL, unresolved metadata, scanner warnings)");
        w.WriteLine("SELECT SourceServer, ExpectedTargetServer, SourceDatabase, TargetDatabase, SchemaName, ObjectName, MappingStatus, Reason, SourceDetails");
        w.WriteLine("FROM @Review ORDER BY TargetDatabase, SourceDatabase, SchemaName, ObjectName;");
        w.WriteLine();
        w.WriteLine("-- Summary");
        w.WriteLine("SELECT COUNT(*) AS TotalObjectsChecked,");
        w.WriteLine("       SUM(CASE WHEN Status = 'PASS' THEN 1 ELSE 0 END) AS PassedObjects,");
        w.WriteLine("       SUM(CASE WHEN Status IN ('FAIL','MISSING_OR_NOT_VISIBLE') THEN 1 ELSE 0 END) AS FailedObjects,");
        w.WriteLine("       SUM(CASE WHEN Status = 'REVIEW_DYNAMIC' THEN 1 ELSE 0 END) AS DynamicReviewObjects");
        w.WriteLine("FROM @Results;");
        w.WriteLine("SELECT COUNT(*) AS ManualReviewItems FROM @Review;");
        w.WriteLine();
        w.WriteLine("-- Status meanings:");
        w.WriteLine("-- PASS: object exists in the target database on the currently connected SQL Server.");
        w.WriteLine("-- FAIL: database exists, but object/schema/type was not found.");
        w.WriteLine("-- MISSING_OR_NOT_VISIBLE: database is absent or is not visible to the current login.");
        w.WriteLine("-- REVIEW_DYNAMIC: candidate object exists, but SQL is marked dynamic; verify the PROD runtime value.");
        w.WriteLine("-- Always compare ExpectedTargetServer with ConnectedServer before trusting the results.");
        w.WriteLine("-- A PASS does not prove permissions, column compatibility, stored procedure behavior, or runtime connectivity.");
    }

    private static string BuildTypePredicate(string objectType)
    {
        var types = objectType.ToUpperInvariant() switch
        {
            "TABLE" => new[] { "U" },
            "VIEW" => new[] { "V" },
            "PROCEDURE" or "PROC" or "STORED PROCEDURE" => new[] { "P", "PC" },
            "SYNONYM" => new[] { "SN" },
            "FUNCTION" => new[] { "FN", "IF", "TF", "FS", "FT" },
            "TABLE/VIEW" or "" => new[] { "U", "V" },
            _ => Array.Empty<string>()
        };

        if (types.Length == 0) return "o.is_ms_shipped = 0";
        return "o.type IN (" + string.Join(", ", types.Select(t => "''" + t + "''")) + ")";
    }

    private static string NormalizeObjectType(string? type)
    {
        var value = (type ?? "").Trim();
        return string.IsNullOrWhiteSpace(value) ? "TABLE/VIEW" : value;
    }

    private static string NormalizeServer(string? server) => (server ?? "").Trim();

    private static string SourceDescription(Dependency d)
    {
        var location = string.IsNullOrWhiteSpace(d.SourceFile) ? "unknown file" : d.SourceFile;
        var owner = string.IsNullOrWhiteSpace(d.TaskName) ? "" : $" / {d.TaskName}";
        var property = string.IsNullOrWhiteSpace(d.SourceProperty) ? "" : $" / {d.SourceProperty}";
        var kind = string.IsNullOrWhiteSpace(d.SourceKind) ? "" : $" / {d.SourceKind}";
        var vars = string.IsNullOrWhiteSpace(d.VariablesReferenced) ? "" : $" / vars: {d.VariablesReferenced}";
        return $"{location}{owner}{property}{kind}{vars} (line {d.Line})";
    }

    private static StreamWriter NewWriter(string path) => new(path, false, new UTF8Encoding(true));
    private static string Lit(string? value) => (value ?? "").Replace("'", "''");
    private static string Q(string value) => "[" + value.Replace("]", "]]", StringComparison.Ordinal) + "]";
    private static string Comment(string? value) => (value ?? "NOT RESOLVED").Replace("\r", " ").Replace("\n", " ");
    private static string SafeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(value.Select(c => invalid.Contains(c) || c is '\\' or '/' or ':' ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(safe) ? "SERVER" : safe;
    }
}
