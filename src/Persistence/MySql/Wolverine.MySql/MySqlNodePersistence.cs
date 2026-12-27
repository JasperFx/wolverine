using System.Data;
using System.Data.Common;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using Weasel.Core;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Durability;
using Wolverine.Runtime.Agents;
using Wolverine.Transports;

namespace Wolverine.MySql;

internal class MySqlNodePersistence : DatabaseConstants, INodeAgentPersistence, ISweepExpiredNodeRecords
{
    public static int LeaderLockId = 9999999;
    private readonly DbObjectName _assignmentTable;
    private readonly IMessageDatabase _database;
    private readonly MySqlDataSource _dataSource;
    private readonly int _lockId;
    private readonly DbObjectName _nodeTable;

    private readonly DatabaseSettings _settings;
    private readonly DbObjectName _restrictionTable;
    private readonly DurabilitySettings _durability;

    public MySqlNodePersistence(DatabaseSettings settings, MySqlMessageStore database,
        MySqlDataSource dataSource)
    {
        _settings = settings;
        _database = database;
        _durability = database.Durability;
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        var schemaName = settings.SchemaName ?? "wolverine";
        _nodeTable = new DbObjectName(schemaName, NodeTableName);
        _restrictionTable = new DbObjectName(schemaName, AgentRestrictionsTableName);
        _assignmentTable =
            new DbObjectName(schemaName, NodeAssignmentsTableName);

        _lockId = schemaName.GetDeterministicHashCode();
    }

    // GH-4593 / GH-5193: load_factor is always provisioned since 7.0 (MySqlMessageStore.AllObjects), but advertising
    // load stays opt-in, and with AlwaysProvisionOptionalSchemaObjects off the column only exists behind this flag, so every
    // statement naming it is gated on it too -- otherwise an un-migrated database (AutoCreate.None, or no
    // DDL rights) fails node startup on an unknown column. Read live rather than captured: this is
    // constructed before the flag is reliably set.
    private bool advertisesLoad => _durability.CapacityAwareAssignment;

    private string nodeColumns => advertisesLoad ? $"{NodeColumns}, {LoadFactor}" : NodeColumns;

    public bool AdvertisesNodeLoad => true;

    public Task ClearAllAsync(CancellationToken cancellationToken)
    {
        return _dataSource.CreateCommand($"DELETE FROM {_nodeTable}")
            .ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> PersistAsync(WolverineNode node, CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        // MySQL doesn't have RETURNING, so we need to use LAST_INSERT_ID() or a separate query
        // Since node_number is AUTO_INCREMENT, we need to handle this differently
        var capabilities = string.Join(",", node.Capabilities.Select(x => x.ToString()));

        await using var insertCmd = conn.CreateCommand();
        insertCmd.CommandText =
            $"INSERT INTO {_nodeTable} (id, uri, capabilities, description, version, health_check) VALUES (@id, @uri, @capabilities, @description, @version, @now)";
        insertCmd.Parameters.AddWithValue("@id", node.NodeId);
        insertCmd.Parameters.AddWithValue("@now", _durability.Clock.GetUtcNow());
        insertCmd.Parameters.AddWithValue("@uri", (node.ControlUri ?? TransportConstants.LocalUri).ToString());
        insertCmd.Parameters.AddWithValue("@capabilities", capabilities);
        insertCmd.Parameters.AddWithValue("@description", node.Description);
        insertCmd.Parameters.AddWithValue("@version", node.Version.ToString());

        await insertCmd.ExecuteNonQueryAsync(cancellationToken);

        // Get the auto-generated node_number
        await using var selectCmd = conn.CreateCommand();
        selectCmd.CommandText = $"SELECT node_number FROM {_nodeTable} WHERE id = @id";
        selectCmd.Parameters.AddWithValue("@id", node.NodeId);
        var result = await selectCmd.ExecuteScalarAsync(cancellationToken);

        await conn.CloseAsync();

        return Convert.ToInt32(result);
    }

    public async Task DeleteAsync(Guid nodeId, int assignedNodeNumber)
    {
        if (_database.HasDisposed)
        {
            return;
        }

        await _dataSource.CreateCommand($"DELETE FROM {_nodeTable} WHERE id = @id")
            .With("id", nodeId)
            .ExecuteNonQueryAsync();

        // GH-6142: the node's envelopes go back to any node by key. A single update reached them through the owner
        // index, locking the index entry before the row, and deadlocked with mark-as-handled, which locks the row
        // first. The GH-4739 `owner_id <> 0` clause is in that release's predicate
        await _database.Admin.ReleaseAllOwnershipAsync(assignedNodeNumber);
    }

    public async Task<IReadOnlyList<WolverineNode>> LoadAllNodesAsync(CancellationToken cancellationToken)
    {
        var nodes = new List<WolverineNode>();

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        // Load nodes
        await using var nodeCmd = conn.CreateCommand();
        nodeCmd.CommandText = $"SELECT {nodeColumns} FROM {_nodeTable}";
        await using var nodeReader = await nodeCmd.ExecuteReaderAsync(cancellationToken);
        while (await nodeReader.ReadAsync(cancellationToken))
        {
            var node = await readNodeAsync(nodeReader);
            nodes.Add(node);
        }

        await nodeReader.CloseAsync();

        var dict = nodes.ToDictionary(x => x.NodeId);

        // Load assignments
        await using var assignCmd = conn.CreateCommand();
        assignCmd.CommandText = $"SELECT {Id}, {NodeId}, {Started} FROM {_assignmentTable}";
        await using var assignReader = await assignCmd.ExecuteReaderAsync(cancellationToken);
        while (await assignReader.ReadAsync(cancellationToken))
        {
            var agentId = new Uri(await assignReader.GetFieldValueAsync<string>(0, cancellationToken));
            var nodeId = await assignReader.GetFieldValueAsync<Guid>(1, cancellationToken);

            if (dict.TryGetValue(nodeId, out var node))
            {
                node.ActiveAgents.Add(agentId);
            }
        }

        await assignReader.CloseAsync();
        await conn.CloseAsync();

        return nodes;
    }

    public async Task PersistAgentRestrictionsAsync(IReadOnlyList<AgentRestriction> restrictions,
        CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        foreach (var restriction in restrictions)
        {
            await using var cmd = conn.CreateCommand();

            if (restriction.Type == AgentRestrictionType.None)
            {
                cmd.CommandText = $"DELETE FROM {_restrictionTable} WHERE id = @id";
                cmd.Parameters.AddWithValue("@id", restriction.Id);
            }
            else
            {
                // MySQL uses ON DUPLICATE KEY UPDATE instead of ON CONFLICT
                cmd.CommandText =
                    $"INSERT INTO {_restrictionTable} (id, uri, type, node) VALUES (@id, @uri, @type, @node) ON DUPLICATE KEY UPDATE node = @node";
                cmd.Parameters.AddWithValue("@id", restriction.Id);
                cmd.Parameters.AddWithValue("@uri", restriction.AgentUri.ToString());
                cmd.Parameters.AddWithValue("@type", restriction.Type.ToString());
                cmd.Parameters.AddWithValue("@node", restriction.NodeNumber);
            }

            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await conn.CloseAsync();
    }

    public async Task<NodeAgentState> LoadNodeAgentStateAsync(CancellationToken cancellationToken)
    {
        var nodes = new List<WolverineNode>();
        var restrictions = new List<AgentRestriction>();

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        // Load nodes
        await using var nodeCmd = conn.CreateCommand();
        nodeCmd.CommandText = $"SELECT {nodeColumns} FROM {_nodeTable}";
        await using var nodeReader = await nodeCmd.ExecuteReaderAsync(cancellationToken);
        while (await nodeReader.ReadAsync(cancellationToken))
        {
            var node = await readNodeAsync(nodeReader);
            nodes.Add(node);
        }

        await nodeReader.CloseAsync();

        var dict = nodes.ToDictionary(x => x.NodeId);

        // Load assignments
        await using var assignCmd = conn.CreateCommand();
        assignCmd.CommandText = $"SELECT {Id}, {NodeId}, {Started} FROM {_assignmentTable}";
        await using var assignReader = await assignCmd.ExecuteReaderAsync(cancellationToken);
        while (await assignReader.ReadAsync(cancellationToken))
        {
            var agentId = new Uri(await assignReader.GetFieldValueAsync<string>(0, cancellationToken));
            var nodeId = await assignReader.GetFieldValueAsync<Guid>(1, cancellationToken);

            if (dict.TryGetValue(nodeId, out var node))
            {
                node.ActiveAgents.Add(agentId);
            }
        }

        await assignReader.CloseAsync();

        // Load restrictions
        await using var restrictCmd = conn.CreateCommand();
        restrictCmd.CommandText = $"SELECT id, uri, type, node FROM {_restrictionTable}";
        await using var restrictReader = await restrictCmd.ExecuteReaderAsync(cancellationToken);
        while (await restrictReader.ReadAsync(cancellationToken))
        {
            var id = await restrictReader.GetFieldValueAsync<Guid>(0, cancellationToken);
            var uriString = await restrictReader.GetFieldValueAsync<string>(1, cancellationToken);
            var typeString = await restrictReader.GetFieldValueAsync<string>(2, cancellationToken);
            var nodeNumber = await restrictReader.GetFieldValueAsync<int>(3, cancellationToken);

            // A row this node can't read, such as a restriction type written by a newer node, is skipped
            if (AgentRestriction.TryRead(id, uriString, typeString, nodeNumber) is { } restriction)
            {
                restrictions.Add(restriction);
            }
        }

        await restrictReader.CloseAsync();
        await conn.CloseAsync();

        return new NodeAgentState(nodes, new AgentRestrictions(restrictions.ToArray()));
    }

    public async Task<WolverineNode?> LoadNodeAsync(Guid nodeId, CancellationToken cancellationToken)
    {
        if (_database.HasDisposed)
        {
            return null;
        }

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        WolverineNode? returnValue = null;

        // Load node
        await using var nodeCmd = conn.CreateCommand();
        nodeCmd.CommandText = $"SELECT {nodeColumns} FROM {_nodeTable} WHERE id = @id";
        nodeCmd.Parameters.AddWithValue("@id", nodeId);
        await using var nodeReader = await nodeCmd.ExecuteReaderAsync(cancellationToken);
        if (await nodeReader.ReadAsync(cancellationToken))
        {
            returnValue = await readNodeAsync(nodeReader);
        }

        await nodeReader.CloseAsync();

        if (returnValue != null)
        {
            // Load assignments for this node
            await using var assignCmd = conn.CreateCommand();
            assignCmd.CommandText = $"SELECT {Id}, {NodeId}, {Started} FROM {_assignmentTable} WHERE node_id = @id";
            assignCmd.Parameters.AddWithValue("@id", nodeId);
            await using var assignReader = await assignCmd.ExecuteReaderAsync(cancellationToken);
            while (await assignReader.ReadAsync(cancellationToken))
            {
                var agentId = new Uri(await assignReader.GetFieldValueAsync<string>(0, cancellationToken));
                returnValue.ActiveAgents.Add(agentId);
            }

            await assignReader.CloseAsync();
        }

        await conn.CloseAsync();

        return returnValue;
    }

    public async Task AssignAgentsAsync(Guid nodeId, IReadOnlyList<Uri> agents, CancellationToken cancellationToken)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);

        foreach (var agent in agents)
        {
            await using var cmd = conn.CreateCommand();
            // MySQL uses ON DUPLICATE KEY UPDATE
            cmd.CommandText =
                $"INSERT INTO {_assignmentTable} (id, node_id) VALUES (@id, @node) ON DUPLICATE KEY UPDATE node_id = @node";
            cmd.Parameters.AddWithValue("@id", agent.ToString());
            cmd.Parameters.AddWithValue("@node", nodeId);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await conn.CloseAsync();
    }

    public async Task RemoveAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
    {
        await _dataSource.CreateCommand($"DELETE FROM {_assignmentTable} WHERE id = @id AND node_id = @node")
            .With("id", agentUri.ToString())
            .With("node", nodeId)
            .ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task AddAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
    {
        await _dataSource.CreateCommand(
                $"INSERT INTO {_assignmentTable} (id, node_id) VALUES (@id, @node) ON DUPLICATE KEY UPDATE node_id = @node")
            .With("id", agentUri.ToString())
            .With("node", nodeId)
            .ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> TryClaimAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
    {
        // GH-4407: insert only if nobody owns the agent yet (the duplicate-key branch is a no-op), then report
        // whether the row is ours
        await _dataSource.CreateCommand(
                $"INSERT INTO {_assignmentTable} (id, node_id) VALUES (@id, @node) ON DUPLICATE KEY UPDATE id = id")
            .With("id", agentUri.ToString())
            .With("node", nodeId)
            .ExecuteNonQueryAsync(cancellationToken);

        var owned = await _dataSource.CreateCommand(
                $"SELECT COUNT(*) FROM {_assignmentTable} WHERE id = @id AND node_id = @node")
            .With("id", agentUri.ToString())
            .With("node", nodeId)
            .ExecuteScalarAsync(cancellationToken);

        return Convert.ToInt64(owned) > 0;
    }

    public async Task OverwriteHealthCheckTimeAsync(Guid nodeId, DateTimeOffset lastHeartbeatTime)
    {
        await _dataSource.CreateCommand($"UPDATE {_nodeTable} SET health_check = @now WHERE id = @id")
            .With("id", nodeId)
            .With("now", lastHeartbeatTime)
            .ExecuteNonQueryAsync();
    }

    public async Task<bool> MarkHealthCheckAsync(WolverineNode node, CancellationToken token)
    {
        // GH-4593: the load advertisement rides the same single-statement heartbeat write, so the leader
        // never places agents against a reading older than one HealthCheckPollingTime.
        var cmd = _dataSource
            .CreateCommand(advertisesLoad
                ? $"UPDATE {_nodeTable} SET health_check = @now, {LoadFactor} = @load WHERE id = @id"
                : $"UPDATE {_nodeTable} SET health_check = @now WHERE id = @id")
            .With("id", node.NodeId)
            .With("now", _durability.Clock.GetUtcNow());

        if (advertisesLoad)
        {
            cmd = cmd.With("load", (object?)node.LoadFactor ?? DBNull.Value);
        }

        var count = await cmd.ExecuteNonQueryAsync(token);

        // GH-3604 / D2: a miss means a peer deleted this still-live node's row; report it to the caller
        // instead of blindly re-inserting a skeleton (fresh node_number, empty capabilities) here.
        return count != 0;
    }

    public async Task ReregisterNodeAsync(WolverineNode node, CancellationToken token)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(token);

        // node_number is AUTO_INCREMENT, but MySQL accepts an explicit value; preserve the existing number
        // + capabilities so the resurrected row matches the identity the process still uses in memory.
        var capabilities = string.Join(",", node.Capabilities.Select(x => x.ToString()));

        // GH-4593: an upsert, so the load column is spliced into three places -- column list, values list,
        // and the ON DUPLICATE KEY UPDATE set list.
        var loadColumn = advertisesLoad ? $", {LoadFactor}" : string.Empty;
        var loadValue = advertisesLoad ? ", @load" : string.Empty;
        var loadUpdate = advertisesLoad ? $", {LoadFactor} = @load" : string.Empty;

        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"INSERT INTO {_nodeTable} (id, node_number, uri, capabilities, description, version, health_check{loadColumn}) VALUES (@id, @number, @uri, @capabilities, @description, @version, @now{loadValue}) ON DUPLICATE KEY UPDATE node_number = @number, uri = @uri, capabilities = @capabilities, description = @description, version = @version, health_check = @now{loadUpdate}";
        cmd.Parameters.AddWithValue("@id", node.NodeId);
        cmd.Parameters.AddWithValue("@now", _durability.Clock.GetUtcNow());
        cmd.Parameters.AddWithValue("@number", node.AssignedNodeNumber);
        cmd.Parameters.AddWithValue("@uri", (node.ControlUri ?? TransportConstants.LocalUri).ToString());
        cmd.Parameters.AddWithValue("@capabilities", capabilities);
        cmd.Parameters.AddWithValue("@description", node.Description);
        cmd.Parameters.AddWithValue("@version", node.Version.ToString());

        if (advertisesLoad)
        {
            // AddWithValue, so a null reading has to be DBNull explicitly
            cmd.Parameters.AddWithValue("@load", (object?)node.LoadFactor ?? DBNull.Value);
        }

        await cmd.ExecuteNonQueryAsync(token);

        await conn.CloseAsync();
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

        return await _dataSource
            .CreateCommand(
                $"SELECT node_number, event_name, timestamp, description FROM {_settings.SchemaName}.{NodeRecordTableName} ORDER BY id DESC LIMIT @limit")
            .With("limit", count)
            .FetchListAsync(readRecord);
    }

    // GH-3701: the row cap that bounds the node record table alongside the age sweep. Without this the
    // store fell through to the interface's no-op default and only the age bound applied. MySQL rejects
    // a LIMIT inside a subquery of the same table being deleted ("This version of MySQL doesn't yet
    // support 'LIMIT & IN/ALL/ANY/SOME subquery'"), so the surviving window is resolved to a floor id
    // first and the delete is a plain range scan on the primary key.
    //
    // GH-5498: the floor id is read in its OWN statement. Inside the DELETE, under REPEATABLE READ, the
    // subquery was a locking read: it took shared next-key locks on the newest @retain rows and the gap
    // above them, top down, and deadlocked against PersistNodeRecord transactions inserting into that gap.
    // A standalone SELECT is a plain consistent read and locks nothing.
    public async Task DeleteOldNodeRecordsAsync(int retainCount)
    {
        if (retainCount <= 0) return;

        await using var conn = await _dataSource.OpenConnectionAsync();

        await using var floorCmd = conn.CreateCommand();
        floorCmd.CommandText =
            $"SELECT MIN(id) FROM (SELECT id FROM {_settings.SchemaName}.{NodeRecordTableName} ORDER BY id DESC LIMIT @retain) AS keep";
        floorCmd.Parameters.AddWithValue("retain", retainCount);
        var floor = await floorCmd.ExecuteScalarAsync();
        if (floor is null or DBNull) return;

        await using var deleteCmd = conn.CreateCommand();
        deleteCmd.CommandText = $"DELETE FROM {_settings.SchemaName}.{NodeRecordTableName} WHERE id < @floor";
        deleteCmd.Parameters.AddWithValue("floor", Convert.ToInt64(floor));
        await deleteCmd.ExecuteNonQueryAsync();
    }

    // GH-5498: the age sweep, replacing the generic one-statement DeleteOldNodeEventRecords on MySQL. That
    // statement had no index to use, so it was a full scan that next-key locked every row in the table --
    // including the newest ones still being inserted -- in ascending id order, while the trim's subquery
    // locked in descending order, and the two deadlocked whenever they overlapped. Now the upper id bound is
    // a plain read through the timestamp index, and the delete is a primary-key range in the same ascending
    // order as the trim's. The timestamp predicate stays on the delete so the age semantics are unchanged.
    public Task DeleteExpiredNodeRecordsAsync(DateTimeOffset cutoff, CancellationToken token)
    {
        return deleteExpiredNodeRecordsAsync("@cutoff", cutoff, token);
    }

    // GH-6823: the cutoff on the database's clock, which writes the timestamp column (its UTC_TIMESTAMP(6) default)
    public Task DeleteNodeRecordsOlderThanAsync(TimeSpan age, CancellationToken token)
    {
        // MySqlMessageStore always computes it
        var cutoff = DatabaseClock.CutoffSql(_database, age)!;
        return deleteExpiredNodeRecordsAsync(cutoff, null, token);
    }

    private async Task deleteExpiredNodeRecordsAsync(string cutoffSql, DateTimeOffset? cutoff, CancellationToken token)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(token);

        await using var maxCmd = conn.CreateCommand();
        maxCmd.CommandText =
            $"SELECT MAX(id) FROM {_settings.SchemaName}.{NodeRecordTableName} WHERE timestamp < {cutoffSql}";
        if (cutoff.HasValue) maxCmd.Parameters.AddWithValue("cutoff", cutoff.Value);
        var maxId = await maxCmd.ExecuteScalarAsync(token);
        if (maxId is null or DBNull) return;

        await using var deleteCmd = conn.CreateCommand();
        deleteCmd.CommandText =
            $"DELETE FROM {_settings.SchemaName}.{NodeRecordTableName} WHERE id <= @max_id AND timestamp < {cutoffSql}";
        deleteCmd.Parameters.AddWithValue("max_id", Convert.ToInt64(maxId));
        if (cutoff.HasValue) deleteCmd.Parameters.AddWithValue("cutoff", cutoff.Value);
        await deleteCmd.ExecuteNonQueryAsync(token);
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

    private async Task<WolverineNode> readNodeAsync(DbDataReader reader)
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

        if (!await reader.IsDBNullAsync(6))
        {
            var rawVersion = await reader.GetFieldValueAsync<string>(6);
            node.Version = System.Version.Parse(rawVersion);
        }

        // MySQL stores capabilities as comma-separated text
        if (!await reader.IsDBNullAsync(7))
        {
            var capabilitiesStr = await reader.GetFieldValueAsync<string>(7);
            if (capabilitiesStr.IsNotEmpty())
            {
                var capabilities = capabilitiesStr.Split(',', StringSplitOptions.RemoveEmptyEntries);
                node.Capabilities.AddRange(capabilities.Select(x => new Uri(x.Trim())));
            }
        }

        // GH-4593: resolved by name -- a select that stops appending the column should fail loudly here
        // rather than read a wrong hard-coded ordinal.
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
