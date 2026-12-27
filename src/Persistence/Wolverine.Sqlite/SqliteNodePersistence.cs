using System.Data;
using System.Data.Common;
using System.Text.Json.Serialization;
using JasperFx.Core;
using Weasel.Core;
using Weasel.Sqlite;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Durability;
using Wolverine.Runtime.Agents;
using Wolverine.Transports;

namespace Wolverine.Sqlite;

internal class SqliteNodePersistence : DatabaseConstants, INodeAgentPersistence
{
    public static int LeaderLockId = 9999999;
    private readonly DbObjectName _assignmentTable;
    private readonly IMessageDatabase _database;
    private readonly DbDataSource _dataSource;
    private readonly int _lockId;
    private readonly DbObjectName _nodeTable;

    private readonly DatabaseSettings _settings;
    private readonly DbObjectName _restrictionTable;
    private readonly DurabilitySettings _durability;
    private readonly DbObjectName _incomingTable;
    private readonly DbObjectName _outgoingTable;
    private readonly DbObjectName _nodeRecordTable;

    public SqliteNodePersistence(DatabaseSettings settings, SqliteMessageStore database,
        DbDataSource dataSource)
    {
        _settings = settings;
        _database = database;
        _durability = database.Durability;
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        var schemaName = settings.SchemaName ?? TablePrefixing.DefaultSqliteSchemaName;

        // GH-3943: SQLite has no schemas, so the configured name prefixes these table names rather
        // than qualifying them. `main` — the default — leaves them exactly as they have always been.
        _nodeTable = new SqliteObjectName(TablePrefixing.Apply(schemaName, NodeTableName));
        _restrictionTable =
            new SqliteObjectName(TablePrefixing.Apply(schemaName, DatabaseConstants.AgentRestrictionsTableName));
        _assignmentTable = new SqliteObjectName(TablePrefixing.Apply(schemaName, NodeAssignmentsTableName));

        // GH-4668: these three were left as the bare DatabaseConstants names when GH-3943 routed
        // everything else through the prefix, so on a prefixed store they named tables that do not
        // exist -- DeleteAsync failed before it could release the departing node's envelopes, and the
        // node record table could be written but never read or trimmed.
        _incomingTable = new SqliteObjectName(TablePrefixing.Apply(schemaName, DatabaseConstants.IncomingTable));
        _outgoingTable = new SqliteObjectName(TablePrefixing.Apply(schemaName, DatabaseConstants.OutgoingTable));
        _nodeRecordTable =
            new SqliteObjectName(TablePrefixing.Apply(schemaName, DatabaseConstants.NodeRecordTableName));

        _lockId = schemaName.GetDeterministicHashCode();
    }

    // GH-4593 / GH-5193: load_factor is always provisioned since 7.0 (SqliteMessageStore.AllObjects), but advertising
    // load stays opt-in, and with AlwaysProvisionOptionalSchemaObjects off the column only exists behind this flag, so every
    // statement naming it is gated on it too -- otherwise an un-migrated database (AutoCreate.None, or no
    // DDL rights) fails node startup on "no such column". Read live rather than captured: this is
    // constructed before the flag is reliably set.
    private bool advertisesLoad => _durability.CapacityAwareAssignment;

    // GH-6821: health_check is written from the application's clock, in the same UTC text shape as datetime('now'),
    // because every comparison of it (stale nodes) is made in C# against that clock. parseUtc reads it back
    private string healthCheckNow() => _durability.Clock.GetUtcNow().UtcDateTime
        .ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    private string nodeColumns => advertisesLoad ? $"{NodeColumns}, {LoadFactor}" : NodeColumns;

    public bool AdvertisesNodeLoad => true;

    public async Task ClearAllAsync(CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // GH-3986: the assignment rows have to go explicitly. PostgreSQL and Sql Server get this from
        // the node_id foreign key's ON DELETE CASCADE, but the SQLite assignment table has no foreign
        // key -- SQLite would not enforce one anyway without PRAGMA foreign_keys=ON per connection.
        // Left behind, the rows are invisible to LoadAllNodesAsync (it only attaches an assignment to a
        // node id it actually loaded) right up until a node re-registers under the same id, which is
        // exactly the GH-3604 ejection/re-registration path -- and then it comes back owning agents it
        // was never reassigned.
        await conn.CreateCommand($"delete from {_assignmentTable};delete from {_nodeTable};")
            .ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> PersistAsync(WolverineNode node, CancellationToken cancellationToken)
    {
        // SQLite doesn't have RETURNING clause in the same way, we need to use last_insert_rowid()
        // Use the source-generated JsonSerializerContext for string[] (chunk N pattern) so the
        // round-trip through System.Text.Json is AOT-clean — no leaf-site IL2026/IL3050 suppression.
        var capabilitiesJson = System.Text.Json.JsonSerializer.Serialize(
            node.Capabilities.Select(x => x.ToString()).ToArray(),
            SqliteNodeCapabilitiesJsonContext.Default.StringArray);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // GH-5430: the store assigns the number, as every other store does with a sequence or identity column.
        // This used to write back node.AssignedNodeNumber, which is WolverineNode's default of 1, so every node in a
        // Balanced cluster was node 1: each one owned every other node's envelopes and none was ever ejected as
        // stale. One INSERT ... SELECT is atomic here because SQLite has a single writer.
        //
        // A number must not be handed out again while its old owner may come back: a node ejected as stale keeps
        // its number when it resumes and re-registers (ReregisterNodeAsync), so taking only the live rows' max
        // would give a newcomer the number of a frozen node that had the highest one. The node event records keep
        // every node's NodeStarted number (pruned oldest first, by count), so the max over both tables only moves
        // forward, like a sequence. The upper bound skips records from before GH-3698, which could carry a
        // random hash
        await using var cmd = conn.CreateCommand(
                $"insert into {_nodeTable} (id, uri, capabilities, description, version, health_check, node_number) select @id, @uri, @capabilities, @description, @version, @now, " +
                $"coalesce((select max(n) from (select max(node_number) as n from {_nodeTable} union all select max(node_number) from {_nodeRecordTable} where node_number < 1000000)), 0) + 1")
            .With("id", node.NodeId.ToString())
            .With("uri", (node.ControlUri ?? TransportConstants.LocalUri).ToString())
            .With("description", node.Description)
            .With("version", node.Version.ToString())
            .With("capabilities", capabilitiesJson)
            .With("now", healthCheckNow());

        await cmd.ExecuteNonQueryAsync(cancellationToken);

        // Get the node_number that was assigned
        await using var numberCmd = conn.CreateCommand($"select node_number from {_nodeTable} where id = @id")
            .With("id", node.NodeId.ToString());
        var raw = await numberCmd.ExecuteScalarAsync(cancellationToken);

        return Convert.ToInt32(raw);
    }

    public async Task DeleteAsync(Guid nodeId, int assignedNodeNumber)
    {
        if (_database.HasDisposed)
        {
            return;
        }

        await using var conn = await _dataSource.OpenConnectionAsync(CancellationToken.None).ConfigureAwait(false);

        // GH-3986: same missing cascade as ClearAllAsync -- delete this node's assignments by hand.
        await conn.CreateCommand(
                // GH-4739: `owner_id <> 0` for parity with the other providers. Sqlite has no owner index at
                // all, so it changes nothing here beyond keeping the statements identical across providers.
                $"delete from {_assignmentTable} where {NodeId} = @id;delete from {_nodeTable} where id = @id;update {_incomingTable} set {OwnerId} = 0 where {OwnerId} = @number and {OwnerId} <> 0;update {_outgoingTable} set {OwnerId} = 0 where {OwnerId} = @number and {OwnerId} <> 0;")
            .With("id", nodeId.ToString())
            .With("number", assignedNodeNumber)
            .ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyList<WolverineNode>> LoadAllNodesAsync(CancellationToken cancellationToken)
    {
        var nodes = new List<WolverineNode>();

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Execute first query for nodes
        await using var cmd1 = conn.CreateCommand();
        cmd1.CommandText = $"select {nodeColumns} from {_nodeTable}";
        await using var reader = await cmd1.ExecuteReaderAsync(cancellationToken);

        while (await reader.ReadAsync(cancellationToken))
        {
            var node = await readNodeAsync(reader);
            nodes.Add(node);
        }
        await reader.CloseAsync();

        var dict = nodes.ToDictionary(x => x.NodeId);

        // Execute second query for assignments
        await using var cmd2 = conn.CreateCommand();
        cmd2.CommandText = $"select {Id}, {NodeId}, {Started} from {_assignmentTable}";
        await using var reader2 = await cmd2.ExecuteReaderAsync(cancellationToken);

        while (await reader2.ReadAsync(cancellationToken))
        {
            var agentId = new Uri(await reader2.GetFieldValueAsync<string>(0, cancellationToken));
            var nodeIdStr = await reader2.GetFieldValueAsync<string>(1, cancellationToken);
            var nodeId = Guid.Parse(nodeIdStr);

            if (dict.ContainsKey(nodeId))
            {
                dict[nodeId].ActiveAgents.Add(agentId);
            }
        }
        await reader2.CloseAsync();

        await conn.CloseAsync();

        return nodes;
    }

    public async Task PersistAgentRestrictionsAsync(IReadOnlyList<AgentRestriction> restrictions,
        CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        foreach (var restriction in restrictions)
        {
            if (restriction.Type == AgentRestrictionType.None)
            {
                await conn.CreateCommand($"delete from {_restrictionTable} where id = @id")
                    .With("id", restriction.Id.ToString())
                    .ExecuteNonQueryAsync(cancellationToken);
            }
            else
            {
                await conn.CreateCommand(
                        $"insert or replace into {_restrictionTable} (id, uri, type, node) values (@id, @uri, @type, @node)")
                    .With("id", restriction.Id.ToString())
                    .With("uri", restriction.AgentUri.ToString())
                    .With("type", restriction.Type.ToString())
                    .With("node", restriction.NodeNumber)
                    .ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await conn.CloseAsync();
    }

    public async Task<NodeAgentState> LoadNodeAgentStateAsync(CancellationToken cancellationToken)
    {
        var nodes = new List<WolverineNode>();
        var restrictions = new List<AgentRestriction>();

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Load nodes
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"select {nodeColumns} from {_nodeTable}";
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var node = await readNodeAsync(reader);
                nodes.Add(node);
            }
        }

        var dict = nodes.ToDictionary(x => x.NodeId);

        // Load assignments
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"select {Id}, {NodeId}, {Started} from {_assignmentTable}";
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var agentId = new Uri(await reader.GetFieldValueAsync<string>(0, cancellationToken));
                var nodeIdStr = await reader.GetFieldValueAsync<string>(1, cancellationToken);
                var nodeId = Guid.Parse(nodeIdStr);

                if (dict.ContainsKey(nodeId))
                {
                    dict[nodeId].ActiveAgents.Add(agentId);
                }
            }
        }

        // Load restrictions
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"select id, uri, type, node from {_restrictionTable}";
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var idStr = await reader.GetFieldValueAsync<string>(0, cancellationToken);
                var id = Guid.Parse(idStr);
                var uriString = await reader.GetFieldValueAsync<string>(1, cancellationToken);
                var typeString = await reader.GetFieldValueAsync<string>(2, cancellationToken);
                var nodeNumber = await reader.GetFieldValueAsync<long>(3, cancellationToken);

                // A row this node can't read, such as a restriction type written by a newer node, is skipped
                if (AgentRestriction.TryRead(id, uriString, typeString, (int)nodeNumber) is { } restriction)
                {
                    restrictions.Add(restriction);
                }
            }
        }

        await conn.CloseAsync();

        return new(nodes, new AgentRestrictions(restrictions.ToArray()));
    }

    public async Task<WolverineNode?> LoadNodeAsync(Guid nodeId, CancellationToken cancellationToken)
    {
        if (_database.HasDisposed)
        {
            return null;
        }

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        WolverineNode? returnValue = null;

        await using (var cmd = conn.CreateCommand($"select {nodeColumns} from {_nodeTable} where id = @id")
            .With("id", nodeId.ToString()))
        {
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                returnValue = await readNodeAsync(reader);
            }
        }

        if (returnValue != null)
        {
            await using var cmd = conn.CreateCommand($"select {Id}, {NodeId}, {Started} from {_assignmentTable} where node_id = @id")
                .With("id", nodeId.ToString());

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var agentId = new Uri(await reader.GetFieldValueAsync<string>(0, cancellationToken));
                returnValue.ActiveAgents.Add(agentId);
            }
        }

        await conn.CloseAsync();

        return returnValue;
    }

    public async Task AssignAgentsAsync(Guid nodeId, IReadOnlyList<Uri> agents, CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        foreach (var agent in agents)
        {
            await conn.CreateCommand(
                    $"insert or replace into {_assignmentTable} (id, node_id) values (@id, @node)")
                .With("id", agent.ToString())
                .With("node", nodeId.ToString())
                .ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task RemoveAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await conn.CreateCommand($"delete from {_assignmentTable} where id = @id and node_id = @node")
            .With("id", agentUri.ToString())
            .With("node", nodeId.ToString())
            .ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task AddAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await conn.CreateCommand(
                $"insert or replace into {_assignmentTable} (id, node_id) values (@id, @node)")
            .With("id", agentUri.ToString())
            .With("node", nodeId.ToString())
            .ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> TryClaimAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        // GH-4407: insert only if nobody owns the agent yet, then report whether the row is ours
        await conn.CreateCommand(
                $"insert or ignore into {_assignmentTable} (id, node_id) values (@id, @node)")
            .With("id", agentUri.ToString())
            .With("node", nodeId.ToString())
            .ExecuteNonQueryAsync(cancellationToken);

        var owned = await conn.CreateCommand(
                $"select count(*) from {_assignmentTable} where id = @id and node_id = @node")
            .With("id", agentUri.ToString())
            .With("node", nodeId.ToString())
            .ExecuteScalarAsync(cancellationToken);

        return Convert.ToInt64(owned) > 0;
    }

    public async Task OverwriteHealthCheckTimeAsync(Guid nodeId, DateTimeOffset lastHeartbeatTime)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(CancellationToken.None).ConfigureAwait(false);
        await conn.CreateCommand($"update {_nodeTable} set health_check = @now where id = @id")
            .With("id", nodeId.ToString())
            .With("now", lastHeartbeatTime.ToString("O"))
            .ExecuteNonQueryAsync();
    }

    public async Task<bool> MarkHealthCheckAsync(WolverineNode node, CancellationToken token)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(token).ConfigureAwait(false);
        // GH-4593: the load advertisement rides the same single-statement heartbeat write, so the leader
        // never places agents against a reading older than one HealthCheckPollingTime.
        var cmd = conn.CreateCommand(advertisesLoad
                ? $"update {_nodeTable} set health_check = @now, {LoadFactor} = @load where id = @id"
                : $"update {_nodeTable} set health_check = @now where id = @id")
            .With("id", node.NodeId.ToString())
            .With("now", healthCheckNow());

        if (advertisesLoad)
        {
            // bound as a real double, not a string: this column is compared numerically
            cmd = cmd.With("load", (object?)node.LoadFactor ?? DBNull.Value);
        }

        var count = await cmd.ExecuteNonQueryAsync(token);

        // GH-3604 / D2: a miss means a peer deleted this still-live node's row; report it to the caller
        // instead of blindly re-inserting a skeleton (empty capabilities) here.
        return count != 0;
    }

    public async Task ReregisterNodeAsync(WolverineNode node, CancellationToken token)
    {
        // SQLite's node_number is a plain INTEGER that PersistAsync already fills explicitly, so preserving
        // the existing number + capabilities is a straight upsert on the node id.
        var capabilitiesJson = System.Text.Json.JsonSerializer.Serialize(
            node.Capabilities.Select(x => x.ToString()).ToArray(),
            SqliteNodeCapabilitiesJsonContext.Default.StringArray);

        await using var conn = await _dataSource.OpenConnectionAsync(token).ConfigureAwait(false);

        // GH-4593: an upsert, so the load column is spliced into three places -- column list, values list,
        // and the do-update set list.
        var loadColumn = advertisesLoad ? $", {LoadFactor}" : string.Empty;
        var loadValue = advertisesLoad ? ", @load" : string.Empty;
        var loadUpdate = advertisesLoad ? $", {LoadFactor} = @load" : string.Empty;

        var cmd = conn.CreateCommand(
                $"insert into {_nodeTable} (id, uri, capabilities, description, version, node_number, health_check{loadColumn}) values (@id, @uri, @capabilities, @description, @version, @node_number, @now{loadValue}) on conflict(id) do update set uri = @uri, capabilities = @capabilities, description = @description, version = @version, node_number = @node_number, health_check = @now{loadUpdate}")
            .With("id", node.NodeId.ToString())
            .With("now", healthCheckNow())
            .With("uri", (node.ControlUri ?? TransportConstants.LocalUri).ToString())
            .With("description", node.Description)
            .With("version", node.Version.ToString())
            .With("capabilities", capabilitiesJson)
            .With("node_number", node.AssignedNodeNumber);

        if (advertisesLoad)
        {
            cmd = cmd.With("load", (object?)node.LoadFactor ?? DBNull.Value);
        }

        await cmd.ExecuteNonQueryAsync(token);
    }

    public Task LogRecordsAsync(params NodeRecord[] records)
    {
        if (records.Length == 0)
        {
            return Task.CompletedTask;
        }

        var op = new PersistNodeRecord(_settings, records);
        return _database.EnqueueAsync(op);
    }

    public async Task<IReadOnlyList<NodeRecord>> FetchRecentRecordsAsync(int count)
    {
        if (count <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Must be a positive number");
        }

        var records = new List<NodeRecord>();

        await using var conn = await _dataSource.OpenConnectionAsync(CancellationToken.None).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand($"select node_number, event_name, timestamp, description from {_nodeRecordTable} order by id desc LIMIT @limit")
            .With("limit", count);

        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            records.Add(new NodeRecord
            {
                NodeNumber = Convert.ToInt32(await reader.GetFieldValueAsync<long>(0)),
                RecordType = Enum.Parse<NodeRecordType>(await reader.GetFieldValueAsync<string>(1)),
                Timestamp = parseUtc(await reader.GetFieldValueAsync<string>(2)),
                Description = await reader.GetFieldValueAsync<string>(3)
            });
        }

        return records;
    }

    // GH-3701: the row cap that bounds the node record table alongside the age sweep. Without this the
    // store fell through to the interface's no-op default and only the age bound applied.
    public async Task DeleteOldNodeRecordsAsync(int retainCount)
    {
        if (retainCount <= 0) return;

        await using var conn = await _dataSource.OpenConnectionAsync(CancellationToken.None).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand(
                $"delete from {_nodeRecordTable} where id not in (select id from {_nodeRecordTable} order by id desc limit @retain)")
            .With("retain", retainCount);

        await cmd.ExecuteNonQueryAsync();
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

    /// <summary>
    /// GH-5430: datetime('now') is UTC text with no offset. DateTimeOffset.Parse alone gave it the machine's offset,
    /// so west of Greenwich every health check looked hours in the future and no node was ever stale. Text written
    /// with an offset (OverwriteHealthCheckTimeAsync writes ISO 8601) keeps its own.
    /// </summary>
    private static DateTimeOffset parseUtc(string raw)
    {
        return DateTimeOffset.Parse(raw, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal);
    }

    private async Task<WolverineNode> readNodeAsync(DbDataReader reader)
    {
        var nodeIdStr = await reader.GetFieldValueAsync<string>(0);
        var node = new WolverineNode
        {
            NodeId = Guid.Parse(nodeIdStr),
            AssignedNodeNumber = Convert.ToInt32(await reader.GetFieldValueAsync<long>(1)),
            Description = await reader.GetFieldValueAsync<string>(2),
            ControlUri = (await reader.GetFieldValueAsync<string>(3)).ToUri(),
            Started = parseUtc(await reader.GetFieldValueAsync<string>(4)),
            LastHealthCheck = parseUtc(await reader.GetFieldValueAsync<string>(5))
        };

        if (!(await reader.IsDBNullAsync(6)))
        {
            var rawVersion = await reader.GetFieldValueAsync<string>(6);
            node.Version = System.Version.Parse(rawVersion);
        }

        if (!(await reader.IsDBNullAsync(7)))
        {
            var capabilitiesJson = await reader.GetFieldValueAsync<string>(7);
            var capabilities = System.Text.Json.JsonSerializer.Deserialize(
                capabilitiesJson, SqliteNodeCapabilitiesJsonContext.Default.StringArray);
            if (capabilities != null)
            {
                node.Capabilities.AddRange(capabilities.Select(x => new Uri(x)));
            }
        }

        // GH-4593: resolved by name -- a select that stops appending the column should fail loudly here
        // rather than read a wrong hard-coded ordinal. Convert rather than GetFieldValue<double>, in the
        // house style for this store: SQLite is dynamically typed and the reader reports whatever storage
        // class the value actually landed in.
        if (advertisesLoad)
        {
            var loadFactor = reader.GetOrdinal(LoadFactor);
            if (!await reader.IsDBNullAsync(loadFactor))
            {
                node.LoadFactor = Convert.ToDouble(reader.GetValue(loadFactor));
            }
        }

        return node;
    }
}

/// <summary>
/// Source-generated JSON context for the WolverineNode.Capabilities round-trip in
/// <see cref="SqliteNodePersistence"/>. Lets the Persist/Read paths use the AOT-friendly
/// <c>JsonTypeInfo</c> overloads instead of the reflection-based defaults — clearing
/// IL2026/IL3050 in trim/AOT builds without leaf-site suppression. Same chunk N
/// (NodeRecord) pattern; the type set is statically known (just <c>string[]</c>),
/// so the source generator can emit fully-typed serializers.
/// </summary>
[JsonSerializable(typeof(string[]))]
internal partial class SqliteNodeCapabilitiesJsonContext : JsonSerializerContext
{
}
