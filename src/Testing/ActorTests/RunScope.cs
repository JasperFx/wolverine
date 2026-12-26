using System.Security.Cryptography;
using System.Text;
using IntegrationTests;

namespace ActorTests;

/// <summary>
///     GH-6983. The names ActorTests uses outside the PostgreSQL database and SQL Server catalog its connection strings name:
///     sibling databases on the PostgreSQL server, databases on the MySQL server, and queues, topics, subjects and streams
///     on the brokers of the actor slots. Each one is derived from the run's PostgreSQL database, so two runs on two
///     databases never meet, and <see cref="OneRunAtATime" /> only has to keep apart two runs on one database.
///     <para>
///         On the default database ("postgres", as CI and a plain local run use) every name is exactly what it was before,
///         so CI is untouched. On any other database (a LocalGate or ActorGate unit, <c>wolverine_gate_actortests</c>, or
///         one of its lanes) broker and MySQL names start with <see cref="Tag" />, a short hash of the database name: SQS
///         queue names stop at 80 characters, and MySQL database names at 64. PostgreSQL sibling databases start with the
///         database name itself, which is easier to find on the server.
///     </para>
/// </summary>
public static class RunScope
{
    private const string DefaultDatabase = "postgres";

    /// <summary>The PostgreSQL database this run's connection string names, which every other name is derived from</summary>
    public static string Database { get; } = Servers.PostgresDatabaseName;

    /// <summary>Whether this run is on the default database, where every name is left as it was</summary>
    public static bool IsDefault { get; } = Database.Equals(DefaultDatabase, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     Empty on the default database; otherwise "r" and six hex digits of a hash of the database name, the same for
    ///     every run on that database, so a run finds and purges what the last run on it left behind
    /// </summary>
    public static string Tag { get; } = TagFor(Database);

    /// <summary>The <see cref="Tag" /> a run on <paramref name="database" /> gets</summary>
    public static string TagFor(string database) =>
        database.Equals(DefaultDatabase, StringComparison.OrdinalIgnoreCase) ? "" : "r" + hashOf(database);

    /// <summary>A queue, topic, subject or stream name on a broker shared by every run on the box</summary>
    public static string BrokerName(string name) => IsDefault ? name : $"{Tag}-{name}";

    /// <summary>A database on the MySQL server, which is a MySQL schema</summary>
    public static string MySqlDatabase(string name) => IsDefault ? name : $"{Tag}_{name}";

    /// <summary>A database created beside the run's own on the PostgreSQL server</summary>
    public static string SiblingDatabase(string name) => IsDefault ? name : $"{Database}_{name}";

    /// <summary>
    ///     The Kafka consumer group of the actor slots' listeners on any database but the default, where the service name
    ///     stays the group. Without it two runs on one broker join one group, and each run's listeners stall the other's
    ///     in every rebalance
    /// </summary>
    public static string? KafkaConsumerGroup => IsDefault ? null : $"actortests-{Tag}";

    private static string hashOf(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value.ToLowerInvariant()));
        return Convert.ToHexString(bytes, 0, 3).ToLowerInvariant();
    }
}
