using System.Text.Json;

namespace SSISDependencyScanner;

public sealed class EnvironmentReplacementsConfig
{
    public List<ValueReplacement> ServerReplacements { get; set; } = [];
    public List<ValueReplacement> DatabaseReplacements { get; set; } = [];
}

public sealed class ValueReplacement
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
}

/// <summary>Directly replaces DEV/STG server and database names with PROD names.</summary>
public static class EnvironmentReplacer
{
    public static EnvironmentReplacementsConfig Load(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Replacement configuration was not found.", path);
        var config = JsonSerializer.Deserialize<EnvironmentReplacementsConfig>(File.ReadAllText(path),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Replacement JSON is empty or invalid.");
        Validate(config.ServerReplacements, "server");
        Validate(config.DatabaseReplacements, "database");
        return config;
    }

    public static void Apply(ScanResult result, EnvironmentReplacementsConfig? config)
    {
        if (config is null) return; // No config: keep names exactly as discovered.
        foreach (var d in result.Dependencies)
        {
            d.Server = Replace(d.Server, config.ServerReplacements);
            d.Database = Replace(d.Database, config.DatabaseReplacements);
        }
        foreach (var c in result.Connections)
        {
            c.Server = Replace(c.Server, config.ServerReplacements);
            c.Database = Replace(c.Database, config.DatabaseReplacements);
            c.SafeConnectionString = Replace(c.SafeConnectionString, config.ServerReplacements);
            c.SafeConnectionString = Replace(c.SafeConnectionString, config.DatabaseReplacements);
        }
    }

    private static string Replace(string? value, List<ValueReplacement> replacements)
    {
        var result = value ?? "";
        foreach (var item in replacements)
            result = result.Replace(item.From.Trim(), item.To.Trim(), StringComparison.OrdinalIgnoreCase);
        return result;
    }

    private static void Validate(List<ValueReplacement> items, string kind)
    {
        foreach (var item in items)
            if (string.IsNullOrWhiteSpace(item.From) || string.IsNullOrWhiteSpace(item.To))
                throw new InvalidDataException($"Every {kind} replacement requires non-empty From and To values.");
        var duplicate = items.GroupBy(x => x.From.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null) throw new InvalidDataException($"Duplicate {kind} replacement: {duplicate.Key}");
    }
}
