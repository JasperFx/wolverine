using System.Reflection;
using JasperFx.CodeGeneration.Frames;
using JasperFx.Core.Reflection;
using Wolverine.Configuration;

namespace Wolverine.Middleware;

/// <summary>
///     GH-6551. One <c>OnCommitFailed</c> method of a chain: the exception type it takes, and where it came from
/// </summary>
public sealed class CommitFailureHandler
{
    private CommitFailureHandler(Type declaringType, MethodInfo method, bool fromMiddleware)
    {
        DeclaringType = declaringType;
        Method = method;
        FromMiddleware = fromMiddleware;
        ExceptionType = method.GetParameters()[0].ParameterType;
    }

    /// <summary>The handler, endpoint or middleware type the method is on</summary>
    public Type DeclaringType { get; }

    public MethodInfo Method { get; }

    /// <summary>False for a method on the handler or endpoint type itself</summary>
    public bool FromMiddleware { get; }

    /// <summary>The method's first parameter: the exception types of a failed commit it runs for</summary>
    public Type ExceptionType { get; }

    internal static CommitFailureHandler For(IChain chain, Type declaringType, MethodInfo method, bool fromMiddleware)
    {
        var parameters = method.GetParameters();
        if (parameters.Length == 0 || !typeof(Exception).IsAssignableFrom(parameters[0].ParameterType))
        {
            throw new InvalidWolverineMiddlewareException(
                $"OnCommitFailed method '{method.Name}' on type '{declaringType.FullNameInCode()}' must have an Exception type as its first parameter.");
        }

        return new CommitFailureHandler(declaringType, method, fromMiddleware);
    }

    internal MethodCall BuildCall(IChain chain)
    {
        // GH-6554. A method on the handler or endpoint class applies to every chain of that class, so one whose
        // parameters a sibling chain cannot supply fails with the error that names the method and the rule
        var call = FromMiddleware
            ? new MethodCall(DeclaringType, Method)
            : new HandlerClassMiddlewareCall(chain, DeclaringType, Method);
        call.CommentText = "The transaction's commit failed, so this OnCommitFailed method gets its say";

        chain.ApplyParameterMatching(call);

        // The catch block is inside the scope that declares everything the chain created, so a value returned here
        // needs a name of its own
        foreach (var created in call.Creates)
        {
            if (created.Usage.Length > 0 && !created.Usage.StartsWith("(", StringComparison.Ordinal))
            {
                created.OverrideName("onCommitFailed" + char.ToUpperInvariant(created.Usage[0]) + created.Usage[1..]);
            }
        }

        return call;
    }

    public override string ToString() => $"{DeclaringType.FullNameInCode()}.{Method.Name}({ExceptionType.Name})";
}
