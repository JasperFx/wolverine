using System.Reflection;
using System.ServiceModel;
using Grpc.Core;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using ProtoBuf.Grpc;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.Grpc.MultiTenancy;
using Wolverine.Middleware;
using Wolverine.Persistence;

namespace Wolverine.Grpc;

/// <summary>
///     Represents a code-first gRPC service contract (a <c>[ServiceContract]</c> interface marked
///     with <see cref="WolverineGrpcServiceAttribute"/>) for which Wolverine will generate a concrete
///     implementing class at startup. Each method on the interface that matches a supported
///     protobuf-net.Grpc signature is forwarded to the Wolverine message bus:
///     <list type="bullet">
///       <item>Unary <c>Task&lt;TResponse&gt; Name(TRequest[, CallContext])</c> →
///             <see cref="IMessageBus.InvokeAsync{T}"/></item>
///       <item>Server-streaming <c>IAsyncEnumerable&lt;TResponse&gt; Name(TRequest[, CallContext])</c> →
///             <see cref="IMessageBus.StreamAsync{TResponse}"/></item>
///       <item>Client-streaming <c>Task&lt;TResponse&gt; Name(IAsyncEnumerable&lt;TRequest&gt;[, CallContext])</c> →
///             <see cref="IMessageBus.StreamAsync{TRequest, TResponse}"/></item>
///     </list>
/// </summary>
public partial class CodeFirstGrpcServiceChain : Chain<CodeFirstGrpcServiceChain, ModifyCodeFirstGrpcServiceChainAttribute>,
    ICodeFile, IHasEntryPointMethods
{
    private static readonly PropertyInfo CallContextCancellationTokenProperty =
        typeof(CallContext).GetProperty(nameof(CallContext.CancellationToken))!;

    private GeneratedType? _generatedType;
    private Type? _generatedRuntimeType;
    private IEnumerable<Assembly>? _applicationAssemblies;

    /// <summary>
    ///     The <c>[ServiceContract]</c> interface annotated with <see cref="WolverineGrpcServiceAttribute"/>
    ///     that this chain was built from.
    /// </summary>
    public Type ServiceContractType { get; }

    /// <summary>
    ///     The C# identifier for the generated implementation type.
    ///     Derived from the interface name with the leading <c>I</c> stripped and <c>GrpcHandler</c> appended:
    ///     <c>IPingService</c> → <c>PingServiceGrpcHandler</c>.
    /// </summary>
    public string TypeName { get; }

    /// <summary>
    ///     The code-first RPC methods discovered on <see cref="ServiceContractType"/> and classified
    ///     as Wolverine-supported shapes.
    /// </summary>
    public IReadOnlyList<CodeFirstRpcMethod> SupportedMethods { get; }

    /// <summary>
    ///     The runtime <see cref="Type"/> of the generated implementation once compiled. Null before compilation.
    /// </summary>
    public Type? GeneratedType => _generatedRuntimeType;

    internal string? SourceCode => _generatedType?.SourceCode;

    public CodeFirstGrpcServiceChain(Type serviceContractType)
    {
        ServiceContractType = serviceContractType ?? throw new ArgumentNullException(nameof(serviceContractType));
        SupportedMethods = DiscoverMethods(serviceContractType).ToArray();
        TypeName = ResolveTypeName(serviceContractType);
        Description = $"Generated code-first gRPC service implementation for {serviceContractType.FullNameInCode()}";
    }

    // --- Middleware discovery (scans handler types for each RPC's request message) ---
    //
    // In Wolverine, static Before/Validate/After hook methods live on the handler class — the same
    // class that owns the Handle/HandleAsync/Consume/ConsumeAsync method for that message. Code-first
    // gRPC chains follow this idiom: for each RPC method, the chain scans the application assemblies
    // for types that handle the request type and checks them for middleware hooks.
    //
    // Assembly scanning is used instead of HandlerGraph because AssembleTypes fires before
    // HandlerGraph.Compile() runs (MapWolverineGrpcServices is called in the middleware pipeline,
    // before WolverineRuntime.StartAsync). ApplicationAssemblies is set by GrpcGraph.DiscoverServices
    // immediately after the chain is constructed. If it is null (unit-test contexts that construct
    // the chain directly), HandlerTypesFor yields nothing and the before/after path is a no-op.

    private static readonly HashSet<string> HandlerMethodNames =
        new(StringComparer.Ordinal) { "Handle", "HandleAsync", "Consume", "ConsumeAsync" };

    // GH-6776 / GH-6790. The middleware hooks come off the handler classes, so the entry points to keep out are their
    // message handlers: a [WolverineHandler] method named Validate or Load is a handler, not a before hook
    bool IHasEntryPointMethods.IsEntryPoint(MethodInfo method) => method.HasAttribute<WolverineHandlerAttribute>();

    /// <summary>
    ///     GH-3935: the owning graph, for the <see cref="IServiceContainer"/> and
    ///     <see cref="GenerationRules"/> that <see cref="WolverineParameterAttribute.TryApply"/> needs
    ///     when the before/after hooks are woven in <c>AssembleTypes</c>. Set by
    ///     <see cref="GrpcGraph.DiscoverServices"/> after construction, on the same footing as
    ///     <see cref="ApplicationAssemblies"/> below -- null in unit-test contexts that build the chain
    ///     directly, in which case parameter attributes are simply not applied.
    /// </summary>
    internal GrpcGraph? Parent { get; set; }

    /// <summary>
    ///     GH-3935: apply any <see cref="WolverineParameterAttribute"/> on a discovered before/after
    ///     hook's parameters. A no-op when <see cref="Parent"/> was never set, which keeps chains built
    ///     directly in a unit test working exactly as before.
    /// </summary>
    private void applyParameterAttributes(MethodCall call)
    {
        if (Parent == null) return;
        WolverineParameterAttribute.TryApply(call, Parent.Container, Parent.Rules, this);
    }

    /// <summary>
    ///     The application assemblies to scan for handler types. Set by <see cref="GrpcGraph.DiscoverServices"/>
    ///     after construction. Null in unit-test contexts that build the chain directly.
    /// </summary>
    internal IEnumerable<Assembly>? ApplicationAssemblies
    {
        get => _applicationAssemblies;
        set => _applicationAssemblies = value;
    }

    /// <summary>
    ///     Scans <see cref="ApplicationAssemblies"/> for classes that handle <paramref name="requestType"/>
    ///     (i.e. have a Handle/HandleAsync/Consume/ConsumeAsync method whose first parameter is
    ///     <paramref name="requestType"/>). Yields nothing when assemblies have not been set.
    /// </summary>
    private IEnumerable<Type> HandlerTypesFor(Type requestType)
    {
        if (_applicationAssemblies == null) yield break;
        foreach (var assembly in _applicationAssemblies)
        {
            foreach (var type in assembly.GetExportedTypes())
            {
                if (!type.IsClass) continue;
                if (handledTypes(type).Contains(requestType))
                    yield return type;
            }
        }
    }

    private static IEnumerable<Type> handledTypes(Type type)
    {
        return type.GetMethods()
            .Where(m => HandlerMethodNames.Contains(m.Name) && m.GetParameters().Length > 0)
            .Select(m => m.GetParameters()[0].ParameterType);
    }

    /// <summary>
    ///     The exported classes of these assemblies that look like a message handler, by the type they handle. Goes over the
    ///     types once, however many RPCs there are.
    /// </summary>
    internal static ILookup<Type, Type> FindHandlerTypes(IEnumerable<Assembly> assemblies)
    {
        return assemblies.SelectMany(x => x.GetExportedTypes())
            .Where(x => x.IsClass)
            .SelectMany(x => handledTypes(x).Distinct().Select(requestType => (requestType, HandlerType: x)))
            .ToLookup(x => x.requestType, x => x.HandlerType);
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
    ///     active. Detection is woven into unary and client-streaming methods that declare a
    ///     <see cref="CallContext"/> parameter — that is the only route to the underlying
    ///     <see cref="ServerCallContext"/> (and its request metadata) in the code-first shape, and
    ///     both shapes return <see cref="Task{TResult}"/> so the generated body can await the
    ///     detection call before dispatching. Server-streaming methods return
    ///     <see cref="IAsyncEnumerable{T}"/> directly and cannot host the async detection call.
    /// </summary>
    internal GrpcTenantIdDetection? TenantDetection { get; set; }

    public override Type? InputType() => null;
    public override bool ShouldFlushOutgoingMessages() => false;
    public override bool RequiresOutbox() => false;
    public override MethodCall[] HandlerCalls() => [];
    public override bool HasAttribute<T>() => ServiceContractType.HasAttribute<T>();
    public override void ApplyParameterMatching(MethodCall call) { }

    public override bool TryInferMessageIdentity(out PropertyInfo? property)
    {
        property = null;
        return false;
    }

    public override bool TryFindVariable(string valueName, ValueSource source, Type valueType, out Variable variable)
    {
        variable = default!;
        return false;
    }

    public override Frame[] AddStopConditionIfNull(Variable variable) => [];
    public override void UseForResponse(MethodCall methodCall) { }

    // ---

    string ICodeFile.FileName => TypeName;

    void ICodeFile.AssembleTypes(GeneratedAssembly assembly)
    {
        // GH-3692: see the note on GrpcServiceChain.AssembleTypes — only short-circuit when this
        // chain has already been assembled into *this* assembly, or the `codegen write` command
        // (which always starts a fresh GeneratedAssembly) writes an empty file.
        if (_generatedType != null && ReferenceEquals(_generatedType.ParentAssembly, assembly)) return;

        assembly.ReferenceAssembly(ServiceContractType.Assembly);
        assembly.ReferenceAssembly(typeof(IMessageBus).Assembly);
        assembly.ReferenceAssembly(typeof(CallContext).Assembly);

        // assembly.AddType detects that ServiceContractType is an interface and calls Implements() —
        // the generated class will declare: public sealed class PingServiceGrpcHandler : IPingService
        _generatedType = assembly.AddType(TypeName, ServiceContractType);

        // IMessageBus is injected directly. No WolverineGrpcServiceBase needed for generated types
        // since users only extend that to get Bus exposed on hand-written services.
        var busField = new InjectedField(typeof(IMessageBus), "bus");
        _generatedType.AllInjectedFields.Add(busField);

        InjectedField? tenantOptionsField = null;

        // GH-4180. Declared once for the type, consumed per method; only when this chain opted in.
        InjectedField? deduplicatorField = null;
        InjectedField? deduplicationOutcomesField = null;
        if (GrpcDeduplication.AnyRequires(this, ServiceContractType, SupportedMethods.Select(x => x.Method)))
        {
            deduplicatorField = new InjectedField(typeof(IMessageDeduplicator), "deduplicator");
            _generatedType.AllInjectedFields.Add(deduplicatorField);

            // GH-5831. Counts how each deduplicated call ended
            deduplicationOutcomesField = new InjectedField(typeof(GrpcDeduplicationOutcomes), "deduplicationOutcomes");
            _generatedType.AllInjectedFields.Add(deduplicationOutcomesField);
        }

        foreach (var rpc in SupportedMethods)
        {
            var generatedMethod = _generatedType.MethodFor(rpc.Method.Name);

            // Register the IVariableSource so any frame that needs CancellationToken gets it
            // from context.CancellationToken rather than hardcoding the property access. The source
            // makes frames composable: they declare a dependency on CancellationToken and the source
            // resolves it from the CallContext argument, regardless of that argument's local name.
            var contextArg = generatedMethod.Arguments
                .FirstOrDefault(a => a.VariableType == typeof(CallContext));

            if (contextArg != null)
                generatedMethod.Sources.Add(new CallContextCancellationTokenSource(contextArg));

            // Tenant detection first. Only unary and client-streaming methods with a CallContext
            // parameter qualify: the CallContext is the sole route to ServerCallContext/request
            // metadata here, and both shapes return Task<TResponse> so the body can await the
            // detection call. A server-streaming method returns IAsyncEnumerable<T> directly so
            // its body cannot await the detection call.
            var detectTenantId = TenantDetection != null && CanDetectTenantId(rpc);

            if (detectTenantId)
            {
                tenantOptionsField ??= addTenantOptionsField(_generatedType);

                // Detection awaits, so the method body must be async even when the forward
                // frame would otherwise return the bus task directly.
                generatedMethod.AsyncMode = AsyncMode.AsyncTask;
                generatedMethod.Frames.Add(new DetectGrpcTenantIdFrame(TenantDetection!, tenantOptionsField,
                    $"{contextArg!.Usage}.{nameof(CallContext.ServerCallContext)}", busField, null));
            }

            // GH-4180. Deduplication runs before any middleware. It is gated exactly like tenant
            // detection above and for the same two reasons: the CallContext is the only route to the
            // request metadata carrying the logical id, and a server-streaming method returns
            // IAsyncEnumerable<T> directly so its body cannot await the claim.
            var deduplication = deduplicatorField == null
                ? null
                : GrpcDeduplication.RequirementFor(this, ServiceContractType, rpc.Method);

            if (deduplication != null)
            {
                if (contextArg == null || rpc.Kind is not (CodeFirstMethodKind.Unary or CodeFirstMethodKind.ClientStreaming))
                {
                    // Refuse rather than skip. Silently generating an unprotected method on a service
                    // that asked for deduplication is the failure this whole feature exists to remove,
                    // not one to introduce here.
                    throw new NotSupportedException(
                        $"Logical message deduplication is not supported on the {rpc.Kind} method '{rpc.Method.Name}' of {ServiceContractType.FullNameInCode()}. It requires a CallContext parameter (the only route to request metadata) and an awaitable return shape. Add a CallContext parameter, or remove [Deduplicated] from this service. See GH-4180");
                }

                generatedMethod.AsyncMode = AsyncMode.AsyncTask;

                // GH-6893: unary and client-streaming methods both return Task<TResponse>
                var responseType = rpc.Method.ReturnType.IsGenericType
                    ? rpc.Method.ReturnType.GetGenericArguments()[0]
                    : null;

                foreach (var frame in GrpcDeduplication.BuildFrames(this, deduplication,
                             $"{contextArg.Usage}.{nameof(CallContext.ServerCallContext)}", deduplicatorField!, deduplicationOutcomesField!,
                             responseType))
                {
                    generatedMethod.Frames.Add(frame);
                }
            }

            // Per-call middleware (including the Validate short-circuit) requires a concrete
            // TRequest in scope when the method begins. A client-streaming method starts with an
            // IAsyncEnumerable<TRequest> rather than a single TRequest, so — matching the
            // proto-first rationale — no middleware is woven for that shape.
            var weaveMiddleware = rpc.Kind != CodeFirstMethodKind.ClientStreaming;

            var afters = Array.Empty<MethodInfo>();
            if (weaveMiddleware)
            {
                // Global middleware befores (from grpc.AddMiddleware<T>()) — cloned per method
                // because Frame instances hold per-method mutable state (Next pointer, variable bindings).
                foreach (var frame in CloneFrames(Middleware))
                    generatedMethod.Frames.Add(frame);

                // Per-method handler-type discovery: find the Wolverine handler class(es) for this
                // RPC's request type and scan them for [WolverineBefore]/[WolverineAfter] hooks.
                // This is the same idiom as HandlerChain — middleware lives on the handler class.
                var rpcRequestType = rpc.Method.GetParameters()[0].ParameterType;
                var handlerTypes = HandlerTypesFor(rpcRequestType).ToArray();

                var befores = beforesOf(handlerTypes);

                afters = handlerTypes
                    .SelectMany(ht => MiddlewarePolicy.FilterMethods<WolverineAfterAttribute>(
                                          this, ht.GetMethods(), MiddlewarePolicy.AfterMethodNames))
                    .OrderBy(m => m.Name, StringComparer.Ordinal)
                    .ToArray();

                foreach (var before in befores)
                {
                    if (!IsBeforeApplicable(before, rpcRequestType)) continue;

                    var call = new MethodCall(before.DeclaringType!, before);

                    // GH-3935: the before/after hooks are the one user-authored parameter list on a
                    // gRPC service, so this is where [Entity], [All], [Queryable] and the rest of the
                    // family belong. The RPC methods themselves stay out on purpose -- proto-defined
                    // signatures leave nowhere to hang an attribute.
                    applyParameterAttributes(call);

                    generatedMethod.Frames.Add(call);

                    var statusVar = call.Creates.FirstOrDefault(v => v.VariableType == typeof(Status?));
                    if (statusVar != null)
                        generatedMethod.Frames.Add(new GrpcValidateShortCircuitFrame(statusVar));
                }
            }

            // AsyncMode must account for both discovered afters and global postprocessors.
            var hasAfters = (afters.Length > 0 || Postprocessors.Count > 0)
                            && rpc.Kind == CodeFirstMethodKind.Unary;
            if (hasAfters)
                generatedMethod.AsyncMode = AsyncMode.AsyncTask;

            // GH-7047. An ask goes through the actor's mailbox and has one answer, so only a unary method can be one
            if (rpc.Kind != CodeFirstMethodKind.Unary && rpc.Method.IsDefined(typeof(AskActorAttribute), inherit: false))
            {
                throw new InvalidOperationException(
                    $"{ServiceContractType.FullNameInCode()}.{rpc.Method.Name} is marked [AskActor], but an actor ask has exactly one request and one answer, so only a unary method (Task<TResponse> Name(TRequest[, CallContext])) can be one");
            }

            switch (rpc.Kind)
            {
                case CodeFirstMethodKind.Unary:
                    generatedMethod.Frames.Add(new ForwardCodeFirstUnaryFrame(rpc.Method, busField)
                    {
                        // When tenant detection made the method async, 'return _bus.InvokeAsync(...)'
                        // would no longer compile — the forward frame must await instead.
                        ForceAwait = detectTenantId || deduplication != null
                    });
                    break;

                case CodeFirstMethodKind.ServerStreaming:
                    generatedMethod.Frames.Add(new ForwardCodeFirstServerStreamFrame(rpc.Method, busField));
                    break;

                case CodeFirstMethodKind.ClientStreaming:
                    generatedMethod.Frames.Add(new ForwardCodeFirstClientStreamFrame(rpc.Method, busField)
                    {
                        // Same forcing rule as unary: tenant detection makes the method async,
                        // so 'return _bus.StreamAsync(...)' must become 'return await ...'.
                        ForceAwait = detectTenantId || deduplication != null
                    });
                    break;
            }

            // Discovered afters (unary only — streaming owns its own lifecycle).
            if (rpc.Kind == CodeFirstMethodKind.Unary)
            {
                foreach (var after in afters)
                {
                    // GH-3935: same as the before-hooks above.
                    var call = new MethodCall(after.DeclaringType!, after);
                    applyParameterAttributes(call);
                    generatedMethod.Frames.Add(call);
                }
            }

            // Global middleware afters (from grpc.AddMiddleware<T>()) — cloned per method.
            if (weaveMiddleware)
            {
                foreach (var frame in CloneFrames(Postprocessors))
                    generatedMethod.Frames.Add(frame);
            }
        }
    }

    private MethodInfo[] beforesOf(IEnumerable<Type> handlerTypes)
    {
        return handlerTypes
            .SelectMany(ht => MiddlewarePolicy.FilterMethods<WolverineBeforeAttribute>(
                this, ht.GetMethods(), MiddlewarePolicy.BeforeMethodNames))
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    ///     The before-hooks of the handler classes behind this service's RPCs, each with whether it runs in front of the
    ///     RPC.
    /// </summary>
    /// <param name="handlerTypes">From <see cref="FindHandlerTypes" /></param>
    internal IEnumerable<(MethodInfo Before, bool Runs)> FindBefores(ILookup<Type, Type> handlerTypes)
    {
        return SupportedMethods
            .Select(x => (RequestType: x.Method.GetParameters()[0].ParameterType,
                TakesHooks: x.Kind != CodeFirstMethodKind.ClientStreaming))
            .Distinct()
            .SelectMany(rpc => beforesOf(handlerTypes[rpc.RequestType])
                .Select(x => (x, rpc.TakesHooks && IsBeforeApplicable(x, rpc.RequestType))));
    }

    internal static bool CanDetectTenantId(CodeFirstRpcMethod rpc)
    {
        return rpc.Kind is CodeFirstMethodKind.Unary or CodeFirstMethodKind.ClientStreaming
               && rpc.Method.GetParameters().Any(x => x.ParameterType == typeof(CallContext));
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
    ///     Adds the <see cref="WolverineGrpcOptions"/> constructor-injected field that the tenant
    ///     detection frame calls <c>TryDetectTenantIdAsync</c> on. Created lazily — only when at
    ///     least one RPC method actually receives a detection frame.
    /// </summary>
    private static InjectedField addTenantOptionsField(GeneratedType generatedType)
    {
        var field = new InjectedField(typeof(WolverineGrpcOptions), "grpcOptions");
        generatedType.AllInjectedFields.Add(field);
        return field;
    }

    /// <summary>
    ///     Reconstructs fresh <see cref="Frame"/> instances from <paramref name="source"/> so that
    ///     the same middleware registration can be woven into each of the N generated RPC methods
    ///     independently. Frame instances carry per-method mutable state (<c>Next</c> pointer, variable
    ///     bindings) and cannot be shared across method bodies — each method needs its own clones.
    ///     Supports <see cref="ConstructorFrame"/> (non-static middleware) and <see cref="MethodCall"/>
    ///     (static or instance method calls), which are the two types <see cref="MiddlewarePolicy"/>
    ///     produces. Unknown frame types are added as-is (best-effort).
    /// </summary>
    internal static IEnumerable<Frame> CloneFrames(IEnumerable<Frame> source)
    {
        foreach (var frame in source)
        {
            yield return frame switch
            {
                ConstructorFrame cf => new ConstructorFrame(cf.BuiltType, cf.Ctor) { Mode = cf.Mode },
                MethodCall mc => new MethodCall(mc.HandlerType, mc.Method),
                _ => frame
            };
        }
    }

    /// <summary>
    ///     Returns <c>true</c> when <paramref name="before"/> can fire in the context of an RPC method
    ///     whose first parameter is <paramref name="rpcRequestType"/>. A before method is applicable when
    ///     all of its non-<see cref="CallContext"/> parameters are assignable from
    ///     <paramref name="rpcRequestType"/>. This prevents a <c>Validate(OrderRequest)</c> from being
    ///     woven into an <c>InvoiceRequest</c> RPC where no <c>OrderRequest</c> variable is in scope.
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
    ///     Derives the generated type name from the service contract interface.
    ///     Strips the leading <c>I</c> from the interface name (if followed by an uppercase letter) and
    ///     appends <c>GrpcHandler</c>: <c>IPingService</c> → <c>PingServiceGrpcHandler</c>.
    /// </summary>
    public static string ResolveTypeName(Type serviceContractType)
    {
        var name = serviceContractType.Name;
        if (name.Length > 1 && name[0] == 'I' && char.IsUpper(name[1]))
        {
            name = name[1..];
        }

        return name + "GrpcHandler";
    }

    /// <summary>
    ///     Discovers and classifies the RPC methods on <paramref name="serviceContractType"/>.
    ///     Methods whose signatures don't match a supported code-first protobuf-net.Grpc shape are skipped.
    ///     Results are sorted by method name so generated source is byte-stable across runs.
    /// </summary>
    public static IEnumerable<CodeFirstRpcMethod> DiscoverMethods(Type serviceContractType)
    {
        var results = new List<CodeFirstRpcMethod>();

        foreach (var method in serviceContractType.GetMethods())
        {
            var kind = ClassifyMethod(method);
            if (kind == null) continue;
            results.Add(new CodeFirstRpcMethod(method, kind.Value));
        }

        results.Sort(static (a, b) => string.CompareOrdinal(a.Method.Name, b.Method.Name));
        return results;
    }

    /// <summary>
    ///     Classifies a single interface method against the supported protobuf-net.Grpc code-first shapes.
    ///     Returns null if the method doesn't match any recognised shape.
    ///     <para>
    ///         Supported shapes (CallContext parameter is optional):
    ///         <list type="bullet">
    ///           <item>Unary: <c>Task&lt;TResponse&gt; Name(TRequest[, CallContext])</c></item>
    ///           <item>Server-streaming: <c>IAsyncEnumerable&lt;TResponse&gt; Name(TRequest[, CallContext])</c></item>
    ///           <item>Client-streaming: <c>Task&lt;TResponse&gt; Name(IAsyncEnumerable&lt;TRequest&gt;[, CallContext])</c></item>
    ///         </list>
    ///         The bidirectional shape
    ///         (<c>IAsyncEnumerable&lt;TResponse&gt; Name(IAsyncEnumerable&lt;TRequest&gt;[, CallContext])</c>)
    ///         is deliberately not generated and is skipped, not misclassified.
    ///     </para>
    /// </summary>
    private static CodeFirstMethodKind? ClassifyMethod(MethodInfo method)
    {
        var parameters = method.GetParameters();
        if (parameters.Length == 0 || parameters.Length > 2) return null;

        // An optional second parameter must be CallContext.
        if (parameters.Length == 2 && parameters[1].ParameterType != typeof(CallContext)) return null;

        if (!method.ReturnType.IsGenericType) return null;

        var returnOpen = method.ReturnType.GetGenericTypeDefinition();

        var requestType = parameters[0].ParameterType;

        // A streamed request (IAsyncEnumerable<TRequest>) is client-streaming only when the
        // return is Task<TResponse>. An IAsyncEnumerable<TResponse> return alongside a streamed
        // request is the bidirectional shape, which is not generated — skip it cleanly.
        if (requestType.IsGenericType && requestType.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>))
        {
            return returnOpen == typeof(Task<>) ? CodeFirstMethodKind.ClientStreaming : null;
        }

        // Otherwise the first parameter must be a concrete message type (the request DTO).
        if (!requestType.IsClass || requestType.IsAbstract) return null;

        // Unary: Task<TResponse>
        if (returnOpen == typeof(Task<>)) return CodeFirstMethodKind.Unary;

        // Server-streaming: IAsyncEnumerable<TResponse>
        if (returnOpen == typeof(IAsyncEnumerable<>)) return CodeFirstMethodKind.ServerStreaming;

        return null;
    }

    /// <summary>
    ///     Guards against a concrete class marked <see cref="WolverineGrpcServiceAttribute"/> implementing a
    ///     contract Wolverine generates an implementation for (attributed, or registered with
    ///     <see cref="WolverineGrpcOptions.IncludeCodeFirstContract{T}"/>). Both would claim the same contract.
    /// </summary>
    public static void AssertNoConcreteImplementationConflicts(Type serviceContractType,
        IEnumerable<Assembly> assemblies)
    {
        var offenders = assemblies
            .SelectMany(a => a.GetExportedTypes())
            .Where(t => t.IsClass && !t.IsAbstract
                        && serviceContractType.IsAssignableFrom(t)
                        && t.IsDefined(typeof(WolverineGrpcServiceAttribute), inherit: false))
            .ToList();

        if (offenders.Count == 0) return;

        var details = offenders.Select(t => $"  - {t.FullNameInCode()}").Aggregate((a, b) => a + "\n" + b);

        throw new InvalidOperationException(
            $"Wolverine generates the implementation of code-first gRPC service contract {serviceContractType.FullNameInCode()}, "
            + "but one or more concrete implementations of this interface are also marked [WolverineGrpcService]. "
            + "Remove [WolverineGrpcService] from the concrete class(es) and let Wolverine generate the implementation, "
            + "or remove [WolverineGrpcService] from the interface, or remove its IncludeCodeFirstContract() registration, "
            + "to keep the hand-written class."
            + "\nConflicting type(s):\n" + details);
    }
}

/// <summary>
///     Classifies a code-first gRPC method based on its protobuf-net.Grpc C# signature.
/// </summary>
public enum CodeFirstMethodKind
{
    /// <summary>
    ///     Unary: <c>Task&lt;TResponse&gt; Name(TRequest[, CallContext])</c>.
    ///     Forwarded via <see cref="IMessageBus.InvokeAsync{T}"/>.
    /// </summary>
    Unary,

    /// <summary>
    ///     Server-streaming: <c>IAsyncEnumerable&lt;TResponse&gt; Name(TRequest[, CallContext])</c>.
    ///     Forwarded via <see cref="IMessageBus.StreamAsync{TResponse}"/>.
    /// </summary>
    ServerStreaming,

    /// <summary>
    ///     Client-streaming: <c>Task&lt;TResponse&gt; Name(IAsyncEnumerable&lt;TRequest&gt;[, CallContext])</c>.
    ///     The inbound stream is forwarded as-is to
    ///     <see cref="IMessageBus.StreamAsync{TRequest, TResponse}"/> for a single response —
    ///     protobuf-net.Grpc already hands the method an <see cref="IAsyncEnumerable{T}"/>, so no
    ///     stream-reader adapter is needed on this path.
    /// </summary>
    ClientStreaming
}

/// <summary>
///     A single code-first RPC method paired with its Wolverine-recognised <see cref="CodeFirstMethodKind"/>.
/// </summary>
/// <param name="Method">Reflection handle to the interface method.</param>
/// <param name="Kind">The RPC shape Wolverine classified this method as.</param>
public readonly record struct CodeFirstRpcMethod(MethodInfo Method, CodeFirstMethodKind Kind);

/// <summary>
///     JasperFx <see cref="IVariableSource"/> that resolves <see cref="CancellationToken"/> from the
///     <see cref="CallContext.CancellationToken"/> property on the code-first method's <c>context</c>
///     argument. Registered per-method in <see cref="CodeFirstGrpcServiceChain.AssembleTypes"/>:
///
///     <code>generatedMethod.Sources.Add(new CallContextCancellationTokenSource(contextArg));</code>
///
///     Any frame that declares a dependency on <see cref="CancellationToken"/> (via
///     <see cref="Frame.FindVariables"/>) will receive a <see cref="MemberAccessVariable"/> whose
///     <see cref="Variable.Usage"/> resolves to <c>context.CancellationToken</c> — regardless of what
///     the local parameter is named. This makes frames composable: they express a need for a
///     <see cref="CancellationToken"/> without knowing whether they are running in a code-first or
///     proto-first context.
/// </summary>
internal sealed class CallContextCancellationTokenSource : IVariableSource
{
    private readonly Variable _callContextArg;

    public CallContextCancellationTokenSource(Variable callContextArg)
    {
        _callContextArg = callContextArg;
    }

    public bool Matches(Type type) => type == typeof(CancellationToken);

    public Variable Create(Type type)
        => new MemberAccessVariable(_callContextArg,
            typeof(CallContext).GetProperty(nameof(CallContext.CancellationToken))!);
}

/// <summary>
///     Emits <c>return _bus.InvokeAsync&lt;TResponse&gt;(request, context.CancellationToken);</c>
///     for a code-first unary interface method. The <see cref="CancellationToken"/> is sourced via
///     <see cref="CallContextCancellationTokenSource"/> registered on the method — this frame never
///     hardcodes the property access itself.
/// </summary>
internal sealed class ForwardCodeFirstUnaryFrame : SyncFrame
{
    private readonly MethodInfo _rpc;
    private readonly InjectedField _busField;
    private Variable? _cancellationToken;
    private Variable? _request;

    public ForwardCodeFirstUnaryFrame(MethodInfo rpc, InjectedField busField)
    {
        _rpc = rpc;
        _busField = busField;
    }

    /// <summary>
    ///     Set when an earlier frame (tenant detection) forced the generated method into
    ///     <see cref="AsyncMode.AsyncTask"/> — the frame must then await the bus call rather than
    ///     returning the task directly, even when it is the last frame in the method.
    /// </summary>
    public bool ForceAwait { get; init; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _cancellationToken = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellationToken;

        // GH-6887. The request argument, so F# names it in the member signature rather than discarding it
        _request = CodeFirstFSharp.FindRequest(chain, _rpc);
        if (_request != null) yield return _request;

        if (CodeFirstFSharp.FindCallContext(chain) is { } callContext) yield return callContext;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        var parameters = _rpc.GetParameters();
        var requestName = parameters[0].Name ?? "arg0";
        var responseType = _rpc.ReturnType.GetGenericArguments()[0];

        var busInvoke = _rpc.GetCustomAttribute<AskActorAttribute>() is { } ask
            // GH-7047. Asked of the request's actor through its mailbox, not invoked inline
            ? $"{typeof(ActorAsks).FullNameInCode()}.{nameof(ActorAsks.AskAsync)}<{responseType.FullNameInCode()}>({_busField.Usage}, {requestName}, {timeoutUsage(ask)}, {_cancellationToken!.Usage})"
            : $"{_busField.Usage}.{nameof(IMessageBus.InvokeAsync)}<{responseType.FullNameInCode()}>({requestName}, {_cancellationToken!.Usage})";

        if (Next == null && !ForceAwait)
        {
            writer.Write($"return {busInvoke};");
        }
        else
        {
            // After-frames are present (or an earlier async frame forced AsyncMode) —
            // await so the method body stays valid and after-frames can run before the return.
            writer.Write($"var result = await {busInvoke};");
            Next?.GenerateCode(method, writer);
            writer.Write("return result;");
        }
    }

    /// <summary>
    ///     GH-6887. The F# form of <see cref="GenerateCode" />: the bus call is the member's value, or inside
    ///     <c>task { }</c> it is bound with <c>let!</c> and returned after the frames that follow it
    /// </summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        var responseType = _rpc.ReturnType.GetGenericArguments()[0];
        var busInvoke = _rpc.GetCustomAttribute<AskActorAttribute>() is { } ask
            ? $"{typeof(ActorAsks).FullNameInCode()}.{nameof(ActorAsks.AskAsync)}<{responseType.FSharpName()}>({_busField.FSharpUsage}, {CodeFirstFSharp.RequestUsage(_request, _rpc)}, {fsharpTimeoutUsage(ask)}, {_cancellationToken!.FSharpUsage})"
            : $"{_busField.FSharpUsage}.{nameof(IMessageBus.InvokeAsync)}<{responseType.FSharpName()}>({CodeFirstFSharp.RequestUsage(_request, _rpc)}, {_cancellationToken!.FSharpUsage})";

        CodeFirstFSharp.WriteForward(method, writer, busInvoke, Next);
    }

    private static string timeoutUsage(AskActorAttribute ask) => ask.TimeoutMilliseconds > 0
        ? $"global::System.TimeSpan.FromMilliseconds({ask.TimeoutMilliseconds})"
        : "null";

    private static string fsharpTimeoutUsage(AskActorAttribute ask) => ask.TimeoutMilliseconds > 0
        ? $"System.Nullable(System.TimeSpan.FromMilliseconds({ask.TimeoutMilliseconds}.0))"
        : "System.Nullable<System.TimeSpan>()";
}

/// <summary>
///     Emits <c>return _bus.StreamAsync&lt;TResponse&gt;(request, context.CancellationToken);</c>
///     for a code-first server-streaming interface method. Because <see cref="IMessageBus.StreamAsync{T}"/>
///     returns <see cref="IAsyncEnumerable{T}"/> synchronously, no <c>async</c> modifier is needed and
///     this is a <see cref="SyncFrame"/>. The <see cref="CancellationToken"/> is resolved via
///     <see cref="CallContextCancellationTokenSource"/> — same composable pattern as the unary frame.
/// </summary>
internal sealed class ForwardCodeFirstServerStreamFrame : SyncFrame
{
    private readonly MethodInfo _rpc;
    private readonly InjectedField _busField;
    private Variable? _cancellationToken;
    private Variable? _request;

    public ForwardCodeFirstServerStreamFrame(MethodInfo rpc, InjectedField busField)
    {
        _rpc = rpc;
        _busField = busField;
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _cancellationToken = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellationToken;

        // GH-6887. The request argument, so F# names it in the member signature rather than discarding it
        _request = CodeFirstFSharp.FindRequest(chain, _rpc);
        if (_request != null) yield return _request;

        if (CodeFirstFSharp.FindCallContext(chain) is { } callContext) yield return callContext;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        var parameters = _rpc.GetParameters();
        var requestName = parameters[0].Name ?? "arg0";
        var responseType = _rpc.ReturnType.GetGenericArguments()[0];

        writer.Write(
            $"return {_busField.Usage}.{nameof(IMessageBus.StreamAsync)}<{responseType.FullNameInCode()}>({requestName}, {_cancellationToken!.Usage});");
        Next?.GenerateCode(method, writer);
    }

    /// <summary>
    ///     GH-6887. The F# form of <see cref="GenerateCode" />. <see cref="IMessageBus.StreamAsync{T}(object, CancellationToken)" />
    ///     answers synchronously, so its stream is the member's value
    /// </summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        var responseType = _rpc.ReturnType.GetGenericArguments()[0];
        writer.Write(
            $"{_busField.FSharpUsage}.{nameof(IMessageBus.StreamAsync)}<{responseType.FSharpName()}>({CodeFirstFSharp.RequestUsage(_request, _rpc)}, {_cancellationToken!.FSharpUsage})");
        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
///     Emits <c>return _bus.StreamAsync&lt;TRequest, TResponse&gt;(requests, context.CancellationToken);</c>
///     for a code-first client-streaming interface method. Unlike the proto-first equivalent
///     (<c>ForwardClientStreamToMessageBusFrame</c>), no stream-reader adapter is involved:
///     protobuf-net.Grpc hands the method the inbound stream as <see cref="IAsyncEnumerable{T}"/>
///     directly, which is exactly what
///     <see cref="IMessageBus.StreamAsync{TRequest, TResponse}(IAsyncEnumerable{TRequest}, CancellationToken, TimeSpan?)"/>
///     consumes. The <see cref="CancellationToken"/> is resolved via
///     <see cref="CallContextCancellationTokenSource"/> — same composable pattern as the other
///     code-first frames.
/// </summary>
internal sealed class ForwardCodeFirstClientStreamFrame : SyncFrame
{
    private readonly MethodInfo _rpc;
    private readonly InjectedField _busField;
    private Variable? _cancellationToken;
    private Variable? _request;

    public ForwardCodeFirstClientStreamFrame(MethodInfo rpc, InjectedField busField)
    {
        _rpc = rpc;
        _busField = busField;
    }

    /// <summary>
    ///     Set when an earlier frame (tenant detection) forced the generated method into
    ///     <see cref="AsyncMode.AsyncTask"/> — the frame must then await the bus call rather than
    ///     returning the task directly, even when it is the last frame in the method.
    /// </summary>
    public bool ForceAwait { get; init; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _cancellationToken = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellationToken;

        // GH-6887. The inbound stream argument, so F# names it in the member signature rather than discarding it
        _request = CodeFirstFSharp.FindRequest(chain, _rpc);
        if (_request != null) yield return _request;

        if (CodeFirstFSharp.FindCallContext(chain) is { } callContext) yield return callContext;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        var parameters = _rpc.GetParameters();
        var requestName = parameters[0].Name ?? "arg0";

        // IAsyncEnumerable<TRequest> → TRequest; Task<TResponse> → TResponse
        var requestType = parameters[0].ParameterType.GetGenericArguments()[0];
        var responseType = _rpc.ReturnType.GetGenericArguments()[0];

        var busInvoke =
            $"{_busField.Usage}.{nameof(IMessageBus.StreamAsync)}<{requestType.FullNameInCode()}, {responseType.FullNameInCode()}>({requestName}, {_cancellationToken!.Usage})";

        if (Next == null && !ForceAwait)
        {
            writer.Write($"return {busInvoke};");
        }
        else
        {
            // An earlier async frame (tenant detection) forced AsyncMode — await so the
            // method body stays valid.
            writer.Write($"var result = await {busInvoke};");
            Next?.GenerateCode(method, writer);
            writer.Write("return result;");
        }
    }
    /// <summary>GH-6887. The F# form of <see cref="GenerateCode" /></summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        var requestType = _rpc.GetParameters()[0].ParameterType.GetGenericArguments()[0];
        var responseType = _rpc.ReturnType.GetGenericArguments()[0];

        var busInvoke =
            $"{_busField.FSharpUsage}.{nameof(IMessageBus.StreamAsync)}<{requestType.FSharpName()}, {responseType.FSharpName()}>({CodeFirstFSharp.RequestUsage(_request, _rpc)}, {_cancellationToken!.FSharpUsage})";

        CodeFirstFSharp.WriteForward(method, writer, busInvoke, Next);
    }
}

/// <summary>
///     GH-6887. What the F# forms of the code-first forwarding frames share
/// </summary>
internal static class CodeFirstFSharp
{
    /// <summary>
    ///     The RPC method's first argument: the request, or the inbound stream of a client-streaming method
    /// </summary>
    public static Variable? FindRequest(IMethodVariables chain, MethodInfo rpc)
    {
        var parameter = rpc.GetParameters()[0];
        return parameter.Name != null &&
               chain.TryFindVariableByName(parameter.ParameterType, parameter.Name, out var request)
            ? request
            : null;
    }

    /// <summary>
    ///     The <see cref="CallContext" /> argument the cancellation token is read from. A frame that reads the token
    ///     uses it too, so F# names it in the member signature rather than discarding it
    /// </summary>
    public static Variable? FindCallContext(IMethodVariables chain)
        => chain.TryFindVariable(typeof(CallContext), VariableSource.Existing);

    public static string RequestUsage(Variable? request, MethodInfo rpc)
        => request?.FSharpUsage ?? rpc.GetParameters()[0].Name ?? "arg0";

    /// <summary>
    ///     A bus call returning a task: the member's value when nothing follows it outside <c>task { }</c>,
    ///     otherwise awaited with <c>let!</c>, the frames that follow written, and the result returned
    /// </summary>
    public static void WriteForward(GeneratedMethod method, ISourceWriter writer, string busInvoke, Frame? next)
    {
        if (method.AsyncMode != AsyncMode.AsyncTask)
        {
            writer.Write(busInvoke);
            next?.GenerateFSharpCode(method, writer);
            return;
        }

        // GH-6893: inside a deduplication try, keep the response for the release frame to return after it
        if (GrpcReleaseDeduplicationIdOnFailureFrame.KeepsTheResponse(method))
        {
            var name = GrpcReleaseDeduplicationIdOnFailureFrame.FSharpResultName;
            writer.Write($"let! {name}_Value = {busInvoke}");
            writer.Write($"{name} <- {name}_Value");
            next?.GenerateFSharpCode(method, writer);
            return;
        }

        writer.Write($"let! result = {busInvoke}");
        next?.GenerateFSharpCode(method, writer);
        writer.Write("return result");
    }
}
