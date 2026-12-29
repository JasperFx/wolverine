namespace Wolverine.Transports;

/// <summary>
///     GH-7070. A failure starting a message broker, or a database transport, that no retry can fix: a missing grant, a
///     setting the broker refuses, an option the transport does not support. Wolverine retries the startup of a broker
///     transport until <see cref="WolverineOptions.BrokerInitializationTimeout" /> has passed, for the sake of a broker
///     that is still starting. A transport throws this exception, or one derived from it, to stop the retries at once,
///     and the host fails to start with this exception and its message.
/// </summary>
/// <remarks>
///     Found anywhere in the chain of inner exceptions of what an attempt threw, so a transport may wrap it.
/// </remarks>
public class PermanentBrokerStartupException : Exception
{
    public PermanentBrokerStartupException(string message) : base(message)
    {
    }

    public PermanentBrokerStartupException(string message, Exception? innerException) : base(message, innerException)
    {
    }

    /// <summary>
    ///     Is <paramref name="exception" />, or any exception inside it, a <see cref="PermanentBrokerStartupException" />?
    /// </summary>
    public static bool IsPermanent(Exception exception, out PermanentBrokerStartupException? permanent)
    {
        for (var e = exception; e != null; e = e.InnerException)
        {
            if (e is PermanentBrokerStartupException found)
            {
                permanent = found;
                return true;
            }

            if (e is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (IsPermanent(inner, out permanent)) return true;
                }
            }
        }

        permanent = null;
        return false;
    }
}
