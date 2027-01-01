using System.Reflection;
using Grpc.Core;
using JasperFx.CodeGeneration.Frames;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Logging;
using Wolverine.Attributes;
using Wolverine.Grpc.MultiTenancy;

namespace Wolverine.Grpc;

/// <summary>
///     A <c>Validate</c>, a <c>[Deduplicated]</c> and <c>TenantId.AssertExists()</c> each refuse a call, but not on every
///     shape of gRPC service. Where one of them can't work, the call goes through as if it weren't there, so the start
///     says so.
/// </summary>
internal static class GrpcSafeguards
{
    public static void WarnAboutSkipped(GrpcGraph graph, GrpcTenantIdDetection tenantDetection, ILogger logger)
    {
        foreach (var chain in graph.HandWrittenChains)
        {
            warnAboutSkippedHooks(chain, logger);
        }

        warnAboutIgnoredDeduplication(graph, logger);

        if (!tenantDetection.AssertTenantExists) return;

        if (tenantDetection.Strategies.Count == 0)
        {
            logger.LogWarning(
                "TenantId.AssertExists() does nothing, because Wolverine has no way to find the tenant id of a gRPC call, so a call without one isn't refused. Add one, such as TenantId.IsRequestHeaderValue() or TenantId.IsClaimTypeNamed()");
            return;
        }

        foreach (var chain in graph.HandWrittenChains)
        {
            warnAboutUncheckedTenants(chain.ServiceClassType, "a unary method",
                chain.SupportedMethods.Where(x => !HandWrittenGrpcServiceChain.CanDetectTenantId(x)).Select(x => x.Method), logger);
        }

        foreach (var chain in graph.CodeFirstChains)
        {
            warnAboutUncheckedTenants(chain.ServiceContractType, "a unary or client-streaming method",
                chain.SupportedMethods.Where(x => !CodeFirstGrpcServiceChain.CanDetectTenantId(x)).Select(x => x.Method), logger);
        }
    }

    /// <summary>
    ///     A service class that is mapped as it is, without a generated class that could refuse a call.
    /// </summary>
    public static void WarnAboutSkipped(Type serviceType, GrpcTenantIdDetection? tenantDetection, ILogger logger)
    {
        var deduplicated = serviceType.GetMethods().Where(isDeduplicated).Select(x => x.Name).Distinct().ToList();
        if (isDeduplicated(serviceType)) deduplicated.Insert(0, "the class");

        if (deduplicated.Count > 0)
        {
            logger.LogWarning(
                "[Deduplicated] does nothing on the gRPC service {ServiceType} ({Places}), so a repeated call runs again. The class is mapped as it is, without a generated class that could look for the key. Put the attribute on a message handler that the RPC method calls, with a member of the message as the key, or use an abstract [WolverineGrpcService] stub",
                serviceType.FullNameInCode(), deduplicated.Join(", "));
        }

        if (tenantDetection is { AssertTenantExists: true, Strategies.Count: > 0 })
        {
            logger.LogWarning(
                "TenantId.AssertExists() doesn't cover the gRPC service {ServiceType}, so a call without a tenant id isn't refused there. The class is mapped as it is, without a generated class that could look for the tenant id. Check it in the RPC methods or through authorization, or use an abstract [WolverineGrpcService] stub",
                serviceType.FullNameInCode());
        }
    }

    /// <summary>
    ///     The hooks of a generated code-first service come off the handler classes, where they run in the handler's own
    ///     pipeline too, and can take services there. So this is only about the hooks that are meant for gRPC.
    /// </summary>
    public static void WarnAboutSkippedHandlerHooks(GrpcGraph graph, ILogger logger)
    {
        // One handler class can be behind several services, and a hook that doesn't fit one can fit another
        var skipped = graph.CodeFirstChains.SelectMany(x => x.FindBefores())
            .GroupBy(x => x.Before, x => x.Runs)
            .Where(x => !x.Any(runs => runs) && isForGrpc(x.Key))
            .Select(x => x.Key)
            .GroupBy(x => x.ReflectedType!);

        foreach (var hooks in skipped)
        {
            logger.LogWarning(
                "Wolverine never calls {Methods} of {HandlerType} in front of a gRPC call, so such a call isn't checked by it. In a generated code-first service a hook can only take the request, a CallContext, and parameters with an attribute such as [Entity]. Move a check that needs anything else, such as a service, into the message handler",
                hooks.Select(x => x.Name).Distinct().Join(", "), hooks.Key.FullNameInCode());
        }
    }

    private static void warnAboutSkippedHooks(HandWrittenGrpcServiceChain chain, ILogger logger)
    {
        var hooks = chain.FindBeforesThatNeverRun();
        if (hooks.Count == 0) return;

        logger.LogWarning(
            "Wolverine never calls {Methods} on the gRPC service {ServiceType}, so a call isn't checked by it. On a hand-written service class a hook can only take the request of a unary or server-streaming RPC, a CallContext, and parameters with an attribute such as [Entity]. Move a check that needs anything else, such as a service, into the RPC method or the message handler. Mark a method that is no hook with [WolverineIgnore]",
            hooks.Select(x => x.Name).Distinct().Join(", "), chain.ServiceClassType.FullNameInCode());
    }

    private static void warnAboutIgnoredDeduplication(GrpcGraph graph, ILogger logger)
    {
        foreach (var chain in graph.Chains)
        {
            var methods = chain.SupportedMethods
                .Where(x => GrpcDeduplication.RequirementFor(chain, chain.StubType, x.Method) == null)
                .Select(chain.StubMethodFor)
                .OfType<MethodInfo>()
                .Where(isDeduplicated)
                .ToArray();

            if (methods.Length == 0) continue;

            logger.LogWarning(
                "[Deduplicated] does nothing on {Methods} of the proto-first gRPC stub {StubType}, so a repeated call runs again. Wolverine only reads it from the stub class, for all of its RPCs. To deduplicate one RPC, put the attribute on its message handler, with a member of the request as the key",
                methods.Select(x => x.Name).Join(", "), chain.StubType.FullNameInCode());
        }

        foreach (var chain in graph.HandWrittenChains)
        {
            var map = chain.ServiceClassType.GetInterfaceMap(chain.ServiceContractType);

            var methods = chain.SupportedMethods
                .Where(x => GrpcDeduplication.RequirementFor(chain, chain.ServiceClassType, x.Method) == null)
                .Where(x => isDeduplicated(map.TargetMethods[Array.IndexOf(map.InterfaceMethods, x.Method)]))
                .ToArray();

            if (methods.Length == 0) continue;

            logger.LogWarning(
                "[Deduplicated] does nothing on {Methods} of the gRPC service {ServiceType}, so a repeated call runs again. Wolverine reads it from the methods of the contract {ContractType}, or from the service class for all of its methods. Move the attribute to the contract's method",
                methods.Select(x => x.Method.Name).Join(", "), chain.ServiceClassType.FullNameInCode(),
                chain.ServiceContractType.FullNameInCode());
        }
    }

    private static void warnAboutUncheckedTenants(Type serviceType, string coveredMethod, IEnumerable<MethodInfo> methods,
        ILogger logger)
    {
        var names = methods.Select(x => x.Name).ToArray();
        if (names.Length == 0) return;

        logger.LogWarning(
            "TenantId.AssertExists() doesn't cover {Methods} of the gRPC service {ServiceType}, so a call without a tenant id isn't refused there. Wolverine can only look for the tenant id in {CoveredMethod} with a CallContext parameter. Add the parameter if that is all that is missing, or else check the tenant id in the message handler or through authorization",
            names.Join(", "), serviceType.FullNameInCode(), coveredMethod);
    }

    private static bool isDeduplicated(MemberInfo member)
    {
        return member.IsDefined(typeof(DeduplicatedAttribute), inherit: true);
    }

    private static bool isForGrpc(MethodInfo hook)
    {
        return hook.TryGetAttribute<ScopedMiddlewareAttribute>(out var att) && att.Scoping == MiddlewareScoping.Grpc ||
               new MethodCall(hook.ReflectedType!, hook).Creates.Any(x => x.VariableType == typeof(Status?));
    }
}
