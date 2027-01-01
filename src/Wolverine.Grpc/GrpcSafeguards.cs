using System.Reflection;
using Grpc.Core;
using JasperFx.CodeGeneration.Frames;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Logging;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.Grpc.MultiTenancy;
using Wolverine.Persistence;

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
        foreach (var chain in graph.Chains)
        {
            warnAboutSkippedHooks(chain.StubType, chain.FindBeforesThatNeverRun(),
                "On a proto-first stub a hook only runs in front of a unary or server-streaming RPC that has everything it takes. Move the check into the message handler.",
                logger);
        }

        foreach (var chain in graph.HandWrittenChains)
        {
            warnAboutSkippedHooks(chain.ServiceClassType, chain.FindBeforesThatNeverRun(),
                "On a hand-written service class a hook can only take the request of a unary or server-streaming RPC, a CallContext, and parameters with an attribute such as [Entity]. Move a check that needs anything else, such as a service, into the RPC method or the message handler.",
                logger);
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
                "Wolverine never calls {Methods} of {HandlerType} in front of a gRPC call, so such a call isn't checked by it. In a generated code-first service a hook can only take the request of a unary or server-streaming RPC, a CallContext, and parameters with an attribute such as [Entity]. Move a check that needs anything else, such as a service, into the message handler",
                hooks.Select(x => x.Name).Distinct().Join(", "), hooks.Key.FullNameInCode());
        }
    }

    private static void warnAboutSkippedHooks(Type serviceType, IReadOnlyList<MethodInfo> hooks, string whatToDo,
        ILogger logger)
    {
        if (hooks.Count == 0) return;

        logger.LogWarning(
            "Wolverine never calls {Methods} on the gRPC service {ServiceType}, so a call isn't checked by it. {WhatToDo} Mark a method that is no hook with [WolverineIgnore]",
            hooks.Select(x => x.Name).Distinct().Join(", "), serviceType.FullNameInCode(), whatToDo);
    }

    private static void warnAboutIgnoredDeduplication(GrpcGraph graph, ILogger logger)
    {
        foreach (var chain in graph.Chains)
        {
            warnAboutIgnoredDeduplication(chain, chain.StubType,
                chain.SupportedMethods.Select(x => (x.Method, chain.StubMethodFor(x))),
                "the stub class, for all of its RPCs. To deduplicate one RPC, put the attribute on its message handler, with a member of the request as the key",
                logger);
        }

        foreach (var chain in graph.HandWrittenChains)
        {
            var map = chain.ServiceClassType.GetInterfaceMap(chain.ServiceContractType);

            warnAboutIgnoredDeduplication(chain, chain.ServiceClassType,
                chain.SupportedMethods.Select(x =>
                    (x.Method, (MethodInfo?)map.TargetMethods[Array.IndexOf(map.InterfaceMethods, x.Method)])),
                $"the methods of the contract {chain.ServiceContractType.FullNameInCode()}, or from the service class for all of its methods. Move the attribute to the contract's method",
                logger);
        }
    }

    private static void warnAboutIgnoredDeduplication(IChain chain, Type serviceType,
        IEnumerable<(MethodInfo Rpc, MethodInfo? Implementation)> methods, string whereItBelongs, ILogger logger)
    {
        var ignored = methods
            .Select(x => (x.Rpc.Name, Attribute: x.Implementation?.GetCustomAttribute<DeduplicatedAttribute>(),
                Requirement: GrpcDeduplication.RequirementFor(chain, serviceType, x.Rpc)))
            .Where(x => x.Attribute != null)
            .ToArray();

        var unprotected = ignored.Where(x => x.Requirement == null).Select(x => x.Name).ToArray();
        if (unprotected.Length > 0)
        {
            logger.LogWarning(
                "[Deduplicated] does nothing on {Methods} of the gRPC service {ServiceType}, so a repeated call runs again. Wolverine only reads it from {WhereItBelongs}",
                unprotected.Join(", "), serviceType.FullNameInCode(), whereItBelongs);
        }

        // Deduplicated all the same, but not as the attribute says: it can ask for a key that the other one leaves optional
        var different = ignored.Where(x => x.Requirement != null && !hasSettingsOf(x.Requirement, x.Attribute!))
            .Select(x => x.Name).ToArray();
        if (different.Length > 0)
        {
            logger.LogWarning(
                "The settings of [Deduplicated] on {Methods} of the gRPC service {ServiceType} are ignored, and other ones apply. Wolverine only reads them from {WhereItBelongs}",
                different.Join(", "), serviceType.FullNameInCode(), whereItBelongs);
        }
    }

    // Only the settings that gRPC has a use for, and without the checks of WindowFor() and LeaseFor(): a setting that is
    // ignored can't stop the application
    private static bool hasSettingsOf(DeduplicationRequirement requirement, DeduplicatedAttribute attribute)
    {
        return isHeader(requirement.Source) == isHeader(attribute.Source)
               && headerOf(requirement.Key).EqualsIgnoreCase(headerOf(attribute.Key))
               && requirement.Required == attribute.Required
               && (requirement.Window ?? TimeSpan.Zero) == TimeSpan.FromSeconds(attribute.WindowInSeconds)
               && requirement.LeaseDisabled == (attribute.LeaseInSeconds == DeduplicatedAttribute.NoLease)
               && (requirement.LeaseDisabled ||
                   (requirement.Lease ?? TimeSpan.Zero) == TimeSpan.FromSeconds(attribute.LeaseInSeconds));
    }

    private static bool isHeader(ValueSource source) => source is ValueSource.Anything or ValueSource.Header;

    private static string headerOf(string? key) => key ?? DeduplicationRequirement.DefaultHeaderName;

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
