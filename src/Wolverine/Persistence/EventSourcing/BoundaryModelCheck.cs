using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using Wolverine.Configuration;

namespace Wolverine.Persistence.EventSourcing;

/// <summary>
///     GH-6748. Since JasperFx 3.36 (jasperfx#1454) the JasperFx.Events source generator treats a type used as the model
///     of a <c>[DcbModel]</c>, <c>[BoundaryModel]</c> or <c>[ReadDcbModel]</c> parameter as an identity-less boundary
///     model, and writes its evolver, with no <c>[BoundaryAggregate]</c> on it. It can only do that from a use in the
///     model's own assembly. A model declared in another assembly, with no identity and no <c>[BoundaryAggregate]</c>, gets
///     no evolver, and fetching it used to fail on the first request with
///     <c>InvalidProjectionException: No source-generated dispatcher found</c>. This check fails the handler's code
///     generation instead, naming the type and what to do about it.
/// </summary>
internal static class BoundaryModelCheck
{
    private static readonly string[] _foldMethodNames =
    [
        "Apply", "ApplyAsync", "Create", "CreateAsync", "Evolve", "EvolveAsync", "ShouldDelete", "ShouldDeleteAsync"
    ];

    /// <summary>
    ///     Throws <see cref="InvalidBoundaryModelException" /> when <paramref name="modelType" /> folds its own events but
    ///     nothing can fold them at runtime: no identity, no <c>[BoundaryAggregate]</c>, and no evolver the source
    ///     generator wrote for it
    /// </summary>
    public static void AssertCanBeFolded(Type modelType, IChain chain, string attributeName)
    {
        var handlerAssembly = chain.HandlerCalls().FirstOrDefault()?.HandlerType.Assembly;
        if (CanBeFolded(modelType, handlerAssembly)) return;

        throw new InvalidBoundaryModelException(modelType, chain, attributeName, handlerAssembly);
    }

    /// <summary>
    ///     True unless the type declares conventional fold methods, has no identity, is no boundary aggregate (marked or
    ///     inferred) and has no generated evolver
    /// </summary>
    public static bool CanBeFolded(Type modelType, Assembly? handlerAssembly = null)
    {
        if (BoundaryAggregates.IsBoundaryAggregate(modelType)) return true;
        if (hasIdentity(modelType)) return true;

        // An evolver sits in the model's assembly, or beside a projection of it, which may be the handler's
        if (hasGeneratedEvolver(modelType.Assembly, modelType)) return true;
        if (handlerAssembly != null && hasGeneratedEvolver(handlerAssembly, modelType)) return true;

        // Something other than the model itself folds it (a projection of its own), or the model has nothing to fold
        // with, which the source generator reports itself (JFXEVT007)
        return !declaresFoldMethods(modelType);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "The model type is a handler parameter type, rooted by handler discovery; this is the codegen path.")]
    private static bool hasIdentity(Type modelType)
    {
        if (modelType.GetCustomAttributes().Any(isIdentityAttribute)) return true;

        var members = modelType.GetProperties(BindingFlags.Public | BindingFlags.Instance).Cast<MemberInfo>()
            .Concat(modelType.GetFields(BindingFlags.Public | BindingFlags.Instance));

        return members.Any(x => x.Name == "Id" || x.GetCustomAttributes().Any(isIdentityAttribute));
    }

    private static bool isIdentityAttribute(Attribute attribute)
        => attribute.GetType().Name is "AggregateIdentityAttribute" or "IdentityAttribute";

    private static bool hasGeneratedEvolver(Assembly assembly, Type modelType)
    {
        try
        {
            return assembly.GetCustomAttributes<GeneratedEvolverAttribute>()
                .Any(x => x.AggregateType == modelType);
        }
        catch
        {
            // An assembly whose attributes cannot be read registers nothing, as JasperFx treats it
            return false;
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "The model type is a handler parameter type, rooted by handler discovery; this is the codegen path.")]
    private static bool declaresFoldMethods(Type modelType)
    {
        return modelType
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static |
                        BindingFlags.DeclaredOnly)
            .Any(x => _foldMethodNames.Contains(x.Name));
    }
}

/// <summary>
///     GH-6748. The model of a <c>[DcbModel]</c>, <c>[BoundaryModel]</c> or <c>[ReadDcbModel]</c> parameter has no
///     identity, is not marked <c>[BoundaryAggregate]</c>, and the JasperFx.Events source generator wrote no evolver for
///     it, so nothing could fold the events of its boundary
/// </summary>
public class InvalidBoundaryModelException : Exception
{
    internal InvalidBoundaryModelException(Type modelType, IChain chain, string attributeName, Assembly? handlerAssembly)
        : base(messageFor(modelType, chain, attributeName, handlerAssembly))
    {
        ModelType = modelType;
    }

    /// <summary>The boundary model nothing can fold</summary>
    public Type ModelType { get; }

    private static string messageFor(Type modelType, IChain chain, string attributeName, Assembly? handlerAssembly)
    {
        var name = modelType.FullNameInCode();
        var modelAssembly = modelType.Assembly.GetName().Name;
        var prefix =
            $"{name} is the [{attributeName}] model of {chain}, but it has no identity, is not marked [BoundaryAggregate] " +
            "and the JasperFx.Events source generator wrote no evolver for it, so nothing can fold its boundary's events. ";

        if (handlerAssembly != null && handlerAssembly != modelType.Assembly)
        {
            return prefix +
                   $"It is declared in the {modelAssembly} assembly, and the source generator infers a boundary model only from " +
                   $"a [{attributeName}] use in the model's own assembly, which this one in {handlerAssembly.GetName().Name} is not. " +
                   $"Mark {modelType.Name} [BoundaryAggregate] (JasperFx.Events.Aggregation) in {modelAssembly}.";
        }

        return prefix +
               $"Check that the JasperFx.Events source generator runs for the {modelAssembly} assembly (JasperFx.Events 3.36 or " +
               $"later, and no project reference that suppresses analyzers), or mark {modelType.Name} [BoundaryAggregate] " +
               "(JasperFx.Events.Aggregation).";
    }
}
