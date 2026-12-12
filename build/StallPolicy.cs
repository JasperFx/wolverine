using System;
using Bobcat.Supervisor;

// GH-6465. What a supervised run does about a test that stops making progress. Kept free of Nuke so
// src/Testing/BuildTests can test it.
//
// Until 7.1 a stall was only reported. The GH-6458 hang (mixed_tenant_durable_batch_4435) was named STALLED at
// 300s, then left running until GitHub cancelled the whole CIRabbitMQ job at its 20 minute cap, five runs in a
// row: every later test in the shard went unrun, and the check read `cancelled`, which looked like a capacity
// problem (#6443) rather than a failure with a test's name on it.
//
// Now the stalled worker is killed and the test is retried alone in a fresh process, once. A test that stalls again
// on its own retry fails, and the shard carries on. A handful of stalls across different tests means dead
// infrastructure, not a hung test, so after MaxStallKills the next stall aborts the run instead. Bobcat offers a
// stall to a degradation handler first (bobcat#824: ServiceHealing's OnDegraded recreates an owned SQL Server or ASB
// emulator), and escalates to the stall action only when nothing was healed.
static class StallPolicy
{
    /// <summary>
    /// A healthy test is never in flight this long: the retired shell watchdog's own calibration
    /// </summary>
    public static readonly TimeSpan Threshold = TimeSpan.FromMinutes(5);

    /// <summary>Stall kills one run may make before the next stall aborts it</summary>
    public const int MaxStallKills = 3;

    public static void Apply(Supervisor supervisor)
    {
        supervisor.StallThreshold = Threshold;
        supervisor.StallAction = StallAction.KillAndRetry;
        supervisor.MaxStallKills = MaxStallKills;
    }
}
