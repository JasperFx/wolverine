using System.Data.Common;
using Weasel.Core;
using Wolverine.Actors;

namespace Wolverine.RDBMS.Actors;

// GH-6946. The recorded layout of each actor topology, one row per topology
internal sealed partial class RdbmsActorStore
{
    private const string LayoutFields =
        $"{DatabaseConstants.LayoutTopology}, {DatabaseConstants.LayoutSlotCount}, {DatabaseConstants.LayoutHashing}, " +
        $"{DatabaseConstants.LayoutPlacement}, {DatabaseConstants.LayoutRecorded}";

    public async Task<ActorLayout?> LoadLayoutAsync(string topology, CancellationToken token)
    {
        if (_layouts == null) return null;

        await using var conn = await openAsync(token).ConfigureAwait(false);
        await using var cmd = command(conn,
            $"select {LayoutFields} from {_layouts} where {DatabaseConstants.LayoutTopology} = @topology");
        cmd.With("topology", topology);

        await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false)) return null;

        return new ActorLayout
        {
            Topology = reader.GetString(0),
            SlotCount = Convert.ToInt32(reader.GetValue(1)),
            Hashing = Convert.ToInt32(reader.GetValue(2)),
            Placement = reader.GetString(3),
            Recorded = await reader.GetFieldValueAsync<DateTimeOffset>(4, token).ConfigureAwait(false)
        };
    }

    public async Task SaveLayoutAsync(ActorLayout layout, CancellationToken token)
    {
        if (_layouts == null) return;

        await using var conn = await openAsync(token).ConfigureAwait(false);
        await using var update = command(conn,
            $"update {_layouts} set {DatabaseConstants.LayoutSlotCount} = @slots, {DatabaseConstants.LayoutHashing} = @hashing, " +
            $"{DatabaseConstants.LayoutPlacement} = @placement, {DatabaseConstants.LayoutRecorded} = @recorded " +
            $"where {DatabaseConstants.LayoutTopology} = @topology");
        bindLayout(update, layout);
        if (await update.ExecuteNonQueryAsync(token).ConfigureAwait(false) > 0) return;

        try
        {
            await using var insert = command(conn,
                $"insert into {_layouts} ({LayoutFields}) values (@topology, @slots, @hashing, @placement, @recorded)");
            bindLayout(insert, layout);
            await insert.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        catch (Exception e) when (_isUniqueConstraintViolation(e))
        {
            // Two nodes recorded it at once. Each checked the same missing row, so either layout is as good: keep the
            // first
        }
    }

    private static void bindLayout(DbCommand cmd, ActorLayout layout)
    {
        cmd.With("topology", layout.Topology)
            .With("slots", (long)layout.SlotCount)
            .With("hashing", (long)layout.Hashing)
            .With("placement", layout.Placement)
            .With("recorded", layout.Recorded);
    }
}
