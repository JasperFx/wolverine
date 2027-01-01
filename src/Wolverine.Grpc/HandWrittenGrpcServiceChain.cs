using System.Reflection;
using System.ServiceModel;
using Grpc.Core;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using ProtoBuf.Grpc;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.Grpc.MultiTenancy;
using Wolverine.Middleware;
using Wolverine.Persistence;

namespace Wolverine.Grpc;

/// <summary>
///     Represents a hand-written code-first gRPC service class (a concrete class whose name ends in
///     <c>GrpcService</c> or that carries <see cref="WolverineGrpcServiceAttribute"/>) for which Wolverine
///     generates a thin delegation wrapper at startup. The wrapper implements the same
///     <c>[ServiceContract]</c> interface as the user's class, weaves any <c>Validate</c> /
///     <c>[WolverineBefore]</c> / <c>[WolverineAfter]</c> middleware, then delegates each call to
///     an injected instance of the user's class.
/// </summary>
public partial class HandWrittenGrpcServiceChain : Chain<HandWrittenGrpcServiceChain, ModifyHandWrittenGrpcServiceChainAttribute>,
    ICodeFile, IHasEntryPointMethods
{
    private GeneratedType? _generatedType;
    private Type? _generatedRuntimeType;
    private MethodInfo[]? _discoveredBefores;
    private MethodInfo[]? _discoveredAfters;

    /// <summary>The user's concrete service class.</summary>
    public Type ServiceClassType { get; }

    /// <summary>The <c>[ServiceContract]</c> interface the service class implements.</summary>
    public Type ServiceContractType { get; }

    /// <summary>The C# identifier for the generated wrapper type.</summary>
    public string TypeName { get; }

    /// <summary>The RPC methods discovered on <see cref="ServiceContractType"/> and classified by shape.</summary>
    public IReadOnlyList<HandWrittenRpcMethod> SupportedMethods { get; }

    /// <summary>The runtime <see cref="Type"/> of the generated wrapper once compiled. Null before compilation.</summary>
    public Type? GeneratedType => _generatedRuntimeType;

    internal string? SourceCode => _generatedType?.SourceCode;

    /// <summary>
    ///     GH-3935: the owning graph, for the <see cref="IServiceContainer"/> and
    ///     <see cref="GenerationRules"/> that <see cref="WolverineParameterAttribute.TryApply"/> needs
    ///     when the before/after hooks are woven in <c>AssembleTypes</c>. Set by
    ///     <see cref="GrpcGraph.DiscoverServices"/> after construction; null in unit-test contexts that
    ///     build the chain directly, in which case parameter attributes are simply not applied.
    /// </summary>
    internal GrpcGraph? Parent { get; set; }

    /// <summary>
    ///     GH-3935: apply any <see cref="WolverineParameterAttribute"/> on a discovered before/after
    ///     hook's parameters. A no-op when <see cref="Parent"/> was never set.
    /// </summary>
    private void applyParameterAttributes(MethodCall call)
    {
        if (Parent == null) return;
        WolverineParameterAttribute.TryApply(call, Parent.Container, Parent.Rules, this);
    }

    public HandWrittenGrpcServiceChain(Type serviceClassType)
    {
        ServiceClassType = serviceClassType ?? throw new ArgumentNullException(nameof(serviceClassType));

        ServiceContractType = FindServiceContractInterface(serviceClassType)
            ?? throw new InvalidOperationException(
                $"Hand-written gRPC service {serviceClassType.FullNameInCode()} must implement a "
                + "[ServiceContract] interface so Wolverine can generate a delegation wrapper. "
                + "Add a [ServiceContract] interface to the class or use [WolverineGrpcService] on "
                + "the interface directly (code-first generated implementation path).");

        SupportedMethods = DiscoverMethods(ServiceContractType).ToArray();
        TypeName = ResolveTypeName(serviceClassType);
        Description =
            $"Generated delegation wrapper for hand-written gRPC service {serviceClassType.FullNameInCode()} "
            + $"(contract: {ServiceContractType.FullNameInCode()})";
    }

    // --- Chain<> abstract member implementations ---

    public override string Description { get; }
    public override MiddlewareScoping Scoping => MiddlewareScoping.Grpc;
    public override IdempotencyStyle Idempotency { get; set; } = IdempotencyStyle.None;

    /// <inheritdoc />
    /// <remarks>
    ///     GH-4180. A gRPC method owes its caller a status, so a refusal is an <c>RpcException</c> rather
    ///     than the silent discard a message handler gets or the problem document an HTTP endpoint gets.
    ///     Shared across all three gRPC chain flavours — the refusal is identical in each, and three
    ///     copies of the mapping would only drift.
    /// </remarks>
    public override Frame[] BuildDeduplicationStopCondition(Variable condition, DeduplicationOutcome outcome,
        DeduplicationRequirement requirement)
        => GrpcDeduplication.BuildStopCondition(condition, outcome, requirement);


    /// <summary>
    ///     Set by <see cref="GrpcTenantIdDetection"/> (the built-in <see cref="IGrpcChainPolicy"/>
    ///     behind <see cref="WolverineGrpcOptions.TenantId"/>) when tenant detection strategies are
    ///     active. Detection is woven into unary methods that declare a <see cref="CallContext"/>
    ///     parameter. Because the delegation wrapper has no <see cref="IMessageBus"/> field of its
    ///     own, the detected tenant is applied to the request-scoped <see cref="IMessageContext"/>
    ///     via the wrapper's <see cref="IServiceProvider"/> so the user's inner service (and any
    ///     bus it resolves) observes it.
    /// </summary>
    internal GrpcTenantIdDetection? TenantDetection { get; set; }

    public override Type? InputType() => null;
    public override bool ShouldFlushOutgoingMessages() => false;
    public override bool RequiresOutbox() => false;
    public override MethodCall[] HandlerCalls() => [];
    public override bool HasAttribute<T>() => ServiceClassType.HasAttribute<T>();
    public override void ApplyParameterMatching(MethodCall call) { }

    public override bool TryInferMessageIdentity(out PropertyInfo? property)
    {
        property = null;
        return false;
    }

    public override bool TryFindVariable(string valueName, ValueSource source, Type valueType,
        out Variable variable)
    {
        variable = default!;
        return false;
    }

    public override Frame[] AddStopConditionIfNull(Variable variable) => [];
    public override void UseForResponse(MethodCall methodCall) { }

    // --- Middleware discovery (scans the service class, same pattern as GrpcServiceChain) ---

    /// <summary>
    ///     Static methods on <see cref="ServiceClassType"/> matching <c>Validate</c> / <c>Before</c>
    ///     naming conventions or carrying <c>[WolverineBefore]</c>. Includes the <c>Validate → Status?</c>
    ///     short-circuit hook. Sorted ordinally for byte-stable generated source.
    /// </summary>
    public IReadOnlyList<MethodInfo> DiscoveredBefores
        => _discoveredBefores ??= MiddlewarePolicy
            .FilterMethods<WolverineBeforeAttribute>(this, ServiceClassType.GetMethods(),
                MiddlewarePolicy.BeforeMethodNames)
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    ///     Static methods on <see cref="ServiceClassType"/> matching <c>After</c> naming conventions
    ///     or carrying <c>[WolverineAfter]</c>. Same scope and sort rules as <see cref="DiscoveredBefores"/>.
    /// </summary>
    public IReadOnlyList<MethodInfo> DiscoveredAfters
        => _discoveredAfters ??= MiddlewarePolicy
            .FilterMethods<WolverineAfterAttribute>(this, ServiceClassType.GetMethods(),
                MiddlewarePolicy.AfterMethodNames)
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .ToArray();

    // GH-6776. A method of the service class that implements an RPC of its [ServiceContract] is never middleware of
    // the service, whatever its name. Matched by name and parameter types against the contract's methods, which is
    // what implementing the interface member requires
    bool IHasEntryPointMethods.IsEntryPoint(MethodInfo method)
    {
        if (method.IsStatic) return false;

        var parameterTypes = method.GetParameters().Select(x => x.ParameterType).ToArray();
        return SupportedMethods.Any(x => x.Method.Name == method.Name &&
                                         x.Method.GetParameters().Select(p => p.ParameterType)
                                             .SequenceEqual(parameterTypes));
    }

    // --- ICodeFile ---

    string ICodeFile.FileName => TypeName;

    void ICodeFile.AssembleTypes(GeneratedAssembly assembly)
    {
        // GH-3692: see the note on GrpcServiceChain.AssembleTypes — only short-circuit when this
        // chain has already been assembled into *this* assembly, or the `codegen write` command
        // (which always starts a fresh GeneratedAssembly) writes an empty file.
        if (_generatedType != null && ReferenceEquals(_generatedType.ParentAssembly, assembly)) return;

        assembly.ReferenceAssembly(ServiceClassType.Assembly);
        assembly.ReferenceAssembly(ServiceContractType.Assembly);
        assembly.ReferenceAssembly(typeof(IMessageBus).Assembly);
        assembly.ReferenceAssembly(typeof(CallContext).Assembly);

        // The generated class implements the service contract interface from scratch.
        // The user's service class is injected as _inner; IMessageBus as _bus for middleware frames.
        _generatedType = assembly.AddType(TypeName, ServiceContractType);

        // Inject IServiceProvider rather than the service class directly. The delegation frame
        // resolves the inner instance via ActivatorUtilities.GetServiceOrCreateInstance, which
        // works whether or not ServiceClassType is explicitly registered in DI — avoiding the need
        // for callers to add a manual services.AddTransient<ServiceClassType>() registration.
        var spField = new InjectedField(typeof(IServiceProvider), "serviceProvider");
        _generatedType.AllInjectedFields.Add(spField);

        InjectedField? tenantOptionsField = null;

        // GH-4180. Declared once for the type, consumed per method; only when this chain opted in.
        InjectedField? deduplicatorField = null;
        InjectedField? deduplicationOutcomesField = null;
        if (GrpcDeduplication.AnyRequires(this, ServiceClassType, SupportedMethods.Select(x => x.Method)))
        {
            deduplicatorField = new InjectedField(typeof(IMessageDeduplicator), "deduplicator");
            _generatedType.AllInjectedFields.Add(deduplicatorField);

            // GH-5831. Counts how each deduplicated call ended
            deduplicationOutcomesField = new InjectedField(typeof(GrpcDeduplicationOutcomes), "deduplicationOutcomes");
            _generatedType.AllInjectedFields.Add(deduplicationOutcomesField);
        }

        var befores = DiscoveredBefores;
        var afters = DiscoveredAfters;

        foreach (var rpc in SupportedMethods)
        {
            var generatedMethod = _generatedType.MethodFor(rpc.Method.Name);

            // Tenant detection first. Only unary methods with a CallContext parameter qualify:
            // the CallContext is the sole route to ServerCallContext/request metadata in the
            // code-first shape, and streaming/bidi methods return IAsyncEnumerable<T> directly so
            // their bodies cannot await the detection call.
            var contextParam = rpc.Method.GetParameters()
                .FirstOrDefault(p => p.ParameterType == typeof(CallContext));
            var detectTenantId = TenantDetection != null && CanDetectTenantId(rpc);

            if (detectTenantId)
            {
                if (tenantOptionsField == null)
                {
                    tenantOptionsField = new InjectedField(typeof(WolverineGrpcOptions), "grpcOptions");
                    _generatedType.AllInjectedFields.Add(tenantOptionsField);
                }

                // Detection awaits, so the method body must be async — the delegation frame is
                // told to await the inner call rather than returning its task directly.
                generatedMethod.AsyncMode = AsyncMode.AsyncTask;
                generatedMethod.Frames.Add(new DetectGrpcTenantIdFrame(TenantDetection!, tenantOptionsField,
                    $"{contextParam!.Name}.{nameof(CallContext.ServerCallContext)}", null, spField));
            }

            // GH-4180. Deduplication runs before any middleware, gated exactly like tenant detection
            // above and for the same two reasons: the CallContext is the only route to the request
            // metadata carrying the logical id, and a streaming method returns IAsyncEnumerable<T>
            // directly so its body cannot await the claim.
            var deduplication = deduplicatorField == null
                ? null
                : GrpcDeduplication.RequirementFor(this, ServiceClassType, rpc.Method);

            if (deduplication != null)
            {
                if (contextParam == null || rpc.Kind != HandWrittenMethodKind.Unary)
                {
                    // Refuse rather than skip -- see the code-first twin.
                    throw new NotSupportedException(
                        $"Logical message deduplication is not supported on the {rpc.Kind} method '{rpc.Method.Name}' of {ServiceClassType.FullNameInCode()}. It requires a CallContext parameter (the only route to request metadata) and an awaitable return shape. Add a CallContext parameter, or remove [Deduplicated] from this service. See GH-4180");
                }

                generatedMethod.AsyncMode = AsyncMode.AsyncTask;

                // GH-6895: a deduplicated method is unary, so it returns Task<TResponse>, which the F# release frame keeps
                // in a local outside its try
                foreach (var frame in GrpcDeduplication.BuildFrames(this, deduplication,
                             $"{contextParam.Name}.{nameof(CallContext.ServerCallContext)}", deduplicatorField!, deduplicationOutcomesField!,
                             rpc.Method.ReturnType.GetGenericArguments()[0]))
                {
                    generatedMethod.Frames.Add(frame);
                }
            }

            // Before-frames require a concrete TRequest in scope. Skip for bidi methods where
            // the first parameter is IAsyncEnumerable<T> rather than a single message instance.
            // Also skip any before whose non-CallContext parameters don't match this RPC method's
            // request type — a Validate(OrderRequest) must not fire on an InvoiceRequest RPC method.
            if (rpc.Kind != HandWrittenMethodKind.BidirectionalStreaming)
            {
                // Registered middleware befores (from grpc.AddMiddleware<T>()) — cloned per method.
                foreach (var frame in CodeFirstGrpcServiceChain.CloneFrames(Middleware))
                    generatedMethod.Frames.Add(frame);

                var rpcRequestType = rpc.Method.GetParameters()[0].ParameterType;

                foreach (var before in befores)
                {
                    if (!IsBeforeApplicable(before, rpcRequestType)) continue;

                    var call = new MethodCall(ServiceClassType, before);

                    // GH-3935: the before/after hooks are the one user-authored parameter list on a
                    // gRPC service, so this is where [Entity], [All], [Queryable] and the rest of the
                    // family belong. The RPC methods themselves stay out on purpose.
                    applyParameterAttributes(call);
                    generatedMethod.Frames.Add(call);

                    var statusVar = call.Creates.FirstOrDefault(v => v.VariableType == typeof(Status?));
                    if (statusVar != null)
                        generatedMethod.Frames.Add(new GrpcValidateShortCircuitFrame(statusVar));
                }
            }

            var hasAfters = (afters.Count > 0 || Postprocessors.Count > 0) && rpc.Kind == HandWrittenMethodKind.Unary;
            if (hasAfters)
                generatedMethod.AsyncMode = AsyncMode.AsyncTask;

            // Tenant detection and deduplication (GH-4180) both force the method async, so the
            // delegation frame must await the inner call even when there are no after-frames.
            generatedMethod.Frames.Add(new DelegateToInnerServiceFrame(rpc.Method, spField, ServiceClassType,
                hasAfters || detectTenantId || deduplication != null));

            if (hasAfters)
            {
                foreach (var after in afters)
                {
                    // GH-3935: same as the before-hooks above.
                    var afterCall = new MethodCall(ServiceClassType, after);
                    applyParameterAttributes(afterCall);
                    generatedMethod.Frames.Add(afterCall);
                }

                // Registered middleware afters (from grpc.AddMiddleware<T>()) — cloned per method.
                foreach (var frame in CodeFirstGrpcServiceChain.CloneFrames(Postprocessors))
                    generatedMethod.Frames.Add(frame);
            }
        }
    }

    Task<bool> ICodeFile.AttachTypes(GenerationRules rules, Assembly assembly, IServiceProvider? services,
        string containingNamespace)
    {
        var found = this.As<ICodeFile>().AttachTypesSynchronously(rules, assembly, services, containingNamespace);
        return Task.FromResult(found);
    }

    bool ICodeFile.AttachTypesSynchronously(GenerationRules rules, Assembly assembly, IServiceProvider? services,
        string containingNamespace)
    {
        // GH-2908: resolve the generated wrapper by its full name (a targeted lookup, no GetTypes()
        // enumeration in the pre-generated/Static case); fall back to the reflective scan only if it misses.
        _generatedRuntimeType = assembly.GetType($"{containingNamespace}.{TypeName}")
                                ?? assembly.ExportedTypes.FirstOrDefault(x => x.Name == TypeName)
                                ?? assembly.GetTypes().FirstOrDefault(x => x.Name == TypeName);

        return _generatedRuntimeType != null;
    }

    /// <summary>
    ///     Hooks on the service class that fit none of its RPCs, because they take something other than what
    ///     <see cref="IsBeforeApplicable"/> allows, such as a service.
    /// </summary>
    internal IReadOnlyList<MethodInfo> FindBeforesThatNeverRun()
    {
        var requestTypes = SupportedMethods
            .Where(x => x.Kind != HandWrittenMethodKind.BidirectionalStreaming)
            .Select(x => x.Method.GetParameters()[0].ParameterType)
            .ToArray();

        return DiscoveredBefores.Where(x => !requestTypes.Any(type => IsBeforeApplicable(x, type))).ToArray();
    }

    // --- Static helpers ---

    internal static bool CanDetectTenantId(HandWrittenRpcMethod rpc)
    {
        return rpc.Kind == HandWrittenMethodKind.Unary
               && rpc.Method.GetParameters().Any(x => x.ParameterType == typeof(CallContext));
    }

    /// <summary>
    ///     Returns <c>true</c> when <paramref name="before"/> can be called in the context of an RPC
    ///     method whose first parameter is <paramref name="rpcRequestType"/>. A before method is applicable
    ///     when all of its non-<see cref="CallContext"/> parameters are assignable from
    ///     <paramref name="rpcRequestType"/>. This prevents a <c>Validate(OrderRequest)</c> from firing
    ///     inside an <c>InvoiceRequest</c> RPC method where no <c>OrderRequest</c> variable is in scope.
    /// </summary>
    private static bool IsBeforeApplicable(MethodInfo before, Type rpcRequestType)
    {
        foreach (var p in before.GetParameters())
        {
            if (p.ParameterType == typeof(CallContext)) continue;

            // GH-3935: a parameter carrying a WolverineParameterAttribute ([Entity], [All],
            // [Queryable], ...) is resolved by that attribute, not bound from the RPC request, so it
            // must not disqualify the hook. Without this the applicability rule silently drops
            // exactly the before-hooks the attribute family exists to enable -- the attribute would
            // appear to do nothing at all.
            if (p.HasAttribute<WolverineParameterAttribute>()) continue;
            if (!p.ParameterType.IsAssignableFrom(rpcRequestType)) return false;
        }
        return true;
    }

    /// <summary>
    ///     Derives the wrapper type name from the service class. Strips the <c>GrpcService</c> suffix
    ///     (if present) and appends <c>GrpcHandler</c>:
    ///     <c>OrderGrpcService</c> → <c>OrderGrpcHandler</c>,
    ///     <c>MyOrderManager</c> → <c>MyOrderManagerGrpcHandler</c>.
    /// </summary>
    public static string ResolveTypeName(Type serviceClassType)
    {
        var name = serviceClassType.Name;
        if (name.EndsWith("GrpcService", StringComparison.Ordinal))
            return name[..^"GrpcService".Length] + "GrpcHandler";
        return name + "GrpcHandler";
    }

    /// <summary>
    ///     Returns the first <c>[ServiceContract]</c> interface on <paramref name="serviceClassType"/>,
    ///     or <c>null</c> if none exists.
    /// </summary>
    public static Type? FindServiceContractInterface(Type serviceClassType)
        => serviceClassType.GetInterfaces()
            .FirstOrDefault(i => i.IsDefined(typeof(ServiceContractAttribute), inherit: false));

    /// <summary>
    ///     Discovers and classifies the RPC methods on <paramref name="contractInterface"/>.
    ///     Methods whose signatures don't match a supported protobuf-net.Grpc shape are skipped.
    ///     Results are sorted by method name for byte-stable generated source.
    /// </summary>
    public static IEnumerable<HandWrittenRpcMethod> DiscoverMethods(Type contractInterface)
    {
        var results = new List<HandWrittenRpcMethod>();

        foreach (var method in contractInterface.GetMethods())
        {
            var kind = ClassifyMethod(method);
            if (kind == null) continue;
            results.Add(new HandWrittenRpcMethod(method, kind.Value));
        }

        results.Sort(static (a, b) => string.CompareOrdinal(a.Method.Name, b.Method.Name));
        return results;
    }

    /// <summary>
    ///     Classifies a single interface method against the protobuf-net.Grpc code-first shapes.
    ///     Handles the bidi case (first parameter is <c>IAsyncEnumerable&lt;TRequest&gt;</c>)
    ///     in addition to the unary and server-streaming shapes that
    ///     <see cref="CodeFirstGrpcServiceChain"/> already supports.
    ///     Returns <c>null</c> when the method doesn't match any recognised shape.
    /// </summary>
    private static HandWrittenMethodKind? ClassifyMethod(MethodInfo method)
    {
        var parameters = method.GetParameters();
        if (parameters.Length == 0 || parameters.Length > 2) return null;

        // Optional second parameter must be CallContext.
        if (parameters.Length == 2 && parameters[1].ParameterType != typeof(CallContext)) return null;

        var firstParam = parameters[0].ParameterType;

        // Bidi: first param is IAsyncEnumerable<TRequest>
        if (firstParam.IsGenericType && firstParam.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>))
        {
            if (method.ReturnType == typeof(Task)) return HandWrittenMethodKind.BidirectionalStreaming;
            if (method.ReturnType.IsGenericType &&
                method.ReturnType.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>))
                return HandWrittenMethodKind.BidirectionalStreaming;
            return null;
        }

        // Unary and server-streaming: first param must be a concrete message type.
        if (!firstParam.IsClass || firstParam.IsAbstract) return null;
        if (!method.ReturnType.IsGenericType) return null;

        var returnOpen = method.ReturnType.GetGenericTypeDefinition();
        if (returnOpen == typeof(Task<>)) return HandWrittenMethodKind.Unary;
        if (returnOpen == typeof(IAsyncEnumerable<>)) return HandWrittenMethodKind.ServerStreaming;

        return null;
    }
}

/// <summary>
///     Classifies a hand-written code-first gRPC interface method by its protobuf-net.Grpc C# shape.
///     Extends the shapes supported by <see cref="CodeFirstGrpcServiceChain"/> with
///     <see cref="BidirectionalStreaming"/> for the <c>IAsyncEnumerable&lt;TReq&gt; → IAsyncEnumerable&lt;TResp&gt;</c>
///     bidi pattern that only hand-written services implement directly.
/// </summary>
public enum HandWrittenMethodKind
{
    /// <summary>Unary: <c>Task&lt;TResponse&gt; Name(TRequest[, CallContext])</c>.</summary>
    Unary,

    /// <summary>Server-streaming: <c>IAsyncEnumerable&lt;TResponse&gt; Name(TRequest[, CallContext])</c>.</summary>
    ServerStreaming,

    /// <summary>
    ///     Bidi streaming: <c>IAsyncEnumerable&lt;TResponse&gt; Name(IAsyncEnumerable&lt;TRequest&gt;[, CallContext])</c>
    ///     or <c>Task Name(IAsyncEnumerable&lt;TRequest&gt;[, CallContext])</c>. The hand-written service
    ///     implements the full bidi loop; Wolverine generates a pure delegation wrapper. Before-frames
    ///     are not woven for bidi — there is no single request instance in scope before the loop begins.
    /// </summary>
    BidirectionalStreaming
}

/// <summary>A single hand-written RPC method paired with its <see cref="HandWrittenMethodKind"/>.</summary>
/// <param name="Method">Reflection handle to the interface method.</param>
/// <param name="Kind">The RPC shape Wolverine classified this method as.</param>
public readonly record struct HandWrittenRpcMethod(MethodInfo Method, HandWrittenMethodKind Kind);

/// <summary>
///     Resolves the hand-written service instance via
///     <c>ActivatorUtilities.GetServiceOrCreateInstance</c> and delegates the RPC call to it.
///     Using <see cref="IServiceProvider"/> rather than a direct constructor injection of the
///     service class avoids requiring an explicit DI registration for the inner type — the
///     activator will construct it from the request-scoped provider if it isn't already registered.
///     For unary methods with after-frames the return value is awaited so after-frames can run
///     before the response is sent. For server-streaming and bidi shapes the inner call is returned
///     directly — the inner service owns the streaming lifecycle.
/// </summary>
internal sealed class DelegateToInnerServiceFrame : SyncFrame
{
    private readonly MethodInfo _interfaceMethod;
    private readonly InjectedField _spField;
    private readonly Type _serviceClassType;
    private readonly bool _awaitResult;

    public DelegateToInnerServiceFrame(MethodInfo interfaceMethod, InjectedField spField,
        Type serviceClassType, bool awaitResult)
    {
        _interfaceMethod = interfaceMethod;
        _spField = spField;
        _serviceClassType = serviceClassType;
        _awaitResult = awaitResult;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        var parameters = _interfaceMethod.GetParameters();
        var args = string.Join(", ", parameters.Select((p, i) => p.Name ?? $"arg{i}"));

        // GH-6895: typed as the contract, so a service class that implements an RPC explicitly (as every F# class does)
        // is still called through it
        var innerType = _serviceClassType.FullNameInCode();
        writer.Write(
            $"{_interfaceMethod.DeclaringType!.FullNameInCode()} inner = {typeof(Microsoft.Extensions.DependencyInjection.ActivatorUtilities).FullNameInCode()}"
            + $".GetServiceOrCreateInstance<{innerType}>({_spField.Usage});");

        var call = $"inner.{_interfaceMethod.Name}({args})";

        if (_awaitResult)
        {
            writer.Write($"var result = await {call};");
            Next?.GenerateCode(method, writer);
            writer.Write("return result;");
        }
        else
        {
            writer.Write($"return {call};");
            Next?.GenerateCode(method, writer);
        }
    }

    /// <summary>GH-6895. The RPC's arguments, so F# names them in the member's signature rather than discarding them</summary>
    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
        => ProtoFirstFSharp.FindArguments(chain, _interfaceMethod);

    /// <summary>
    ///     GH-6895. The F# form of <see cref="GenerateCode" />. An F# class implements an interface explicitly, so the
    ///     inner service is upcast to the contract before its member is called. The call is the member's value, or
    ///     inside <c>task { }</c> it is bound with <c>let!</c> and returned after the frames that follow it
    /// </summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        var parameters = _interfaceMethod.GetParameters();
        var args = string.Join(", ", parameters.Select((p, i) => p.Name ?? $"arg{i}"));

        writer.Write(
            $"let inner = {typeof(Microsoft.Extensions.DependencyInjection.ActivatorUtilities).FSharpName()}"
            + $".GetServiceOrCreateInstance<{_serviceClassType.FSharpName()}>({_spField.FSharpUsage})");

        var call = $"(inner :> {_interfaceMethod.DeclaringType!.FSharpName()}).{_interfaceMethod.Name}({args})";

        if (method.AsyncMode == AsyncMode.AsyncTask && _interfaceMethod.ReturnType == typeof(Task))
        {
            writer.Write($"do! {call}");
            Next?.GenerateFSharpCode(method, writer);
            return;
        }

        CodeFirstFSharp.WriteForward(method, writer, call, Next);
    }
}
