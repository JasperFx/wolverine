using JasperFx;
using System.Reflection;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Wolverine.Attributes;

namespace Wolverine.Persistence;

public class InvalidEntityLoadUsageException : Exception
{
    public InvalidEntityLoadUsageException(WolverineParameterAttribute att, ParameterInfo parameter) : this(att,
        parameter, null, null)
    {
        HelpLink = WolverineErrorReference.For("invalid-entity-load-usage-exception");
    }

    /// <param name="idType">The identity type the value was looked for as, when the attribute knows it</param>
    /// <param name="explanation">More about what was tried, such as the aggregate's natural keys. Optional.</param>
    internal InvalidEntityLoadUsageException(WolverineParameterAttribute att, ParameterInfo parameter, Type? idType,
        string? explanation) : base(BuildMessage(att, parameter, idType, explanation))
    {
        HelpLink = WolverineErrorReference.For("invalid-entity-load-usage-exception");
    }

    internal static string BuildMessage(WolverineParameterAttribute att, ParameterInfo parameter, Type? idType,
        string? explanation)
    {
        var entityType = parameter.ParameterType;

        if (att.ArgumentName.IsNotEmpty())
        {
            return
                $"Unable to determine a value variable named '{att.ArgumentName}' and source {att.ValueSource} to load an entity of type {entityType.FullNameInCode()} for parameter {parameter.Name}"
                + (explanation.IsEmpty() ? "" : "." + explanation);
        }

        // GH-6194: with no argument name, the reader needs the names Wolverine actually looked for, and where,
        // rather than "a value variable named ''"
        var spelling = att.GetType().Name;
        var tick = spelling.IndexOf('`');
        if (tick > 0) spelling = spelling[..tick];
        if (spelling.EndsWith("Attribute")) spelling = spelling[..^"Attribute".Length];

        var names = $"'{entityType.Name}Id' or 'Id'";
        var ofType = idType == null ? "" : $" of type {idType.NameInCode()}";

        return
            $"Unable to determine a value to load an entity of type {entityType.FullNameInCode()} for parameter {parameter.Name} of {WolverineParameterAttribute.DescribeMember(parameter)}. " +
            $"[{spelling}] names no value, so Wolverine looked for a value{ofType} named {names} in {describe(att.ValueSource)}, and found none." +
            (explanation.IsEmpty() ? "" : explanation) +
            $" Name the value to load by in the attribute, for example [{spelling}(\"orderId\")] for a value named orderId, or rename the value to one of those names.";
    }

    private static string describe(ValueSource source)
    {
        return source switch
        {
            ValueSource.Anything => "the route values, the query string and the members of the message or request body",
            ValueSource.InputMember => "the members of the message or request body",
            ValueSource.RouteValue => "the route values",
            ValueSource.FromQueryString => "the query string",
            ValueSource.Header => "the headers",
            ValueSource.Claim => "the user's claims",
            ValueSource.Method => "the methods of the handler or endpoint class",
            _ => source.ToString()
        };
    }

    /// <summary>The message, with a last line linking to this exception's page in the Wolverine error reference (GH-6186).</summary>
    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);
}
