using IntegrationTests;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Weasel.SqlServer;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.SqlServer;
using Wolverine.Transports;

namespace SqlServerTests.Persistence;

/// <summary>
/// GH-6306. <see cref="DatabaseEnvelopeTransaction" />'s eager idempotency check caught every exception and returned
/// false, so a storage failure was reported as a duplicate message. And a message handled inline by
/// <c>InvokeAsync()</c> has no destination, so its Handled row failed SQL Server's NOT NULL received_at column.
/// </summary>
public class Bug_6306_eager_idempotency_in_a_database_envelope_transaction : IAsyncLifetime
{
    private const string Schema = "gh6306";
    private IHost _host = null!;
    private IMessageDatabase _database = null!;

    public async ValueTask InitializeAsync()
    {
        await using (var conn = new SqlConnection(Servers.SqlServerConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await conn.DropSchemaAsync(Schema, TestContext.Current.CancellationToken);
        }

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, Schema);
            }).StartAsync(TestContext.Current.CancellationToken);

        _database = (IMessageDatabase)_host.Services.GetRequiredService<IMessageStore>();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync(TestContext.Current.CancellationToken);
        _host.Dispose();
    }

    private async Task<bool> eagerCheckAsync(Envelope envelope)
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();

        var transaction = new DatabaseEnvelopeTransaction(_database, tx);
        var ok = await transaction.TryMakeEagerIdempotencyCheckAsync(envelope, new DurabilitySettings(),
            CancellationToken.None);

        if (ok) await tx.CommitAsync();
        return ok;
    }

    [Fact]
    public async Task an_envelope_handled_inline_gets_its_handled_row()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Destination = null;

        (await eagerCheckAsync(envelope)).ShouldBeTrue();

        var persisted = (await _database.Admin.AllIncomingAsync()).Single(x => x.Id == envelope.Id);
        persisted.Status.ShouldBe(EnvelopeStatus.Handled);
        persisted.Destination.ShouldBe(TransportConstants.UnknownDestination);
    }

    [Fact]
    public async Task a_duplicate_is_still_a_duplicate()
    {
        var envelope = ObjectMother.Envelope();
        (await eagerCheckAsync(envelope)).ShouldBeTrue();

        envelope.WasPersistedInInbox = false;
        (await eagerCheckAsync(envelope)).ShouldBeFalse();
    }

    [Fact]
    public async Task a_storage_failure_surfaces_as_the_real_error()
    {
        // message_type is varchar(250): this envelope cannot be stored, and that is no duplicate
        var envelope = ObjectMother.Envelope();
        envelope.MessageType = new string('x', 300);

        var ex = await Should.ThrowAsync<SqlException>(() => eagerCheckAsync(envelope));
        ex.Number.ShouldNotBeOneOf(2627, 2601);
    }
}
