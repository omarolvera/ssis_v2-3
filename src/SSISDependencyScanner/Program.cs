namespace SSISDependencyScanner;

public static class Program
{
    public static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
            {
                PrintHelp();
                return 0;
            }

            if (!args[0].Equals("scan", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Unknown command. Use 'scan'.");

            var options = ParseOptions(args.Skip(1).ToArray());
            string source;
            if (options.TryGetValue("path", out var localPath))
            {
                source = Path.GetFullPath(localPath);
                if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);
            }
            else if (options.TryGetValue("repo", out var repo))
            {
                source = GitRepository.Prepare(repo, options.GetValueOrDefault("branch"), options.GetValueOrDefault("workdir"));
            }
            else throw new ArgumentException("Specify --path or --repo.");

            var output = Path.GetFullPath(options.GetValueOrDefault("output") ?? Path.Combine(Environment.CurrentDirectory, "reports"));
            Directory.CreateDirectory(output);

            Console.WriteLine($"Scanning: {source}");
            var result = new PackageScanner().Scan(source);

            // Apply one environment map before either report writer runs, so Excel and SQL
            // always use the same PROD target values while retaining the original DEV/STG values.
           EnvironmentReplacementsConfig? replacements = null;
            if (options.TryGetValue("replacements", out var replacementsPath)) replacements = EnvironmentReplacer.Load(replacementsPath);
            EnvironmentReplacer.Apply(result, replacements);

            var excelPath = Path.Combine(output, "SSIS_Inventory.xlsx");
            var sqlPath = Path.Combine(output, "PROD_Dependency_Validation.sql");
            ExcelReportWriter.Write(result, excelPath);
            var validationFiles = ProdValidationScriptWriter.Write(result, sqlPath);

            Console.WriteLine($"Files scanned: {result.FilesScanned}");
            Console.WriteLine($"Dependencies: {result.Dependencies.Count}");
            Console.WriteLine($"Warnings: {result.Warnings.Count}");
            Console.WriteLine($"Excel: {excelPath}");
            Console.WriteLine($"PROD SQL master index: {sqlPath}");
            Console.WriteLine($"PROD per-server scripts: {validationFiles.Count - 1} (folder: {Path.Combine(output, "PROD_Dependency_Validation_ByServer")})");
            Console.WriteLine("Review warnings and the generated SQL before running it in PROD.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ERROR: {ex.Message}");
            return 1;
        }
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--")) throw new ArgumentException($"Unexpected argument: {args[i]}");
            if (i + 1 >= args.Length || args[i + 1].StartsWith("--")) throw new ArgumentException($"Missing value for {args[i]}");
            result[args[i][2..]] = args[++i];
        }
        return result;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
        SSIS Dependency Scanner
        Usage:
          SSISDependencyScanner scan --path "C:\Repos\ETL" --output "C:\Reports" --mapping "C:\Config\prod-environment-mapping.json"
          SSISDependencyScanner scan --repo "https://.../_git/ETL" --branch "main" --workdir "C:\Work\ETL" --output "C:\Reports" --mapping "C:\Config\prod-environment-mapping.json"
        Options:
          --path       Local repository path
          --repo       Git repository URL (use instead of --path)
          --branch     Git branch (default: main)
          --workdir    Clone/update directory
          --output     Output directory (default: .\reports)
          --mapping    JSON file mapping DEV/STG source servers/databases to PROD targets
        """);
    }
}
