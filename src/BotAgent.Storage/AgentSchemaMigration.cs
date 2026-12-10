using Microsoft.Data.Sqlite;

namespace BotAgent.Adapters.Persistence;

/// <summary>Phase A (v16), Phase B (v17), Phase C (v18), Phase D (v19), and Naming Retirement (v20) forward schema migrations.</summary>
internal static class AgentSchemaMigration
{
    internal static void Apply(SqliteConnection connection)
        => ApplyEmbeddedScript(connection, "BotAgent.Schema.host.agent.15-16.up.sql", "agent_schema_v16_resource_missing", 16);

    internal static void ApplyV17(SqliteConnection connection)
        => ApplyEmbeddedScript(connection, "BotAgent.Schema.host.agent.16-17.up.sql", "agent_schema_v17_resource_missing", 17);

    internal static void ApplyV18(SqliteConnection connection)
        => ApplyEmbeddedScript(connection, "BotAgent.Schema.host.agent.17-18.up.sql", "agent_schema_v18_resource_missing", 18);

    internal static void ApplyV19(SqliteConnection connection)
        => ApplyEmbeddedScript(connection, "BotAgent.Schema.host.agent.18-19.up.sql", "agent_schema_v19_resource_missing", 19);

    internal static void ApplyV20(SqliteConnection connection)
        => ApplyEmbeddedScript(connection, "BotAgent.Schema.host.naming.19-20.up.sql", "naming_schema_v20_resource_missing", 20);

    private static void ApplyEmbeddedScript(SqliteConnection connection, string resourceName, string missingError, int version)
    {
        using var stream = typeof(AgentSchemaMigration).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidDataException(missingError);
        using var reader = new StreamReader(stream);
        AppDatabase.Exec(connection, reader.ReadToEnd());
        AppDatabase.SetSchemaVersion(connection, version);
    }
}
