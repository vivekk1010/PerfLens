namespace PerfLens.Cli.Infrastructure;

/// <summary>
/// Loads KEY=VALUE files (dotenv style) into the process environment so ${ENV:NAME} placeholders resolve without
/// exporting secrets in the shell. Variables that are already set win, so CI secrets override local files.
/// </summary>
public static class EnvFile
{
    /// <summary>Picked up automatically when it sits next to the config file.</summary>
    public const string DefaultName = "perflens.env";

    /// <returns>Names of the variables that were set (values are never returned or logged).</returns>
    public static IReadOnlyList<string> Load(string path)
    {
        if (!File.Exists(path)) throw new UsageException($"Env file not found: {path}");
        var set = new List<string>();
        foreach (var (key, value) in Parse(File.ReadAllLines(path)))
        {
            if (Environment.GetEnvironmentVariable(key) is not null) continue;
            Environment.SetEnvironmentVariable(key, value);
            set.Add(key);
        }
        return set;
    }

    public static IEnumerable<(string Key, string Value)> Parse(IEnumerable<string> lines)
    {
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("export ", StringComparison.Ordinal)) line = line[7..].TrimStart();
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            if (value.Length >= 2 && (value[0] == '"' && value[^1] == '"' || value[0] == '\'' && value[^1] == '\''))
                value = value[1..^1];
            if (key.Length > 0 && key.All(ch => char.IsLetterOrDigit(ch) || ch == '_')) yield return (key, value);
        }
    }

    /// <summary>--env-file values first, then perflens.env next to the config (when present).</summary>
    public static IReadOnlyList<string> LoadForConfig(string? configPath, IReadOnlyList<string> explicitFiles)
    {
        var names = new List<string>();
        foreach (var f in explicitFiles) names.AddRange(Load(f));
        if (configPath is not null)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(configPath));
            var local = dir is null ? null : Path.Combine(dir, DefaultName);
            if (local is not null && File.Exists(local) && !explicitFiles.Any(f => Path.GetFullPath(f) == local))
                names.AddRange(Load(local));
        }
        return names;
    }
}
