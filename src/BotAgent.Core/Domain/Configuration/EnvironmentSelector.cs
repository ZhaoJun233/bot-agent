namespace BotAgent.Domain.Configuration;

/// <summary>Resolves the first non-empty environment variable across explicit candidate names.</summary>
public static class EnvironmentSelector
{
    public static string? FirstNonEmpty(params string[] names)
    {
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        return null;
    }
}
