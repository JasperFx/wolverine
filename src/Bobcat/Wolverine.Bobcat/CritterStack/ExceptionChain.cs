using System.Text;

namespace Bobcat.CritterStack;

/// <summary>
/// GH-6652. An exception as a failing step reads it: its own type and message, then one
/// <c> ---&gt; Type: message</c> line per inner exception, the way .NET's own <c>ToString()</c> nests them.
/// </summary>
/// <remarks>
/// The inner exception is usually the one that says what to do: an <c>ApplyEventException</c> ("Failure to apply
/// event #1") wraps the <c>NotImplementedException: TODO: Cart.Apply(CartCreated)</c> a scaffolded aggregate throws,
/// and a step that showed only the outer one sent its reader to the raw test output. An inner message the outer one
/// already quotes is said once — an HTTP 500's body carries the server's whole exception, inner ones included.
/// </remarks>
internal static class ExceptionChain
{
    // A cycle is not possible through InnerException, but an AggregateException tree can be wide; this is a step's
    // failure line, not a dump
    private const int MaxInner = 8;

    public static string Describe(Exception exception)
    {
        var builder = new StringBuilder().Append(exception.GetType().Name).Append(": ").Append(exception.Message);
        var said = new List<string> { exception.Message };

        foreach (var inner in innersOf(exception).Take(MaxInner))
        {
            if (inner.Message.Length > 0 && said.Any(x => x.Contains(inner.Message, StringComparison.Ordinal))) continue;

            builder.Append(Environment.NewLine).Append(" ---> ").Append(inner.GetType().Name).Append(": ").Append(inner.Message);
            said.Add(inner.Message);
        }

        return builder.ToString();
    }

    private static IEnumerable<Exception> innersOf(Exception exception)
    {
        // An AggregateException's InnerException is only its first; every one of them may be the answer
        IEnumerable<Exception> direct = exception is AggregateException aggregate
            ? aggregate.InnerExceptions
            : exception.InnerException is { } inner ? [inner] : [];

        foreach (var next in direct)
        {
            yield return next;
            foreach (var deeper in innersOf(next)) yield return deeper;
        }
    }
}
