using System.Reflection;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Wolverine.Configuration;

namespace Wolverine.Middleware;

/// <summary>
///     GH-6554. A convention middleware method (<c>Load</c>, <c>Before</c>, <c>Validate</c>, <c>Authorize</c>, <c>After</c>,
///     <c>Finally</c>, <c>OnException</c>, <c>OnCommitFailed</c> and their <c>Async</c> forms, or a method marked with one of the
///     <c>[Wolverine*]</c> middleware attributes) found on a handler or endpoint class and applied to one of the
///     chains of that class.
/// </summary>
/// <remarks>
///     Such a method applies to <em>every</em> handler and endpoint in its class. That is deliberate, and it means a
///     <c>LoadAsync(GuestLeftHotel e)</c> written for one handler is also woven into a sibling handler of
///     <c>ReviewGuestRosterRow</c>, where nothing can supply a <c>GuestLeftHotel</c>. Code generation used to fail
///     with a bare <see cref="UnResolvableVariableException" /> naming only the generated method. This frame catches
///     that failure for its own parameters and throws <see cref="HandlerClassMiddlewareMismatchException" />, which
///     names the method, the handler or endpoint it does not fit, and the rule.
/// </remarks>
internal class HandlerClassMiddlewareCall : MethodCall
{
    private readonly IChain _chain;

    public HandlerClassMiddlewareCall(IChain chain, Type handlerType, MethodInfo method) : base(handlerType, method)
    {
        _chain = chain;
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        using var variables = base.FindVariables(chain).GetEnumerator();
        while (true)
        {
            Variable current;
            try
            {
                if (!variables.MoveNext()) yield break;
                current = variables.Current;
            }
            catch (UnResolvableVariableException e) when (e is not HandlerClassMiddlewareMismatchException)
            {
                throw new HandlerClassMiddlewareMismatchException(_chain, HandlerType, Method, e);
            }

            yield return current;
        }
    }
}

/// <summary>
///     GH-6554. A <c>Load</c>, <c>Before</c>, <c>Validate</c> or other convention middleware method on a handler or
///     endpoint class could not be applied to one of the handlers or endpoints of that class, because Wolverine could
///     not resolve one of its parameters for that chain. Convention middleware on a class applies to every handler
///     and endpoint in it, so the usual fix is one handler or endpoint per class.
/// </summary>
public class HandlerClassMiddlewareMismatchException : UnResolvableVariableException
{
    internal HandlerClassMiddlewareMismatchException(IChain chain, Type handlerType, MethodInfo method,
        UnResolvableVariableException inner) : base(inner.DependencyType, inner.Method)
    {
        Type = inner.Type;
        MiddlewareMethod = method;
        HandlerType = handlerType;
        ExplainedMessage = BuildMessage(chain, handlerType, method, inner.DependencyType, inner.VariableName);
    }

    /// <summary>The convention middleware method that does not fit the chain.</summary>
    public MethodInfo MiddlewareMethod { get; }

    /// <summary>The handler or endpoint class declaring <see cref="MiddlewareMethod" />.</summary>
    public Type HandlerType { get; }

    internal string ExplainedMessage { get; }

    public override string Message => ExplainedMessage;

    internal static string BuildMessage(IChain chain, Type handlerType, MethodInfo method, Type dependencyType,
        string? variableName)
    {
        var middleware = $"{handlerType.FullNameInCode()}.{describe(method)}";
        var handlers = chain.HandlerCalls()
            .Select(x => $"{x.HandlerType.FullNameInCode()}.{describe(x.Method)}")
            .Distinct()
            .ToArray();
        var target = handlers.Length == 0
            ? chain.Description
            : $"{handlers.Join(", ")} ({chain.Description})";
        var named = variableName.IsEmpty() ? "" : $" named '{variableName}'";

        return
            $"The middleware method {middleware} does not fit {target}: Wolverine could not resolve its parameter of type " +
            $"{dependencyType.FullNameInCode()}{named} there. A Load, Before, Validate, Authorize, After, Finally, OnException or OnCommitFailed method " +
            "(or one marked [WolverineBefore], [WolverineAfter] and the like) on a handler or endpoint class applies to " +
            $"every handler and endpoint in that class, not only to the one it was written for. Move {method.Name}() and " +
            $"the handler or endpoint it belongs to into a class of their own: use one handler or endpoint per class " +
            "whenever the class uses middleware methods.";
    }

    private static string describe(MethodInfo method)
        => $"{method.Name}({method.GetParameters().Select(x => x.ParameterType.ShortNameInCode()).Join(", ")})";
}
