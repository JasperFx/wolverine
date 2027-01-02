using Npgsql;

namespace Wolverine.Kafka.Postgresql;

public static class KafkaPostgresqlListenerConfigurationExtensions
{
    /// <summary>
    /// Hold this listener consumer offsets in PostgreSQL instead of
    /// committing them to Kafka (GH-3478). The offset table is opt-in:
    /// it is only created, on first use, for listeners configured here.
    /// </summary>
    public static KafkaListenerConfiguration CommitOffsetsToPostgresql(
        this KafkaListenerConfiguration configuration, string connectionString,
        string schemaName = PostgresqlKafkaOffsetStore.DefaultSchemaName,
        string tableName = PostgresqlKafkaOffsetStore.DefaultTableName)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration.CommitOffsetsToDatabase(
            new PostgresqlKafkaOffsetStore(connectionString, schemaName, tableName));
    }

    /// <summary>
    /// Hold this listener consumer offsets in PostgreSQL, reusing an
    /// existing <see cref="NpgsqlDataSource"/> owned by the caller.
    /// </summary>
    public static KafkaListenerConfiguration CommitOffsetsToPostgresql(
        this KafkaListenerConfiguration configuration, NpgsqlDataSource dataSource,
        string schemaName = PostgresqlKafkaOffsetStore.DefaultSchemaName,
        string tableName = PostgresqlKafkaOffsetStore.DefaultTableName)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration.CommitOffsetsToDatabase(
            new PostgresqlKafkaOffsetStore(dataSource, schemaName, tableName));
    }
}
