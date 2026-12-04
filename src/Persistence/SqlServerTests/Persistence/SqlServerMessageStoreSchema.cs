using IntegrationTests;
using Microsoft.Data.SqlClient;
using Weasel.SqlServer;

namespace SqlServerTests.Persistence;

/// <summary>
/// GH-6157. A schema of its own for <see cref="SqlServerMessageStoreTests" />, unique to this test run. The class used
/// the shared <c>receiver</c> schema, so two SqlServerTests processes against one SQL Server (two sessions or lanes
/// on one machine) counted each other's rows, claimed each other's envelopes and deadlocked on the same tables. CI
/// never saw it because it runs one suite per runner.
/// </summary>
/// <remarks>
/// The schema is dropped when the class is done. A run that is killed first leaves it behind, so a schema of this
/// shape with nothing created in it for a day is swept on the way in
/// </remarks>
public class SqlServerMessageStoreSchema : IAsyncLifetime
{
    private const string Prefix = "receiver_run_";

    public string Name { get; } = Prefix + Guid.NewGuid().ToString("N")[..8];

    public async ValueTask InitializeAsync()
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();

        var abandoned = new List<string>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "select s.name from sys.schemas s where s.name like @prefix and len(s.name) = @length " +
                // Never a schema another run has only just created and not filled yet
                "and exists (select 1 from sys.objects o where o.schema_id = s.schema_id) " +
                "and not exists (select 1 from sys.objects o where o.schema_id = s.schema_id " +
                "and o.create_date > dateadd(day, -1, getdate()))";
            cmd.Parameters.AddWithValue("prefix", Prefix.Replace("_", "[_]") + "%");
            cmd.Parameters.AddWithValue("length", Name.Length);

            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) abandoned.Add(reader.GetString(0));
        }

        foreach (var schema in abandoned)
        {
            await conn.DropSchemaAsync(schema);
        }

        await conn.CloseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync(Name);
        await conn.CloseAsync();
    }
}
