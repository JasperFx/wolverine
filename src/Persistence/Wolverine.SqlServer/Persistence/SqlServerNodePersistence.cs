using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using JasperFx.Core;
using Microsoft.Data.SqlClient;
using Weasel.Core;
using Weasel.SqlServer;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Durability;
using Wolverine.Runtime.Agents;
using Wolverine.Transports;
using Wolverine.SqlServer.Util;
using CommandExtensions = Weasel.Core.CommandExtensions;

namespace Wolverine.SqlServer.Persistence;

internal class SqlServerNodePersistence : DatabaseConstants, INodeAgentPersistence
{
    public static string LeaderLockId = "9999999";

    private readonly DatabaseSettings _settings;
    private readonly IMessageDatabase _database;
    private readonly DbObjectName _nodeTable;
    private readonly DbObjectName _assignmentTable;
    private readonly int _lockId;
    private readonly DbObjectName _restrictionTable;
    private readonly DurabilitySettings _durability;

    public SqlServerNodePersistence(DatabaseSettings settings, IMessageDatabase database,
        DurabilitySettings durability)
    {
        _settings = settings;
        _database = database;
        _durability = durability;
        var schemaName = settings.SchemaName ?? "dbo";
        _nodeTable = new DbObjectName(schemaName, DatabaseConstants.NodeTableName);
        _assignmentTable = new DbObjectName(schemaName, DatabaseConstants.NodeAssignmentsTableName);
        _lockId = schemaName.GetDeterministicHashCode();
        _restrictionTable = new DbObjectName(schemaName, DatabaseConstants.AgentRestrictionsTableName);
    }

    // GH-4593 / GH-5193: load_factor is always provisioned since 7.0 (SqlServerMessageStore.AllObjects), but advertising
    // load stays opt-in, and with AlwaysProvisionOptionalSchemaObjects off the column only exists behind this flag, so
    // every statement naming it is gated on it too -- otherwise an un-migrated database (AutoCreate.None,
    // or no DDL rights) fails node startup on an invalid column name. Read live rather than captured:
    // this is constructed before the flag is reliably set.
    private bool advertisesLoad => _durability.CapacityAwareAssignment;

    private string nodeColumns => advertisesLoad ? $"{NodeColumns}, {LoadFactor}" : NodeColumns;

    // marten#6420, ported from PostgresqlNodePersistence: the capabilities this node has read, by their hash and length.
    // There is one for each projection of each tenant, and every node reads those of all the others on every heartbeat,
    // while they hardly ever change. The database only sends what this node doesn't have yet. Nodes of one release have
    // the same ones, so they share a list. The hash is the first 8 bytes of the SHA-256 of the stored text, and the
    // length is its DATALENGTH, so that a 64-bit collision between two lists of different lengths can't hand a node the
    // wrong list.
    private IReadOnlyDictionary<CapabilitiesKey, Uri[]> _knownCapabilities = new Dictionary<CapabilitiesKey, Uri[]>();

    internal readonly record struct CapabilitiesKey(long Hash, long Length);

    // Test hook: lets a test plant a cache entry, e.g. one with a known hash but the wrong length
    internal IReadOnlyDictionary<CapabilitiesKey, Uri[]> KnownCapabilities
    {
        get => _knownCapabilities;
        set => _knownCapabilities = value;
    }

    private const string CapabilitiesHash = "capabilities_hash";
    private const string CapabilitiesLength = "capabilities_length";

    // The known keys go in ONE parameter, "|hash:length|hash:length|", so the command text never changes with how many
    // there are (plan cache) and can't run into the 2,100 parameter limit. The column list is spelled out: readNodeAsync
    // reads the first seven by position, and the capabilities are read by name. A NULL column hashes as the empty text
    // it means.
    private string selectNodes =>
        $"select {Id}, {NodeNumber}, {Description}, {Uri}, {Started}, {HealthCheck}, {Version}, " +
        $"case when charindex(concat('|', known.{CapabilitiesHash}, ':', known.{CapabilitiesLength}, '|'), @known) > 0 then null else {Capabilities} end as {Capabilities}" +
        (advertisesLoad ? $", {LoadFactor}" : string.Empty) +
        $", known.{CapabilitiesHash}, known.{CapabilitiesLength} from {_nodeTable} " +
        $"cross apply (select cast(substring(hashbytes('SHA2_256', coalesce({Capabilities}, N'')), 1, 8) as bigint) as {CapabilitiesHash}, " +
        $"datalength(coalesce({Capabilities}, N'')) as {CapabilitiesLength}) known";

    private static SqlParameter knownCapabilitiesParameter(IReadOnlyDictionary<CapabilitiesKey, Uri[]> known)
    {
        var builder = new StringBuilder("|");
        foreach (var key in known.Keys)
        {
            builder.Append(key.Hash.ToString(CultureInfo.InvariantCulture))
                .Append(':')
                .Append(key.Length.ToString(CultureInfo.InvariantCulture))
                .Append('|');
        }

        // varchar(max) always, so the parameter's declared type doesn't vary with its length either
        return new SqlParameter("@known", SqlDbType.VarChar, -1) { Value = builder.ToString() };
    }

    private async Task<List<WolverineNode>> readNodesAsync(DbDataReader reader,
        IReadOnlyDictionary<CapabilitiesKey, Uri[]> known, CancellationToken cancellationToken)
    {
        var nodes = new List<WolverineNode>();
        var current = new Dictionary<CapabilitiesKey, Uri[]>();
        var hashOrdinal = reader.GetOrdinal(CapabilitiesHash);
        var lengthOrdinal = reader.GetOrdinal(CapabilitiesLength);
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = new CapabilitiesKey(
                await reader.GetFieldValueAsync<long>(hashOrdinal, cancellationToken),
                await reader.GetFieldValueAsync<long>(lengthOrdinal, cancellationToken));

            // The database withheld the list exactly when both the hash and the length are known
            if (!current.TryGetValue(key, out var capabilities) && !known.TryGetValue(key, out capabilities))
            {
                capabilities = await readCapabilitiesAsync(reader);
            }

            current[key] = capabilities;
            nodes.Add(await readNodeAsync(reader, capabilities));
        }

        // Only what is still in use, so that this doesn't grow with every release
        _knownCapabilities = current;

        return nodes;
    }

    public bool AdvertisesNodeLoad => true;

    public async Task ClearAllAsync(CancellationToken cancellationToken)
    {
        await using var conn = _settings.CreateSqlConnection();
        await conn.OpenAsync(cancellationToken);

        await using var cmd = conn.CreateCommand($"delete from {_nodeTable}");
        await cmd.ExecuteNonQueryAsync(cancellationToken);

        await conn.CloseAsync();
    }

    public async Task<int> PersistAsync(WolverineNode node, CancellationToken cancellationToken)
    {
        await using var conn = _settings.CreateSqlConnection();
        await conn.OpenAsync(cancellationToken);

        var raw = await persistNode(conn, node, cancellationToken);

        await conn.CloseAsync();

        return (int)raw;
    }

    private async Task<object> persistNode(SqlConnection conn, WolverineNode node, CancellationToken cancellationToken)
    {
        // GH-3165: join capabilities with a newline, NOT a comma. SQL Server has no array column type
        // (unlike Postgres, which stores capabilities as text[]), so we serialize to a single delimited
        // string. A comma is unsafe because an agent capability URI can legitimately contain a comma —
        // an event-subscription agent URI embeds the DatabaseId, and a SQL Server DatabaseId's server name
        // is "host,port" (e.g. "localhost,1434"). Comma-splitting then shredded one URI into invalid
        // fragments and threw on read. A newline can never appear in a Uri.ToString() (it would be
        // percent-encoded), so it is a safe delimiter.
        var strings = node.Capabilities.Select(x => x.ToString()).Join("\n");

        await using var cmd = conn.CreateCommand($"insert into {_nodeTable} (id, uri, capabilities, description, version, health_check) OUTPUT Inserted.node_number values (@id, @uri, @capabilities, @description, @version, @now) ")
            .With("id", node.NodeId)
            .With("now", _durability.Clock.GetUtcNow())
            .With("uri", (node.ControlUri ?? TransportConstants.LocalUri).ToString()).With("description", node.Description)
            .With("capabilities", strings)
            .With("version", node.Version.ToString());

        var raw = await cmd.ExecuteScalarAsync(cancellationToken);
        return raw;
    }

    public async Task DeleteAsync(Guid nodeId, int assignedNodeNumber)
    {
        await using (var conn = _settings.CreateSqlConnection())
        {
            await conn.OpenAsync();
            await CommandExtensions.CreateCommand(conn, $"delete from {_nodeTable} where id = @id")
                .With("id", nodeId)
                .ExecuteNonQueryAsync();
            await conn.CloseAsync();
        }

        // GH-6142: the node's envelopes go back to any node by key, not with an update that seeks the owner index,
        // which deadlocked with mark-as-handled. The GH-4739 `owner_id <> 0` clause is in that release's predicate
        await _database.Admin.ReleaseAllOwnershipAsync(assignedNodeNumber);
    }

    public async Task<IReadOnlyList<WolverineNode>> LoadAllNodesAsync(CancellationToken cancellationToken)
    {
        var known = _knownCapabilities;

        await using var conn = _settings.CreateSqlConnection();
        await conn.OpenAsync(cancellationToken);

        await using var cmd = conn.CreateCommand($"{selectNodes};select {Id}, {NodeId}, {Started} from {_assignmentTable}");
        cmd.Parameters.Add(knownCapabilitiesParameter(known));

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var nodes = await readNodesAsync(reader, known, cancellationToken);

        var dict = nodes.ToDictionary(x => x.NodeId);

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var agentId = new Uri(await reader.GetFieldValueAsync<string>(0, cancellationToken));
            var nodeId = await reader.GetFieldValueAsync<Guid>(1, cancellationToken);

            dict[nodeId].ActiveAgents.Add(agentId);
        }

        await reader.CloseAsync();
        await conn.CloseAsync();

        return nodes;
    }

    public async Task PersistAgentRestrictionsAsync(IReadOnlyList<AgentRestriction> restrictions,
        CancellationToken cancellationToken)
    {
        // No changes to persist. Compiling/executing an empty BatchBuilder yields a single command with
        // an empty CommandText, which throws "CommandText property has not been initialized" — so no-op
        // instead. The empty case happens on an idempotent restriction apply (no delta). See wolverine#3252.
        if (restrictions.Count == 0) return;

        var builder = new BatchBuilder();
        foreach (var restriction in restrictions)
        {
            builder.StartNewCommand();

            if (restriction.Type == AgentRestrictionType.None)
            {
                builder.Append($"delete from {_restrictionTable} where id = ");
                builder.AppendParameter(restriction.Id);
            }
            else
            {
                builder.Append($"delete from {_restrictionTable} where id = ");
                builder.AppendParameter(restriction.Id);
                builder.StartNewCommand();
                builder.Append(
                    $"insert into {_restrictionTable} (id, uri, type, node) values (");
                builder.AppendParameters(restriction.Id, restriction.AgentUri.ToString(), restriction.Type.ToString(), restriction.NodeNumber);
                builder.Append(")");
            }
        }

        await using var batch = builder.Compile();
        await using var conn = _settings.CreateSqlConnection();
        await conn.OpenAsync(cancellationToken);
        batch.Connection = conn;
        await batch.ExecuteNonQueryAsync(cancellationToken);
        await conn.CloseAsync();
    }

    public async Task<NodeAgentState> LoadNodeAgentStateAsync(CancellationToken cancellationToken)
    {
        var restrictions = new List<AgentRestriction>();
        var known = _knownCapabilities;

        await using var conn = _settings.CreateSqlConnection();
        await conn.OpenAsync(cancellationToken);

        await using var cmd = conn.CreateCommand(
            $"{selectNodes};select {Id}, {NodeId}, {Started} from {_assignmentTable};select id, uri, type, node from {_restrictionTable}");
        cmd.Parameters.Add(knownCapabilitiesParameter(known));

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var nodes = await readNodesAsync(reader, known, cancellationToken);
        
        var dict = nodes.ToDictionary(x => x.NodeId);
        
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var agentId = new Uri(await reader.GetFieldValueAsync<string>(0, cancellationToken));
            var nodeId = await reader.GetFieldValueAsync<Guid>(1, cancellationToken);
        
            dict[nodeId].ActiveAgents.Add(agentId);
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = await reader.GetFieldValueAsync<Guid>(0, cancellationToken);
            var uriString = await reader.GetFieldValueAsync<string>(1, cancellationToken);
            var typeString = await reader.GetFieldValueAsync<string>(2, cancellationToken);
            var nodeNumber = await reader.GetFieldValueAsync<int>(3, cancellationToken);

            // A row this node can't read, such as a restriction type written by a newer node, is skipped
            if (AgentRestriction.TryRead(id, uriString, typeString, nodeNumber) is { } restriction)
            {
                restrictions.Add(restriction);
            }
        }
        
        await reader.CloseAsync();
        await conn.CloseAsync();

        return new(nodes, new AgentRestrictions(restrictions.ToArray()));
    }

    public async Task OverwriteHealthCheckTimeAsync(Guid nodeId, DateTimeOffset lastHeartbeatTime)
    {
        await using var conn = _settings.CreateSqlConnection();
        await conn.OpenAsync();

        await conn.CreateCommand($"update {_nodeTable} set health_check = @now where id = @id")
            .With("id", nodeId)
            .With("now", lastHeartbeatTime)
            .ExecuteNonQueryAsync();

        await conn.CloseAsync();
    }

    public async Task<WolverineNode?> LoadNodeAsync(Guid nodeId, CancellationToken cancellationToken)
    {
        await using var conn = _settings.CreateSqlConnection();
        await conn.OpenAsync(cancellationToken);

        await using var cmd = CommandExtensions.CreateCommand(conn,
                $"select {nodeColumns} from {_nodeTable} where id = @id;select id, node_id, started from {_assignmentTable} where node_id = @id;")
            .With("id", nodeId);

        WolverineNode returnValue = default!;

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            returnValue = await readNodeAsync(reader, await readCapabilitiesAsync(reader));

            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var agentId = new Uri(await reader.GetFieldValueAsync<string>(0, cancellationToken));
                returnValue.ActiveAgents.Add(agentId);
            }
        }

        await reader.CloseAsync();

        return returnValue;
    }

    public async Task<bool> MarkHealthCheckAsync(WolverineNode node, CancellationToken cancellationToken)
    {
        await using var conn = _settings.CreateSqlConnection();
        await conn.OpenAsync(cancellationToken);

        // GH-4593: the load advertisement rides the same single-statement heartbeat write, so the leader
        // never places agents against a reading older than one HealthCheckPollingTime.
        var cmd = conn.CreateCommand(advertisesLoad
                ? $"update {_nodeTable} set health_check = @now, {LoadFactor} = @load where id = @id"
                : $"update {_nodeTable} set health_check = @now where id = @id")
            .With("id", node.NodeId)
            .With("now", _durability.Clock.GetUtcNow());

        if (advertisesLoad)
        {
            cmd = cmd.With("load", (object?)node.LoadFactor ?? DBNull.Value);
        }

        var count = await cmd.ExecuteNonQueryAsync(cancellationToken);

        await conn.CloseAsync();

        // GH-3604 / D2: a miss means a peer deleted this still-live node's row; report it to the caller
        // instead of blindly re-inserting a skeleton (fresh node_number, empty capabilities) here.
        return count != 0;
    }

    public async Task ReregisterNodeAsync(WolverineNode node, CancellationToken cancellationToken)
    {
        await using var conn = _settings.CreateSqlConnection();
        await conn.OpenAsync(cancellationToken);

        // node_number is an IDENTITY column, so an explicit value requires IDENTITY_INSERT. Preserve the
        // existing number + capabilities so the resurrected row matches the identity the process still uses
        // in memory. The delete cascades any surviving assignment rows; the caller restores them.
        var strings = node.Capabilities.Select(x => x.ToString()).Join("\n");

        // GH-4593: delete-then-insert rather than an upsert, so the load column only joins the column and
        // value lists -- there is no "do update set" half to splice here.
        var loadColumn = advertisesLoad ? $", {LoadFactor}" : string.Empty;
        var loadValue = advertisesLoad ? ", @load" : string.Empty;

        var cmd = conn.CreateCommand(
                $"SET IDENTITY_INSERT {_nodeTable} ON; delete from {_nodeTable} where id = @id; insert into {_nodeTable} (id, node_number, uri, capabilities, description, version, health_check{loadColumn}) values (@id, @number, @uri, @capabilities, @description, @version, @now{loadValue}); SET IDENTITY_INSERT {_nodeTable} OFF;")
            .With("id", node.NodeId)
            .With("now", _durability.Clock.GetUtcNow())
            .With("number", node.AssignedNodeNumber)
            .With("uri", (node.ControlUri ?? TransportConstants.LocalUri).ToString())
            .With("capabilities", strings)
            .With("description", node.Description)
            .With("version", node.Version.ToString());

        if (advertisesLoad)
        {
            cmd = cmd.With("load", (object?)node.LoadFactor ?? DBNull.Value);
        }

        await cmd.ExecuteNonQueryAsync(cancellationToken);

        await conn.CloseAsync();
    }

    // By name, not by ordinal; the column is nullable, and a NULL or empty text is an empty list
    private static async Task<Uri[]> readCapabilitiesAsync(DbDataReader reader)
    {
        var ordinal = reader.GetOrdinal(Capabilities);
        if (await reader.IsDBNullAsync(ordinal)) return [];

        var capabilities = await reader.GetFieldValueAsync<string>(ordinal);

        // GH-3165: split on newline (see persistNode) — a comma can appear inside an agent URI, so it
        // is not a safe delimiter. Tolerate legacy comma-joined rows that carried no comma-bearing URI
        // by also treating a lone comma-free string as a single entry (newline-split yields one element).
        return capabilities
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => new Uri(x))
            .ToArray();
    }

    private async Task<WolverineNode> readNodeAsync(DbDataReader reader, Uri[] capabilities)
    {
        var node = new WolverineNode
        {
            NodeId = await reader.GetFieldValueAsync<Guid>(0),
            AssignedNodeNumber = await reader.GetFieldValueAsync<int>(1),
            Description = await reader.GetFieldValueAsync<string>(2),
            ControlUri = (await reader.GetFieldValueAsync<string>(3)).ToUri(),
            Started = await reader.GetFieldValueAsync<DateTimeOffset>(4),
            LastHealthCheck = await reader.GetFieldValueAsync<DateTimeOffset>(5)
        };
        
        if (!(await reader.IsDBNullAsync(6)))
        {
            var rawVersion = await reader.GetFieldValueAsync<string>(6);
            node.Version = System.Version.Parse(rawVersion);
        }

        // Each node gets its own list; the array may be shared with other nodes and with later reads
        node.Capabilities.AddRange(capabilities);

        // GH-4593: resolved by name -- a select that stops appending the column should fail loudly here
        // rather than read a wrong hard-coded ordinal.
        if (advertisesLoad)
        {
            var loadFactor = reader.GetOrdinal(LoadFactor);
            if (!await reader.IsDBNullAsync(loadFactor))
            {
                node.LoadFactor = await reader.GetFieldValueAsync<double>(loadFactor);
            }
        }

        return node;
    }

    public async Task AssignAgentsAsync(Guid nodeId, IReadOnlyList<Uri> agents, CancellationToken cancellationToken)
    {
        await using var conn = _settings.CreateSqlConnection();
        await conn.OpenAsync(cancellationToken);

        var builder = new BatchBuilder();

        foreach (var agent in agents)
        {
            builder.StartNewCommand();
            builder.Append($"delete from {_assignmentTable} where id = ");
            builder.AppendParameter(agent.ToString());
            builder.StartNewCommand();
            builder.Append($"insert into {_assignmentTable} (id, node_id) values (");
            builder.AppendParameters(agent.ToString(), nodeId);
            builder.Append(")");
        }

        await using var batch = builder.Compile();
        batch.Connection = conn;
        await batch.ExecuteNonQueryAsync(cancellationToken);

        await conn.CloseAsync();
    }

    public async Task RemoveAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
    {
        await using var conn = _settings.CreateSqlConnection();
        await conn.OpenAsync(cancellationToken);

        await conn.CreateCommand($"delete from {_assignmentTable} where id = @id and node_id = @node")
            .With("id", agentUri.ToString())
            .With("node", nodeId)
            .ExecuteNonQueryAsync(cancellationToken);

        await conn.CloseAsync();
    }

    public async Task AddAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
    {
        await using var conn = _settings.CreateSqlConnection();
        await conn.OpenAsync(cancellationToken);

        await conn.CreateCommand($"delete from {_assignmentTable} where id = @id;insert into {_assignmentTable} (id, node_id) values (@id, @node);")
            .With("id", agentUri.ToString())
            .With("node", nodeId)
            .ExecuteNonQueryAsync(cancellationToken);

        await conn.CloseAsync();
    }

    public async Task<bool> TryClaimAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
    {
        await using var conn = _settings.CreateSqlConnection();
        await conn.OpenAsync(cancellationToken);

        // GH-4407: insert only if nobody owns the agent yet -- UPDLOCK/HOLDLOCK so two claimants can't both pass
        // the NOT EXISTS -- then report whether the row is ours
        var owned = await conn.CreateCommand(
                $"insert into {_assignmentTable} (id, node_id) select @id, @node where not exists (select 1 from {_assignmentTable} with (updlock, holdlock) where id = @id);" +
                $"select count(*) from {_assignmentTable} where id = @id and node_id = @node;")
            .With("id", agentUri.ToString())
            .With("node", nodeId)
            .ExecuteScalarAsync(cancellationToken);

        await conn.CloseAsync();

        return Convert.ToInt64(owned) > 0;
    }

    public Task LogRecordsAsync(params NodeRecord[] records)
    {
        if (records.Any())
        {
            var op = new PersistNodeRecord(_settings, records);
            return _database.EnqueueAsync(op);
        }

        return Task.CompletedTask;
    }

    public async Task<IReadOnlyList<NodeRecord>> FetchRecentRecordsAsync(int count)
    {
        if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count), "Must be a positive number");

        Func<DbDataReader, Task<NodeRecord>> readRecord = async reader =>
        {
            return new NodeRecord
            {
                NodeNumber = await reader.GetFieldValueAsync<int>(0),
                RecordType = Enum.Parse<NodeRecordType>(await reader.GetFieldValueAsync<string>(1)),
                Timestamp = await reader.GetFieldValueAsync<DateTimeOffset>(2),
                Description = await reader.GetFieldValueAsync<string>(3)

            };
        };

        await using var conn = _settings.CreateSqlConnection();
        await conn.OpenAsync();

        var result = await conn.CreateCommand($"select top {count} node_number, event_name, timestamp, description from {_settings.SchemaName}.{DatabaseConstants.NodeRecordTableName} order by id desc")
            .FetchListAsync(readRecord);

        await conn.CloseAsync();

        return result;
    }

    public async Task DeleteOldNodeRecordsAsync(int retainCount)
    {
        if (retainCount <= 0) return;

        await using var conn = _settings.CreateSqlConnection();
        await conn.OpenAsync();

        await conn.CreateCommand(
                $"delete from {_settings.SchemaName}.{DatabaseConstants.NodeRecordTableName} where id not in (select top {retainCount} id from {_settings.SchemaName}.{DatabaseConstants.NodeRecordTableName} order by id desc)")
            .ExecuteNonQueryAsync();

        await conn.CloseAsync();
    }

    public Task<bool> HasLeadershipLockAsync(CancellationToken token)
    {
        return _database.AdvisoryLock.HasLockAsync(_lockId, token);
    }

    public Task<bool> TryAttainLeadershipLockAsync(CancellationToken token)
    {
        return _database.AdvisoryLock.TryAttainLockAsync(_lockId, token);
    }

    public Task ReleaseLeadershipLockAsync()
    {
        return _database.AdvisoryLock.ReleaseLockAsync(_lockId);
    }
}
