using System.Data.Common;
using System.Text;
using Weasel.Core;

namespace Wolverine.RDBMS;

public abstract partial class MessageDatabase<T> : IReleaseOwnershipByKey
{
    /// <summary>
    ///     GH-6142. How many rows one transaction of a release by key updates
    /// </summary>
    internal const int OwnershipReleaseChunkSize = 100;

    /// <summary>
    ///     GH-6142. True when this provider releases envelope ownership by primary key instead of with a single
    ///     <c>update ... where owner_id = @owner</c>. See <see cref="IReleaseOwnershipByKey" />.
    /// </summary>
    protected virtual bool releasesOwnershipByKey => false;

    /// <summary>
    ///     GH-6142. The read that finds the keys a release by key updates. It must not take or wait on a lock that
    ///     an in-flight update could be holding, and it returns at most <paramref name="maxRows" /> rows when that
    ///     has a value.
    /// </summary>
    protected virtual string ownershipKeyReadSql(string table, string columns, string predicate, int? maxRows)
    {
        return $"select {columns} from {table} where {predicate}";
    }

    bool IReleaseOwnershipByKey.ReleasesOwnershipByKey => releasesOwnershipByKey;

    async Task<int> IReleaseOwnershipByKey.ReleaseOwnershipByKeyAsync(OwnershipRelease release,
        CancellationToken token)
    {
        var columns = release.IsIncoming ? $"id, {DatabaseConstants.ReceivedAt}" : "id";

        await using var conn = await _dataSource.OpenConnectionAsync(token);

        try
        {
            var keys = new List<(Guid Id, string? ReceivedAt)>();
            await using (var read = conn.CreateCommand(ownershipKeyReadSql(release.Table, columns, release.Predicate,
                             release.MaxRows)))
            {
                withParameters(read, release);

                await using var reader = await read.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    var id = await reader.GetFieldValueAsync<Guid>(0, token);
                    var receivedAt = release.IsIncoming ? await reader.GetFieldValueAsync<string>(1, token) : null;
                    keys.Add((id, receivedAt));
                }
            }

            if (keys.Count == 0) return 0;

            // Same order as TryClaimIncomingAsync, so a release and a claim running at once lock their rows in
            // the same order
            keys.Sort((x, y) =>
            {
                var byId = x.Id.CompareTo(y.Id);
                return byId != 0 ? byId : string.CompareOrdinal(x.ReceivedAt, y.ReceivedAt);
            });

            var released = 0;
            foreach (var chunk in keys.Chunk(OwnershipReleaseChunkSize))
            {
                await using var tx = await conn.BeginTransactionAsync(token);
                await using var update = conn.CreateCommand();
                update.Transaction = tx;
                withParameters(update, release);

                var sql = new StringBuilder();
                for (var i = 0; i < chunk.Length; i++)
                {
                    sql.Append($"update {release.Table} set {DatabaseConstants.OwnerId} = 0 where id = @key{i}");
                    update.With($"key{i}", chunk[i].Id);

                    if (release.IsIncoming)
                    {
                        sql.Append($" and {DatabaseConstants.ReceivedAt} = @at{i}");
                        update.With($"at{i}", chunk[i].ReceivedAt!, AddressParameterType);
                    }

                    // Again, so a row that was handled, claimed or released since the read is left alone
                    sql.Append($" and ({release.Predicate});");
                }

                update.CommandText = sql.ToString();
                released += await update.ExecuteNonQueryAsync(token);
                await tx.CommitAsync(token);
            }

            return released;
        }
        finally
        {
            await conn.CloseAsync();
        }
    }

    private static void withParameters(DbCommand command, OwnershipRelease release)
    {
        foreach (var (name, value, dbType) in release.Parameters)
        {
            if (dbType.HasValue)
            {
                command.With(name, value, dbType.Value);
            }
            else
            {
                command.With(name, value);
            }
        }
    }
}
