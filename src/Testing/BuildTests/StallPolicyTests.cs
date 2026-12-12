using Bobcat.Supervisor;
using Shouldly;
using Xunit;

namespace BuildTests;

// GH-6465. A stalled test is killed and retried alone, then failed if it stalls again, instead of running until the CI
// job's 20 minute cap cancels the whole shard. That is what the GH-6458 hang did to CIRabbitMQ five runs in a row.
public class stall_policy
{
    [Fact]
    public void a_stalled_test_is_killed_and_retried_rather_than_left_to_the_job_cap()
    {
        // Never runs a worker here, so no factory is needed
        var supervisor = new Supervisor(null!);
        StallPolicy.Apply(supervisor);

        supervisor.StallThreshold.ShouldBe(TimeSpan.FromMinutes(5));
        supervisor.StallAction.ShouldBe(StallAction.KillAndRetry);
        supervisor.MaxStallKills.ShouldBe(3);
    }
}
