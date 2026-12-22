using IntegrationTests;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Weasel.Core;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Postgresql;

namespace PostgresqlTests;

public class recoverable_incoming_compliance_6894 : RecoverableIncomingCompliance
{
    private const string SchemaName = "recoverable_6894";

    public override async Task<IHost> BuildCleanHost()
    {
        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);
                opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
            }).StartAsync();
    }

    public override async Task BackdateAsync(Envelope envelope, TimeSpan age)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await conn.CreateCommand(
                $"update {SchemaName}.wolverine_incoming_envelopes set \"timestamp\" = now() - make_interval(secs => :secs::int) where id = :id")
            .With("secs", (int)age.TotalSeconds)
            .With("id", envelope.Id)
            .ExecuteNonQueryAsync();
    }
}

/// <summary>
/// GH-6894. The same rows when the stale index is not provisioned (ProvisionInboxStaleTimeIndex = false): the queries do
/// not depend on it
/// </summary>
public class recoverable_incoming_compliance_without_the_stale_index_6894 : RecoverableIncomingCompliance
{
    private const string SchemaName = "recoverable_noidx_6894";

    public override async Task<IHost> BuildCleanHost()
    {
        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);
                opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
                opts.Durability.ProvisionInboxStaleTimeIndex = false;
            }).StartAsync();
    }

    public override async Task BackdateAsync(Envelope envelope, TimeSpan age)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await conn.CreateCommand(
                $"update {SchemaName}.wolverine_incoming_envelopes set \"timestamp\" = now() - make_interval(secs => :secs::int) where id = :id")
            .With("secs", (int)age.TotalSeconds)
            .With("id", envelope.Id)
            .ExecuteNonQueryAsync();
    }
}
