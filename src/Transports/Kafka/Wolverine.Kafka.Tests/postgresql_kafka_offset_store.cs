using IntegrationTests;
using Npgsql;
using Shouldly;
using Wolverine.Kafka.Postgresql;

namespace Wolverine.Kafka.Tests;

// GH-3478 leg 2: the first real IKafkaOffsetStore, backed by PostgreSQL.
// Requires the PostgreSQL instance from Servers.PostgresConnectionString
// (docker compose up postgresql), like the other PostgreSQL tests.
public class postgresql_kafka_offset_store : IAsyncLifetime
{
    private readonly string _schemaName =
        "kafka_offsets_" + Guid.NewGuid().ToString("N")[..16];

    private PostgresqlKafkaOffsetStore createStore() =>
        new(Servers.PostgresConnectionString, _schemaName);

    private static KafkaOffsetStoreKey key(string? tenantId = null,
        string groupId = "group-1", string broker = "broker-1") =>
        new(broker, tenantId, groupId);

    [Fact]
    public async Task round_trip_and_key_isolation()
    {
        await using var store = createStore();
        var partitions = new[] { ("orders", 0), ("orders", 1), ("payments", 0) };

        (await store.LoadAsync(key(), partitions, CancellationToken.None))
            .ShouldBeEmpty();

        await store.StoreAsync(key(), [
            new KafkaStoredOffset("orders", 0, 42),
            new KafkaStoredOffset("orders", 1, 7)
        ], CancellationToken.None);
        await store.StoreAsync(key(tenantId: "tenant-a"), [
            new KafkaStoredOffset("orders", 0, 100)
        ], CancellationToken.None);
        await store.StoreAsync(key(groupId: "group-2"), [
            new KafkaStoredOffset("orders", 0, 55)
        ], CancellationToken.None);

        var loaded = await store.LoadAsync(key(), partitions, CancellationToken.None);
        loaded.OrderBy(x => x.Topic).ThenBy(x => x.Partition).ShouldBe([
            new KafkaStoredOffset("orders", 0, 42),
            new KafkaStoredOffset("orders", 1, 7)
        ]);

        (await store.LoadAsync(key(tenantId: "tenant-a"), partitions,
            CancellationToken.None)).Single().NextOffset.ShouldBe(100);
        (await store.LoadAsync(key(groupId: "group-2"), partitions,
            CancellationToken.None)).Single().NextOffset.ShouldBe(55);
        (await store.LoadAsync(key(broker: "broker-2"), partitions,
            CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact]
    public async Task stored_offset_never_moves_backwards()
    {
        await using var store = createStore();
        var partitions = new[] { ("orders", 0) };

        await store.StoreAsync(key(), [new KafkaStoredOffset("orders", 0, 42)],
            CancellationToken.None);
        await store.StoreAsync(key(), [new KafkaStoredOffset("orders", 0, 10)],
            CancellationToken.None);
        (await store.LoadAsync(key(), partitions, CancellationToken.None))
            .Single().NextOffset.ShouldBe(42);

        await store.StoreAsync(key(), [new KafkaStoredOffset("orders", 0, 43)],
            CancellationToken.None);
        (await store.LoadAsync(key(), partitions, CancellationToken.None))
            .Single().NextOffset.ShouldBe(43);
    }

    [Fact]
    public async Task concurrent_first_use_creates_the_table_once()
    {
        var stores = Enumerable.Range(0, 4).Select(_ => createStore()).ToArray();
        try
        {
            await Task.WhenAll(stores.Select((store, i) => store.StoreAsync(key(),
                [new KafkaStoredOffset("orders", i, i + 1)],
                CancellationToken.None).AsTask()));

            var loaded = await stores[0].LoadAsync(key(),
                [("orders", 0), ("orders", 1), ("orders", 2), ("orders", 3)],
                CancellationToken.None);
            loaded.Count.ShouldBe(4);
        }
        finally
        {
            foreach (var store in stores)
            {
                await store.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task empty_inputs_are_no_ops()
    {
        await using var store = createStore();
        await store.StoreAsync(key(), [], CancellationToken.None);
        (await store.LoadAsync(key(), [], CancellationToken.None)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("bad-name")]
    [InlineData("1starts_with_digit")]
    [InlineData("schema;drop table")]
    [InlineData("")]
    public void rejects_non_identifier_schema_and_table_names(string name)
    {
        Should.Throw<ArgumentException>(() =>
            new PostgresqlKafkaOffsetStore(Servers.PostgresConnectionString, name));
        Should.Throw<ArgumentException>(() =>
            new PostgresqlKafkaOffsetStore(Servers.PostgresConnectionString,
                tableName: name));
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await using var connection = new NpgsqlConnection(Servers.PostgresConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"drop schema if exists \"{_schemaName}\" cascade";
        await command.ExecuteNonQueryAsync();
    }
}
