using System.Data.Common;

namespace Wolverine.RDBMS.Actors;

/// <summary>
///     GH-6954. What <see cref="RdbmsActorStore" /> writes differently from one database to another. The defaults are
///     the SQL PostgreSQL, SQL Server, MySQL and SQLite all read; Oracle differs in its bind variables, its modulo, its
///     booleans and its LIKE escapes
/// </summary>
internal sealed class ActorSqlDialect
{
    public static readonly ActorSqlDialect Default = new();

    /// <summary>
    ///     Paging with <c>limit ... offset ...</c> (MySQL, SQLite) instead of <c>offset ... rows fetch next ... rows only</c>
    /// </summary>
    public bool PageWithLimit { get; init; }

    /// <summary>The prefix of a bind variable in the SQL: <c>@</c>, or <c>:</c> on Oracle</summary>
    public char ParameterPrefix { get; init; } = '@';

    /// <summary>Oracle has no <c>%</c> operator: <c>MOD(a, b)</c></summary>
    public bool ModuloAsFunction { get; init; }

    /// <summary>Oracle has no boolean column type: booleans are bound as 1 or 0</summary>
    public bool BooleansAsNumbers { get; init; }

    /// <summary>
    ///     SQL Server reads <c>[</c> as the start of a character class in a LIKE pattern, so it is escaped there.
    ///     Oracle refuses an escape character in front of anything but a wildcard or itself
    /// </summary>
    public bool EscapeBrackets { get; init; } = true;

    /// <summary>
    ///     How far a reminder's stored time may be from the time that was written. Half a millisecond covers every column
    ///     type that keeps fractions of a second; MySQL's <c>datetime</c> rounds to whole seconds
    /// </summary>
    public TimeSpan ReminderDueTolerance { get; init; } = Wolverine.Actors.ActorReminderChange.DueTolerance;

    /// <summary>Applied to every command before parameters are added, such as binding by name on Oracle</summary>
    public Action<DbCommand>? PrepareCommand { get; init; }

    /// <summary>
    ///     GH-7121. SQLite keeps a reminder's due time as text with the offset it was written with, and compares text as
    ///     text, so two times with different offsets are compared as instants with <c>julianday()</c> instead
    /// </summary>
    public bool CompareTimesAsJulianDays { get; init; }

    public string Modulo(string column, string parameter) =>
        ModuloAsFunction ? $"MOD({column}, {parameter})" : $"{column} % {parameter}";

    /// <summary>
    ///     GH-7121. A time column at or before a parameter, as instants. A stored time SQLite cannot read as one counts as
    ///     due, because leaving out a reminder that is due is what must not happen
    /// </summary>
    public string DueAtOrBefore(string column, string parameter) => CompareTimesAsJulianDays
        ? $"(julianday({column}) <= julianday({parameter}) or julianday({column}) is null)"
        : $"{column} <= {parameter}";

    public object Boolean(bool value) => BooleansAsNumbers ? value ? 1 : 0 : value;

    /// <summary>The SQL as written with <c>@</c> bind variables, in this dialect</summary>
    public string Sql(string sql) => ParameterPrefix == '@' ? sql : sql.Replace('@', ParameterPrefix);
}
