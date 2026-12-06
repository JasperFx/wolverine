using JasperFx;

namespace Wolverine.Persistence.Sagas;

/// <summary>
///     GH-6203. Thrown by the lightweight saga storage of the relational message stores (PostgreSQL, SQL Server, MySQL,
///     Oracle) when a saga is inserted or updated without an id. An <see cref="ArgumentOutOfRangeException" />, as the
///     error always was, so code that caught that type still catches this one.
/// </summary>
public class LightweightSagaStorageException : ArgumentOutOfRangeException
{
    /// <summary>The message, without the parameter name or the help link line</summary>
    public const string MissingIdMessage = "You must define the saga id when using the lightweight saga storage";

    public LightweightSagaStorageException(string paramName) : base(paramName, MissingIdMessage)
    {
        HelpLink = WolverineErrorReference.For("lightweight-saga-storage-exception");
    }

    /// <summary>The message, with a last line linking to this exception's page in the Wolverine error reference (GH-6186).</summary>
    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);
}
