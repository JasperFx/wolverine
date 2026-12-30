using JasperFx.Core;
using Marten.Exceptions;
using Npgsql;
using Shouldly;
using Weasel.Core.Migrations;
using Wolverine.ErrorHandling;

// Both on purpose. The two rules have names of their own, so code that uses Marten and WolverineFx.Postgresql together
// can call either one
using Wolverine.Marten;
using Wolverine.Postgresql;

namespace PostgresqlTests;

// GH-7114. The rule of WolverineFx.Postgresql, and the one of WolverineFx.Marten that shares its logic
public class transient_postgresql_failure_policy_7114
{
    private static NpgsqlException server(string sqlState) => new PostgresException("boom", "ERROR", "ERROR", sqlState);

    // How Npgsql reports a connection that was refused or broke
    private static NpgsqlException broken() => new("Exception while reading from stream", new IOException("reset"));

    private static MigrationLockTimeoutException migrationLock() => new("Timed out after 5s waiting", 5.Seconds(), "applying the schema");

    private static MartenCommandException marten(Exception inner) => new(new NpgsqlCommand("select 1"), inner);

    // What EF Core puts around a failure on Npgsql when it does not retry itself. Its own exception types are covered in
    // EfCoreTests
    private static InvalidOperationException efCore(Exception inner) =>
        new("An exception has been raised that is likely due to a transient failure.", inner);

    public static readonly Dictionary<string, (Exception Exception, bool Transient)> Table = new()
    {
        ["connection broken"] = (broken(), true),
        ["deadlock victim"] = (server("40P01"), true),
        ["serialization failure"] = (server("40001"), true),
        ["too many connections"] = (server("53300"), true),
        ["server starting up"] = (server("57P03"), true),
        ["connection ended by an administrator, or the server shut down"] = (server("57P01"), true),
        ["server crashed"] = (server("57P02"), true),
        ["disposed transaction"] = (new ObjectDisposedException(nameof(NpgsqlTransaction)), true),
        ["migration lock timeout"] = (migrationLock(), true),

        ["unique violation"] = (server("23505"), false),
        ["foreign key violation"] = (server("23503"), false),
        ["syntax error"] = (server("42601"), false),
        ["unknown table"] = (server("42P01"), false),
        ["cancelled command"] = (server("57014"), false),
        ["another disposed object"] = (new ObjectDisposedException("Something else"), false),
        ["plain timeout"] = (new TimeoutException("Timed out after 5s waiting"), false),
        ["unrelated"] = (new InvalidOperationException("no"), false),

        ["marten: connection broken"] = (marten(broken()), true),
        ["marten: migration lock timeout"] = (marten(migrationLock()), true),
        ["marten: unique violation"] = (marten(server("23505")), false),

        ["wrapped: connection broken"] = (efCore(broken()), true),
        ["wrapped three deep"] = (new Exception("retry limit", new Exception("update", efCore(broken()))), true),
        ["wrapped: server shut down"] = (efCore(server("57P01")), true),
        ["wrapped: disposed transaction"] = (efCore(new ObjectDisposedException(nameof(NpgsqlTransaction))), true),
        ["wrapped: unique violation"] = (efCore(server("23505")), false),
        ["wrapped: plain timeout"] = (efCore(new TimeoutException()), false),

        // Every one of them has to go away with time, or the message fails again
        ["aggregate of one transient failure"] = (new AggregateException(broken()), true),
        ["aggregate of transient failures"] = (new AggregateException(broken(), efCore(server("40P01"))), true),
        ["aggregate, transient first"] = (new AggregateException(broken(), new ArgumentException("bad message")), false),
        ["aggregate, transient last"] = (new AggregateException(server("23505"), broken()), false),
        ["wrapped aggregate, transient first"] =
            (new Exception("outer", new AggregateException(broken(), new ArgumentException("bad message"))), false),
        ["empty aggregate"] = (new AggregateException(), false)
    };

    public static TheoryData<string> Names => new(Table.Keys);

    [Theory]
    [MemberData(nameof(Names))]
    public void the_rule_of_the_postgresql_package(string name)
    {
        var (exception, transient) = Table[name];
        TransientPostgresqlFailure.Is(exception).ShouldBe(transient);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void the_rule_of_the_marten_package(string name)
    {
        var (exception, transient) = Table[name];
        TransientPostgresFailure.Is(exception).ShouldBe(transient);
    }

    [Fact]
    public void nothing_is_not_a_failure() => TransientPostgresqlFailure.Is(null).ShouldBeFalse();

    [Fact]
    public void code_that_imports_both_namespaces_can_register_either_rule()
    {
        var policies = new FailurePoliciesHolder(new FailureRuleCollection());

        policies.OnTransientPostgresqlFailure().ScheduleRetry(1.Seconds(), 5.Seconds());
        policies.OnTransientPostgresFailure().RetryOnce();

        policies.Failures.Count().ShouldBe(2);
        foreach (var rule in policies.Failures)
        {
            rule.Match.Matches(efCore(broken())).ShouldBeTrue();
            rule.Match.Matches(server("23505")).ShouldBeFalse();
        }

        policies.Failures.First().Count().ShouldBe(2);
    }

    private class FailurePoliciesHolder(FailureRuleCollection failures) : IWithFailurePolicies
    {
        public FailureRuleCollection Failures { get; } = failures;
    }
}
