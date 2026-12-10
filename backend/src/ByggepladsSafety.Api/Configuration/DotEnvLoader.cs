using Microsoft.Extensions.Configuration;

namespace ByggepladsSafety.Api.Configuration;

public static class DotEnvLoader
{
    public static void LoadHostValues()
    {
        var path = FindPath();
        if (path is null) return;

        foreach (var (key, value) in Read(path))
        {
            if (Environment.GetEnvironmentVariable(key) is null)
            {
                Environment.SetEnvironmentVariable(key, value);
            }
        }
    }

    public static void AddMissingValues(IConfiguration configuration)
    {
        var path = FindPath();
        if (path is null) return;

        foreach (var (key, value) in Read(path))
        {
            if (configuration[key] is null)
            {
                configuration[key] = value;
            }
        }
    }

    private static string? FindPath()
    {
        var configuredPath = Environment.GetEnvironmentVariable("DOTNET_ENV_FILE");
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            return File.Exists(configuredPath) ? configuredPath : null;
        }

        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var directory = new DirectoryInfo(start);
            while (directory is not null)
            {
                var path = Path.Combine(directory.FullName, ".env");
                if (File.Exists(path)) return path;
                directory = directory.Parent;
            }
        }

        return null;
    }

    private static IEnumerable<KeyValuePair<string, string>> Read(string path)
    {
        foreach (var rawLine in File.ReadLines(path))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("export ", StringComparison.Ordinal)) line = line[7..].TrimStart();

            var separator = line.IndexOf('=');
            if (separator <= 0) continue;

            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (key.Length == 0) continue;

            if (value.Length >= 2 &&
                ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            {
                value = value[1..^1];
            }

            yield return new KeyValuePair<string, string>(key, value);
        }
    }
}