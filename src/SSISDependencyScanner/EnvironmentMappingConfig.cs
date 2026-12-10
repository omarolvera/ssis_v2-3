using System.Text.Json;

namespace SSISDependencyScanner;

public sealed class EnvironmentMappingConfig
{
    public List<ServerEnvironmentMapping> ServerMappings { get; set; } = [];
    public List<DatabaseEnvironmentMapping> DatabaseMappings { get; set; } = [];
}

public sealed class ServerEnvironmentMapping
{
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
}

public sealed class DatabaseEnvironmentMapping
{
    // Use the source server to disambiguate databases with the same name on different servers.
    // Use "*" when the database mapping is identical regardless of source server.
    public string SourceServer { get; set; } = "*";
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
}

public static class EnvironmentMapper
{
    public static EnvironmentMappingConfig Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Mapping file path is required.", nameof(path));
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("Environment mapping file was not found.", fullPath);
        var json = File.ReadAllText(fullPath);
        var config = JsonSerializer.Deserialize<EnvironmentMappingConfig>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (config is null) throw new InvalidDataException("Environment mapping JSON is empty or invalid.");
        Validate(config);
        return config;
    }

    public static void Apply(ScanResult result, EnvironmentMappingConfig? config)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (config is null)
        {
            foreach (var d in result.Dependencies)
            {
                d.TargetServer = "";
                d.TargetDatabase = "";
                d.MappingStatus = "UNMAPPED_NO_CONFIG";
            }
            foreach (var c in result.Connections)
            {
                c.TargetServer = "";
                c.TargetDatabase = "";
                c.MappingStatus = "UNMAPPED_NO_CONFIG";
            }
            result.Warnings.Add(new ScanWarning
            {
                Severity = "WARNING",
                File = "Environment mapping",
                Message = "No --mapping JSON was supplied. PROD target server/database fields were intentionally left unmapped; generated PROD SQL will contain review items only."
            });
            return;
        }

        foreach (var d in result.Dependencies)
        {
            Map(d.Server, d.Database, config, out var targetServer, out var targetDatabase, out var status);
            d.TargetServer = targetServer;
            d.TargetDatabase = targetDatabase;
            d.MappingStatus = status;
        }

        foreach (var c in result.Connections)
        {
            Map(c.Server, c.Database, config, out var targetServer, out var targetDatabase, out var status);
            c.TargetServer = targetServer;
            c.TargetDatabase = targetDatabase;
            c.MappingStatus = status;
        }

        var unmapped = result.Dependencies.Count(d => !string.Equals(d.MappingStatus, "MAPPED", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(d.MappingStatus, "SERVER_MAPPED_DB_UNCHANGED", StringComparison.OrdinalIgnoreCase));
        if (unmapped > 0)
        {
            result.Warnings.Add(new ScanWarning
            {
                Severity = "WARNING",
                File = "Environment mapping",
                Message = $"{unmapped} dependencies do not have a complete PROD server/database mapping. They will be listed for manual review and excluded from automatic object checks."
            });
        }
    }

    private static void Map(string sourceServer, string sourceDatabase, EnvironmentMappingConfig config,
        out string targetServer, out string targetDatabase, out string status)
    {
        targetServer = "";
        targetDatabase = "";
        status = "UNMAPPED_SERVER";

        var serverMap = config.ServerMappings.FirstOrDefault(x => Eq(x.Source, sourceServer));
        if (serverMap is null || string.IsNullOrWhiteSpace(serverMap.Target)) return;
        targetServer = serverMap.Target.Trim();

        if (string.IsNullOrWhiteSpace(sourceDatabase))
        {
            status = "UNMAPPED_DATABASE";
            return;
        }

        var databaseMap = config.DatabaseMappings.FirstOrDefault(x =>
            Eq(x.Source, sourceDatabase) && Eq(x.SourceServer, sourceServer))
            ?? config.DatabaseMappings.FirstOrDefault(x => Eq(x.Source, sourceDatabase) && x.SourceServer.Trim() == "*");

        targetDatabase = databaseMap is null ? sourceDatabase.Trim() : databaseMap.Target.Trim();
        if (string.IsNullOrWhiteSpace(targetDatabase))
        {
            status = "UNMAPPED_DATABASE";
            return;
        }

        status = databaseMap is null ? "SERVER_MAPPED_DB_UNCHANGED" : "MAPPED";
    }

    private static bool Eq(string? left, string? right) =>
        string.Equals((left ?? "").Trim(), (right ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

    private static void Validate(EnvironmentMappingConfig config)
    {
        foreach (var m in config.ServerMappings)
            if (string.IsNullOrWhiteSpace(m.Source) || string.IsNullOrWhiteSpace(m.Target))
                throw new InvalidDataException("Every server mapping requires non-empty Source and Target values.");

        foreach (var m in config.DatabaseMappings)
            if (string.IsNullOrWhiteSpace(m.Source) || string.IsNullOrWhiteSpace(m.Target))
                throw new InvalidDataException("Every database mapping requires non-empty Source and Target values.");

        var duplicateServers = config.ServerMappings
            .GroupBy(x => x.Source.Trim(), StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicateServers is not null)
            throw new InvalidDataException($"Duplicate source server mapping: {duplicateServers.Key}");

        var duplicateDatabases = config.DatabaseMappings
            .GroupBy(x => $"{x.SourceServer.Trim()}|{x.Source.Trim()}", StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicateDatabases is not null)
            throw new InvalidDataException($"Duplicate source database mapping: {duplicateDatabases.Key}");
    }
}
