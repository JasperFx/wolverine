using System.Globalization;
using Weasel.Core;

namespace Wolverine.RDBMS;

/// <summary>
///     GH-6823. Implemented by a relational message store whose <c>timestamp</c> columns are written on the
///     database's own clock: the inbox and outbox stale clocks (column defaults and the stale-clock restarts) and
///     <c>wolverine_node_records.timestamp</c>. A cutoff compared with those columns has to be computed on that same
///     clock, in SQL, or a database server and an application host that disagree about the time make a row look
///     stale too early or too late.
/// </summary>
internal interface IDatabaseClockSql
{
    /// <summary>
    ///     A SQL expression for "the database's current time, less <paramref name="age" />", comparable with the
    ///     <c>timestamp</c> columns this store writes on its own clock. Null when the store cannot say
    /// </summary>
    string? CutoffSql(TimeSpan age);
}

/// <summary>
///     GH-6823. Writes a stale or retention cutoff on the database's own clock
/// </summary>
internal static class DatabaseClock
{
    /// <summary>
    ///     The cutoff "the database's current time less <paramref name="age" />" for a store's <c>timestamp</c>
    ///     columns. A store that cannot say how its database reads its own clock gets the wall-clock cutoff as a
    ///     parameter, which is what every store did before GH-6823
    /// </summary>
    public static void AppendCutoff(this DbCommandBuilder builder, IMessageDatabase database, TimeSpan age)
    {
        if (CutoffSql(database, age) is { } cutoff)
        {
            builder.Append(cutoff);
        }
        else
        {
            // wall clock: a store that cannot compute the cutoff on its database's clock compares the database-written
            // timestamp columns with real time, as before GH-6823
            builder.AppendParameter(DateTimeOffset.UtcNow.Subtract(age));
        }
    }

    /// <summary>
    ///     The same cutoff as <see cref="AppendCutoff" />, as SQL text to embed in a predicate. Null when the store
    ///     cannot compute it on its database's clock
    /// </summary>
    public static string? CutoffSql(IMessageDatabase database, TimeSpan age)
    {
        return database is IDatabaseClockSql clock ? clock.CutoffSql(age) : null;
    }

    // Integer literals rather than parameters: an age is configuration, never user input, and a literal keeps each
    // provider's interval arithmetic free of parameter typing (an interval on PostgreSQL, an int on SQL Server's
    // DATEADD, a NUMBER on Oracle). The SQL text only changes when the configured age does
    internal static string Milliseconds(TimeSpan age)
    {
        return ((long)Math.Round(age.TotalMilliseconds)).ToString(CultureInfo.InvariantCulture);
    }

    internal static string Microseconds(TimeSpan age)
    {
        return (age.Ticks / 10).ToString(CultureInfo.InvariantCulture);
    }

    internal static string Seconds(TimeSpan age)
    {
        return age.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
