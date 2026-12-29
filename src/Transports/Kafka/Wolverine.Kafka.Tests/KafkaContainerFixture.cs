namespace Wolverine.Kafka.Tests;

/// <summary>
/// Where this process's Kafka broker is. LocalGate runs this project on several lanes, each on a Kafka broker of its
/// own (build/GateLaneServers.cs, GH-7065), and tells each lane's workers its broker's address through
/// <see cref="LaneVariable"/>. With it unset, as in CI, from an IDE and on one lane, it is the docker-compose broker
/// on localhost:9092 (<c>docker compose up -d kafka</c>), exactly as before.
/// </summary>
/// <remarks>
/// The transport knows nothing of lanes: only this test assembly reads the variable. A test that connects to Kafka
/// takes its address from <see cref="ConnectionString"/>; <c>kafka_lane_brokers_are_used_everywhere</c> fails when a
/// literal compose address comes back.
/// </remarks>
public static class KafkaContainerFixture
{
    /// <summary>The bootstrap address of the lane's broker, <c>localhost:{port}</c>.</summary>
    public const string LaneVariable = "WOLVERINE_KAFKA_LANE";

    /// <summary>The docker-compose broker, used when the process is on no lane.</summary>
    public const string ComposeConnectionString = "localhost:9092";

    public static string ConnectionString { get; } =
        Environment.GetEnvironmentVariable(LaneVariable) is { Length: > 0 } lane ? lane.Trim() : ComposeConnectionString;
}
