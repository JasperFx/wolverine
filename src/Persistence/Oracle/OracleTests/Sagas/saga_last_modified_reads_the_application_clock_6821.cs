using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Time.Testing;
using Oracle.ManagedDataAccess.Client;
using Shouldly;
using Wolverine;
using Wolverine.Oracle.Internals;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Sagas;

namespace OracleTests.Sagas;

/// <summary>
///     GH-6821. Oracle's lightweight saga storage wrote last_modified with SYSTIMESTAMP on update (and left it to the
///     column default on insert), while the other four providers write the application's clock. The "idle saga"
///     diagnostics compare it with a cutoff from the application's clock, so the column has to hold that clock too.
/// </summary>
[Collection("oracle")]
public class saga_last_modified_reads_the_application_clock_6821
{
    // Years away from the real clock, so nothing SYSTIMESTAMP stamps can pass for it
    private static readonly DateTimeOffset Start = new(2031, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Start);
    private readonly SagaTableDefinition _definition;
    private readonly OracleSagaSchema<OracleLightweightSaga, Guid> _schema;

    public saga_last_modified_reads_the_application_clock_6821()
    {
        var settings = new DatabaseSettings
        {
            ConnectionString = Servers.OracleConnectionString,
            SchemaName = "WOLVERINE",
            Durability = new DurabilitySettings { Clock = _clock }
        };

        _definition = new SagaTableDefinition(typeof(OracleLightweightSaga), null);
        _schema = new OracleSagaSchema<OracleLightweightSaga, Guid>(_definition, settings);
    }

    private async Task<DateTimeOffset> readLastModifiedAsync(OracleConnection conn, Guid id)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT last_modified FROM WOLVERINE.{_definition.TableName.ToUpperInvariant()} WHERE id = :id";
        cmd.Parameters.Add(new OracleParameter("id", OracleDbType.Raw) { Value = id.ToByteArray() });

        await using var reader = await cmd.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        (await reader.ReadAsync(TestContext.Current.CancellationToken)).ShouldBeTrue();
        return await reader.GetFieldValueAsync<DateTimeOffset>(0, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task insert_and_update_store_the_application_clock_in_last_modified()
    {
        await using var conn = new OracleConnection(Servers.OracleConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);

        var saga = new OracleLightweightSaga { Id = Guid.NewGuid(), Name = "Rashee Rice" };

        var tx = (OracleTransaction)await conn.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await _schema.InsertAsync(saga, tx, CancellationToken.None);
        await tx.CommitAsync(TestContext.Current.CancellationToken);

        (await readLastModifiedAsync(conn, saga.Id)).ToUniversalTime().ShouldBe(Start);

        _clock.Advance(5.Minutes());

        tx = (OracleTransaction)await conn.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await _schema.UpdateAsync(saga, tx, CancellationToken.None);
        await tx.CommitAsync(TestContext.Current.CancellationToken);

        // It used to be SYSTIMESTAMP AT TIME ZONE 'UTC'
        (await readLastModifiedAsync(conn, saga.Id)).ToUniversalTime().ShouldBe(Start.Add(5.Minutes()));
    }
}
