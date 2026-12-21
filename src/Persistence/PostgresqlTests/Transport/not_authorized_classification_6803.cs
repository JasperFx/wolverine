using Npgsql;
using Shouldly;
using Wolverine.Postgresql.Transport;

namespace PostgresqlTests.Transport;

/// <summary>
/// GH-6803. A PostgreSQL queue listener whose role lacks a grant is not authorized, not a blip worth polling again
/// every interval
/// </summary>
public class not_authorized_classification_6803
{
    private static PostgresException error(string sqlState) =>
        new("refused", "ERROR", "ERROR", sqlState);

    [Theory]
    [InlineData("42501")] // insufficient_privilege
    [InlineData("28000")] // invalid_authorization_specification
    [InlineData("28P01")] // invalid_password
    public void permission_and_login_refusals_are_not_authorized(string sqlState)
    {
        PostgresqlQueueListener.IsNotAuthorized(error(sqlState)).ShouldBeTrue();
        PostgresqlQueueListener.IsNotAuthorized(new InvalidOperationException("wrapped", error(sqlState)))
            .ShouldBeTrue();
    }

    [Theory]
    [InlineData("42P01")] // undefined_table
    [InlineData("40001")] // serialization_failure
    public void other_errors_are_not(string sqlState)
    {
        PostgresqlQueueListener.IsNotAuthorized(error(sqlState)).ShouldBeFalse();
    }
}
