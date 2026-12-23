using Npgsql;

namespace ProjectionRolloutRig;

/// <summary>
///     The databases and tenants of a run. Everything a process needs to know comes from environment variables, so that a
///     node is started like a pod: same image, other configuration.
/// </summary>
public static class Topology
{
    public static string Server { get; } = Environment.GetEnvironmentVariable("ROLLOUT_SERVER")
                                           ?? "Host=localhost;Port=5433;Username=postgres;Password=postgres";

    public static string RunDirectory { get; } = Environment.GetEnvironmentVariable("ROLLOUT_DIR")
                                                 ?? Path.Combine(Path.GetTempPath(), "projection-rollout");

    public static int Databases { get; } = Number("ROLLOUT_DATABASES", 4);
    public static int TenantsPerDatabase { get; } = Number("ROLLOUT_TENANTS", 5);
    public static int StreamsPerTenant { get; } = Number("ROLLOUT_STREAMS", 40);
    public static int History { get; } = Number("ROLLOUT_HISTORY", 3000);
    public static int BatchSize { get; } = Number("ROLLOUT_BATCH", 100);

    /// <summary>
    ///     The most connections a node opens to one database of tenants: for its daemon, its message store and its readers together
    /// </summary>
    public static int PoolSize { get; } = Number("ROLLOUT_POOL", 40);

    /// <summary>Every release has KeepPriorVersion() without a number, and the store finds out which one is served</summary>
    public static bool KeepsWhicheverIsServed { get; } = Number("ROLLOUT_WITHOUT_NUMBER", 0) == 1;

    /// <summary>Of the names of the databases, so that several runs can share a server</summary>
    public static string Prefix { get; } = Environment.GetEnvironmentVariable("ROLLOUT_PREFIX") ?? "rollout";

    public static string Main { get; } = $"{Prefix}_main";
    public const string Schema = "rollout";
    public const string WolverineSchema = "wolverine";

    public static IEnumerable<int> AllDatabases => Enumerable.Range(1, Databases);

    public static string DatabaseName(int database) => $"{Prefix}_{database}";

    public static IEnumerable<string> TenantsOf(int database) =>
        Enumerable.Range(1, TenantsPerDatabase).Select(x => $"t{database}-{x}");

    public static string[] AllTenants { get; } = AllDatabases.SelectMany(TenantsOf).ToArray();

    public static int DatabaseOf(string tenant) => int.Parse(tenant[1..tenant.IndexOf('-')]);

    public static string ConnectionTo(string database) => ConnectionTo(database, 40);

    private static string ConnectionTo(string database, int poolSize) => new NpgsqlConnectionStringBuilder(Server)
    {
        Database = database,
        MaxPoolSize = poolSize,
        ApplicationName = Environment.GetEnvironmentVariable("ROLLOUT_NODE") ?? "rig"
    }.ConnectionString;

    public static string ConnectionTo(int database) => ConnectionTo(DatabaseName(database), PoolSize);

    public static Guid StreamOf(string tenant, int stream)
    {
        var bytes = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes($"{tenant}/{stream}"));
        return new Guid(bytes);
    }

    public static int Number(string name, int byDefault) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : byDefault;
}

/// <summary>
///     What a deployment registers: the version of the projection, and the version it keeps. "52", "53+52" or
///     "53+52,held". "54+53,serves52" is the next version while 53 is still being built, so readers are at 52.
/// </summary>
public record Release(uint Version, uint? Prior, bool Held, uint Served)
{
    public static Release Parse(string text)
    {
        var parts = text.Split(',');
        var versions = parts[0].Split('+').Select(uint.Parse).ToArray();
        var serves = parts.FirstOrDefault(x => x.StartsWith("serves"));
        return new Release(versions[0], versions.Length > 1 ? versions[1] : null, parts.Contains("held"),
            serves != null ? uint.Parse(serves["serves".Length..]) : versions[^1]);
    }

    public override string ToString() => Version + (Prior is { } prior ? $"+{prior}" : "") + (Held ? ",held" : "") +
                                         (Served != (Prior ?? Version) ? $",serves{Served}" : "");
}
