using System.Text;

namespace SSISDependencyScanner;

/// <summary>Writes read-only object checks grouped by the already-replaced server name.</summary>
public static class ProdValidationScriptWriter
{
    public static IReadOnlyList<string> Write(ScanResult result, string path)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Output path is required.", nameof(path));
        var fullPath = Path.GetFullPath(path);
        var outputDirectory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(outputDirectory);

        // Consolidate every ETL-related dependency into the single PRDETL script:
        // either the resolved server name or the database name contains "ETL".
        var groups = result.Dependencies
            .GroupBy(d => IsPrdEtl(d) ? "PRDETL" : Normalize(d.Server), StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase).ToList();
        var perServerDirectory = Path.Combine(outputDirectory, "PROD_Dependency_Validation_ByServer");
        Directory.CreateDirectory(perServerDirectory);
        foreach (var oldFile in Directory.GetFiles(perServerDirectory, "*_PROD_Validation.sql")) File.Delete(oldFile);

        var generated = new List<string>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var server = group.Key;
            var stem = string.IsNullOrWhiteSpace(server) ? "SERVER_NOT_RESOLVED" : SafeFileName(server);
            var unique = stem; var suffix = 2;
            while (!usedNames.Add(unique)) unique = $"{stem}_{suffix++}";
            var serverPath = Path.Combine(perServerDirectory, $"{unique}_PROD_Validation.sql");
            WriteServerScript(group.ToList(), result.Warnings, server, serverPath);
            generated.Add(serverPath);
        }
        WriteMasterIndex(result, generated, fullPath);
        generated.Insert(0, fullPath);
        return generated;
    }

    private static void WriteMasterIndex(ScanResult result, IReadOnlyList<string> scripts, string path)
    {
        using var w = NewWriter(path);
        w.WriteLine("-- SSIS Dependency Scanner V2.3.4 - PROD validation scripts");
        w.WriteLine("-- Names in these files are the final values after optional direct DEV/STG -> PROD replacements.");
        w.WriteLine("-- Open the per-server script matching the PROD server and execute it in SSMS.");
        w.WriteLine("-- READ-ONLY: checks database/object metadata; does not execute application SQL.");
        w.WriteLine($"-- Dependencies discovered: {result.Dependencies.Count}");
        w.WriteLine($"-- Scanner warnings: {result.Warnings.Count}");
        w.WriteLine("-- Per-server scripts:");
        foreach (var script in scripts) w.WriteLine($"-- {Path.GetFileName(script)}");
    }

    private static void WriteServerScript(List<Dependency> dependencies, List<ScanWarning> warnings, string server, string path)
    {
        var runnable = dependencies.Where(d => !string.IsNullOrWhiteSpace(d.Database) && !string.IsNullOrWhiteSpace(d.ObjectName))
            .GroupBy(d => new { Database = d.Database.Trim(), Schema = string.IsNullOrWhiteSpace(d.Schema) ? "dbo" : d.Schema.Trim(), Object = d.ObjectName.Trim(), Type = NormalizeType(d.ObjectType) })
            .Select(g => new { g.Key.Database, g.Key.Schema, g.Key.Object, g.Key.Type, Dynamic = g.Any(x => x.IsDynamic), Count = g.Count(), Details = string.Join("; ", g.Select(SourceDescription).Distinct(StringComparer.OrdinalIgnoreCase).Take(12)) })
            .OrderBy(x => x.Database, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Schema, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Object, StringComparer.OrdinalIgnoreCase).ToList();
        var review = dependencies.Where(d => string.IsNullOrWhiteSpace(d.Database) || string.IsNullOrWhiteSpace(d.ObjectName)).ToList();

        using var w = NewWriter(path);
        w.WriteLine("-- SSIS Dependency Scanner V2.3.4");
        w.WriteLine($"-- PROD SERVER: {Comment(server)}");
        w.WriteLine("-- Connect to this server in SSMS before running this script.");
        w.WriteLine("-- READ-ONLY: checks database/schema/object metadata only.");
        w.WriteLine("SET NOCOUNT ON;");
        w.WriteLine("DECLARE @Results TABLE (DatabaseName nvarchar(512), SchemaName nvarchar(512), ObjectName nvarchar(512), ExpectedObjectType nvarchar(100), Status nvarchar(50), ValidationMessage nvarchar(2000) NULL, ReferenceCount int, SourceDetails nvarchar(max));");
        w.WriteLine("DECLARE @Review TABLE (DatabaseName nvarchar(512) NULL, SchemaName nvarchar(512) NULL, ObjectName nvarchar(512) NULL, Reason nvarchar(max), SourceDetails nvarchar(max));");
        w.WriteLine();

        int i = 0;
        foreach (var d in runnable)
        {
            i++;
            var db = Lit(d.Database); var schema = Lit(d.Schema); var obj = Lit(d.Object); var type = Lit(d.Type); var details = Lit(d.Details);
            var found = $"@Found{i}"; var predicate = BuildTypePredicate(d.Type);
            var checkSql = $"USE {Q(d.Database)}; SELECT @found = CASE WHEN EXISTS (SELECT 1 FROM sys.objects o INNER JOIN sys.schemas s ON s.schema_id=o.schema_id WHERE s.name=N'{schema}' AND o.name=N'{obj}' AND {predicate}) THEN 1 ELSE 0 END;";
            var sqlVariable = $"@CheckSql{i}";
            var errorVariable = $"@CheckError{i}";
            w.WriteLine($"-- {i}. {d.Database}.{d.Schema}.{d.Object} | references: {d.Count}");
            w.WriteLine($"DECLARE {found} bit = 0;");
            w.WriteLine($"DECLARE {errorVariable} nvarchar(2000) = NULL;");
            w.WriteLine($"IF DB_ID(N'{db}') IS NOT NULL");
            w.WriteLine("BEGIN TRY");
            w.WriteLine($"    DECLARE {sqlVariable} nvarchar(max) = N'{Lit(checkSql)}';");
            w.WriteLine($"    EXEC sys.sp_executesql {sqlVariable}, N'@found bit OUTPUT', @found={found} OUTPUT;");
            w.WriteLine("END TRY");
            w.WriteLine("BEGIN CATCH");
            w.WriteLine($"    SET {errorVariable} = LEFT(ERROR_MESSAGE(), 2000);");
            w.WriteLine("END CATCH;");
            w.WriteLine("INSERT INTO @Results VALUES (");
            w.WriteLine($" N'{db}', N'{schema}', N'{obj}', N'{type}',");
            w.WriteLine($" CASE WHEN DB_ID(N'{db}') IS NULL THEN 'MISSING_OR_NOT_VISIBLE' WHEN {errorVariable} IS NOT NULL THEN 'CHECK_ERROR' WHEN {found}=1 AND {(d.Dynamic ? "1=1" : "1=0")} THEN 'REVIEW_DYNAMIC' WHEN {found}=1 THEN 'PASS' ELSE 'FAIL' END,");
            w.WriteLine($" {errorVariable}, {d.Count}, N'{details}');");
            w.WriteLine();
        }
        foreach (var d in review)
        {
            var reason = string.IsNullOrWhiteSpace(d.Database) ? "Database name could not be resolved." : "Object name could not be resolved statically.";
            if (d.IsDynamic) reason += " SQL depends on runtime/dynamic values.";
            w.WriteLine($"INSERT INTO @Review VALUES (NULLIF(N'{Lit(d.Database)}',N''), NULLIF(N'{Lit(d.Schema)}',N''), NULLIF(N'{Lit(d.ObjectName)}',N''), N'{Lit(reason)}', N'{Lit(SourceDescription(d))}');");
        }
        foreach (var warning in warnings.Where(x => string.IsNullOrWhiteSpace(x.File) || dependencies.Any(d => d.SourceFile.Equals(x.File, StringComparison.OrdinalIgnoreCase))))
            w.WriteLine($"INSERT INTO @Review (Reason, SourceDetails) VALUES (N'{Lit(warning.Message)}', N'{Lit(warning.File)}');");
        w.WriteLine();
        w.WriteLine("SELECT DatabaseName, SchemaName, ObjectName, ExpectedObjectType, Status, ValidationMessage, ReferenceCount, SourceDetails FROM @Results ORDER BY DatabaseName, SchemaName, ObjectName;");
        w.WriteLine("SELECT DatabaseName, SchemaName, ObjectName, Reason, SourceDetails FROM @Review ORDER BY DatabaseName, SchemaName, ObjectName;");
        w.WriteLine("SELECT COUNT(*) AS TotalObjectsChecked, SUM(CASE WHEN Status='PASS' THEN 1 ELSE 0 END) AS PassedObjects, SUM(CASE WHEN Status IN ('FAIL','MISSING_OR_NOT_VISIBLE','CHECK_ERROR') THEN 1 ELSE 0 END) AS FailedObjects, SUM(CASE WHEN Status='REVIEW_DYNAMIC' THEN 1 ELSE 0 END) AS DynamicReviewObjects FROM @Results;");
        w.WriteLine("-- PASS: object exists. FAIL: database exists but object/schema/type was not found or is not visible to this login.");
        w.WriteLine("-- MISSING_OR_NOT_VISIBLE: database is absent or not visible. CHECK_ERROR: SQL Server returned an execution error; see ValidationMessage. REVIEW_DYNAMIC: verify runtime SQL values.");
    }

    private static string BuildTypePredicate(string type)
    {
        var types = type.ToUpperInvariant() switch
        {
            "TABLE" => new[] { "U" }, "VIEW" => new[] { "V" }, "PROCEDURE" or "PROC" or "STORED PROCEDURE" => new[] { "P", "PC" },
            "SYNONYM" => new[] { "SN" }, "FUNCTION" => new[] { "FN", "IF", "TF", "FS", "FT" }, "TABLE/VIEW" or "" => new[] { "U", "V" }, _ => Array.Empty<string>()
        };
        return types.Length == 0 ? "o.is_ms_shipped=0" : "o.type IN (" + string.Join(",", types.Select(t => "'" + t + "'")) + ")";
    }
    private static string NormalizeType(string? value) => string.IsNullOrWhiteSpace(value) ? "TABLE/VIEW" : value.Trim();
    private static string Normalize(string? value) => (value ?? "").Trim();
    private static bool IsPrdEtl(Dependency d) =>
        (d.Server?.Contains("ETL", StringComparison.OrdinalIgnoreCase) ?? false) ||
        (d.Database?.Contains("ETL", StringComparison.OrdinalIgnoreCase) ?? false);
    private static string SourceDescription(Dependency d) => $"{d.SourceFile}{(string.IsNullOrWhiteSpace(d.TaskName) ? "" : " / " + d.TaskName)}{(string.IsNullOrWhiteSpace(d.SourceProperty) ? "" : " / " + d.SourceProperty)} (line {d.Line})";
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
