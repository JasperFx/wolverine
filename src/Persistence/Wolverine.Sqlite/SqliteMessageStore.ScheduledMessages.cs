using Wolverine.RDBMS;
using DbCommandBuilder = Weasel.Core.DbCommandBuilder;

namespace Wolverine.Sqlite;

internal partial class SqliteMessageStore
{
    // GH-6187. execution_time is TEXT written from a bound DateTimeOffset, so both sides go through datetime() the
    // way the scheduled message poller compares them
    protected override void writeStillWaiting(DbCommandBuilder builder, DateTimeOffset now)
    {
        builder.Append(
            $" and ({DatabaseConstants.ExecutionTime} is null or datetime({DatabaseConstants.ExecutionTime}) > datetime(");
        builder.AppendParameter(now.UtcDateTime.ToString(SqliteTimestampFormat));
        builder.Append("))");
    }

    protected override void writeAlreadyDue(DbCommandBuilder builder, DateTimeOffset now)
    {
        builder.Append($" and datetime({DatabaseConstants.ExecutionTime}) <= datetime(");
        builder.AppendParameter(now.UtcDateTime.ToString(SqliteTimestampFormat));
        builder.Append(")");
    }
}
