using JasperFx;

namespace Wolverine.RDBMS;

/// <summary>
/// Thrown when a DDL statement in Wolverine's own database migration fails. See GH-3997: these failures
/// used to be logged and swallowed, so the host started up against storage that had never been created
/// and died much later against an error that named nothing recognizable.
/// </summary>
public class WolverineSchemaException : Exception
{
    public WolverineSchemaException(string sql, Exception innerException) : base(
        $"Error while applying a Wolverine database migration:\n\n{sql}\n\n{innerException.Message}", innerException)
    {
        HelpLink = WolverineErrorReference.For("wolverine-schema-exception");
        Sql = sql;
    }

    /// <summary>
    /// The DDL that failed
    /// </summary>
    public string Sql { get; }

    /// <summary>The message, with a last line linking to this exception's page in the Wolverine error reference (GH-6186).</summary>
    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);
}
