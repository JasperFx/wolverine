using IntegrationTests;
using Xunit;
using MartenSubscriptionTests;

[assembly: AssemblyFixture(typeof(OneRunAtATime))]

namespace MartenSubscriptionTests;

/// <summary>
///     GH-6375: one MartenSubscriptionTests run per PostgreSQL server at a time. Its classes use fixed schema names, so two runs
///     on one database clear each other's events and share each other's subscriptions.
///     A second run waits for the first instead. See <see cref="TestRunGuard" />.
/// </summary>
public sealed class OneRunAtATime() : TestRunGuard("MartenSubscriptionTests", new PostgresRunLock(Servers.PostgresConnectionString));
