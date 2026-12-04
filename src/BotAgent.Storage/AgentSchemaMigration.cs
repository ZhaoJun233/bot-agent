using Microsoft.Data.Sqlite;

namespace BotAgent.Adapters.Persistence;

/// <summary>Phase A (v16 / ADR-0012) forward schema migration for persistent Agent sessions.</summary>
internal static class AgentSchemaMigration
{
    internal static void Apply(SqliteConnection connection)
    {
        using var stream = typeof(AgentSchemaMigration).Assembly.GetManifestResourceStream("BotAgent.Schema.host.agent.15-16.up.sql")
            ?? throw new InvalidDataException("agent_schema_v16_resource_missing");
        using var reader = new StreamReader(stream);
        var script = reader.ReadToEnd();
        AppDatabase.Exec(connection, script);
        AppDatabase.SetSchemaVersion(connection, 16);
    }
}
