using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.ExceptionServices;
using ImTools;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Actors;

/// <summary>
///     GH-6957. One copy of an actor in memory, and whether its <c>OnActivated</c> method has run on it. Never saved: a
///     copy that comes out of storage has not been activated
/// </summary>
internal interface IActorCopy
{
    // GH-7093. Methods, not a property: RavenDB saves the non-public properties of a document too, so as one this went
    // into storage with the actor, and OnActivated never ran for a copy loaded from there
    bool IsActivated();

    void MarkActivated(bool activated);
}

/// <summary>
///     GH-6957. The base class of the code Wolverine generates for an actor type that declares <c>OnActivated</c> or
///     <c>OnPassivating</c>: it calls those methods with their services. Not meant for application code.
/// </summary>
public abstract class ActorLifecycleHandler
{
    /// <summary>Calls the actor's <c>OnActivated</c> method</summary>
    public virtual Task ActivatedAsync(Saga actor, MessageContext context, CancellationToken cancellation) =>
        Task.CompletedTask;

    /// <summary>Calls the actor's <c>OnPassivating</c> method</summary>
    public virtual Task PassivatingAsync(Saga actor, MessageContext context, CancellationToken cancellation) =>
        Task.CompletedTask;
}

/// <summary>
///     GH-6957. The lifecycle methods an actor type declares, found by name like <c>Start</c> and <c>Handle</c>:
///     <c>OnActivated</c> / <c>OnActivatedAsync</c> and <c>OnPassivating</c> / <c>OnPassivatingAsync</c>
/// </summary>
internal sealed class ActorLifecycleMethods
{
    public const string OnActivated = "OnActivated";
    public const string OnPassivating = "OnPassivating";

    private ActorLifecycleMethods(MethodInfo? activated, MethodInfo? passivating)
    {
        Activated = activated;
        Passivating = passivating;
    }

    public MethodInfo? Activated { get; }
    public MethodInfo? Passivating { get; }

    public bool Any => Activated != null || Passivating != null;

    /// <summary>
    ///     The lifecycle methods of an actor type. Throws <see cref="InvalidActorException" /> for a method that cannot be
    ///     one: more than one of a kind, a static or generic method, one that returns something, or one that takes
    ///     something to send messages with
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Actor types come from handler discovery, which roots them.")]
    public static ActorLifecycleMethods Find(Type actorType)
    {
        var methods = actorType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);

        return new ActorLifecycleMethods(
            find(actorType, methods, OnActivated,
                "it prepares what the actor keeps in memory and nothing else, because a load has no side effects and is repeated after every eviction and handover"),
            find(actorType, methods, OnPassivating,
                "it runs outside any message and is best effort, so nothing it sent would be delivered reliably"));
    }

    private static MethodInfo? find(Type actorType, MethodInfo[] methods, string name, string why)
    {
        var found = methods.Where(x => x.Name == name || x.Name == name + "Async").ToArray();
        if (found.Length == 0) return null;

        var actor = actorType.FullNameInCode();
        if (found.Length > 1)
        {
            throw new InvalidActorException(
                $"Actor type {actor} declares {found.Length} {name} methods ({found.Select(describe).Join(", ")}). An actor type has one: {name}() or {name}Async()");
        }

        var method = found[0];
        var signature = $"{actor}.{method.Name}()";

        if (method.IsStatic)
        {
            throw new InvalidActorException(
                $"{signature} is static. {name} is called on the copy of the actor in memory, so it is an instance method");
        }

        if (method.IsGenericMethodDefinition)
        {
            throw new InvalidActorException($"{signature} is generic, which Wolverine cannot call");
        }

        if (method.ReturnType != typeof(void) && method.ReturnType != typeof(Task) && method.ReturnType != typeof(ValueTask))
        {
            throw new InvalidActorException(
                $"{signature} returns {method.ReturnType.FullNameInCode()}. {name} cannot send or cascade messages: {why}. Return void, Task or ValueTask, and send messages from a handler");
        }

        foreach (var parameter in method.GetParameters())
        {
            var type = parameter.ParameterType;
            if (parameter.IsOut || type.IsByRef)
            {
                throw new InvalidActorException(
                    $"{signature} takes '{parameter.Name}' by reference, which Wolverine cannot supply");
            }

            if (typeof(ICommandBus).IsAssignableFrom(type) || type == typeof(Envelope))
            {
                throw new InvalidActorException(
                    $"{signature} takes {type.FullNameInCode()}. {name} cannot send messages: {why}. Take the services it needs, and send messages from a handler");
            }

            if (type == typeof(ActorStep))
            {
                throw new InvalidActorException(
                    $"{signature} takes an {nameof(ActorStep)}, which belongs to the handler of a message. {name} is not a long-running step");
            }
        }

        return method;
    }

    private static string describe(MethodInfo method) =>
        $"{method.Name}({method.GetParameters().Select(x => x.ParameterType.ShortNameInCode()).Join(", ")})";
}

/// <summary>
///     GH-6957. The lifecycle methods of one actor type, and the generated code that calls them. The code is generated
///     and compiled the first time a copy of the actor is activated or passivated, as a handler's is on its first
///     message, or loaded from the pre-generated code
/// </summary>
internal sealed class ActorLifecycle
{
    private readonly object _locker = new();
    private volatile ActorLifecycleHandler? _handler;
    private ExceptionDispatchInfo? _failure;

    public ActorLifecycle(Type actorType, ActorLifecycleMethods methods)
    {
        ActorType = actorType;
        Methods = methods;
        File = new ActorLifecycleFile(actorType, methods);
    }

    public Type ActorType { get; }
    public ActorLifecycleMethods Methods { get; }
    public ActorLifecycleFile File { get; }

    public bool HasOnActivated => Methods.Activated != null;
    public bool HasOnPassivating => Methods.Passivating != null;

    /// <summary>
    ///     Call the actor's <c>OnActivated</c> method. It gets a context of its own, never the message's, so nothing it
    ///     does joins the transaction of the message that follows
    /// </summary>
    public Task ActivatedAsync(WolverineRuntime runtime, Saga actor, string? tenantId, CancellationToken cancellation) =>
        handlerFor(runtime).ActivatedAsync(actor, contextFor(runtime, tenantId), cancellation);

    /// <summary>Call the actor's <c>OnPassivating</c> method</summary>
    public Task PassivatingAsync(WolverineRuntime runtime, Saga actor, string? tenantId, CancellationToken cancellation) =>
        handlerFor(runtime).PassivatingAsync(actor, contextFor(runtime, tenantId), cancellation);

    private static MessageContext contextFor(WolverineRuntime runtime, string? tenantId)
    {
        var context = new MessageContext(runtime);
        if (tenantId != null) context.TenantId = tenantId;
        return context;
    }

    private ActorLifecycleHandler handlerFor(WolverineRuntime runtime)
    {
        if (_handler is { } handler) return handler;

        lock (_locker)
        {
            if (_handler != null) return _handler;

            // Under TypeLoadMode.Static the handler graph attached the pre-generated type as the application started,
            // with the generated handlers, and a missing one stopped the application there
            if (File.Handler is { } attached) return _handler = attached;

            // A failed compilation is not tried again for every message
            _failure?.Throw();

            try
            {
                // The file is one of the handler graph's, in the namespace of the generated handlers
                var handlers = runtime.Options.HandlerGraph;
                var container = handlers.Container ?? runtime.Services.GetRequiredService<IServiceContainer>();
                File.InitializeSynchronously(runtime.Options.CodeGeneration, handlers, container.Services);

                return _handler = File.Handler ?? throw new InvalidOperationException(
                    $"The lifecycle code of actor type {ActorType.FullNameInCode()} was not built");
            }
            catch (Exception e)
            {
                _failure = ExceptionDispatchInfo.Capture(e);
                throw;
            }
        }
    }
}

/// <summary>
///     GH-6957. The generated code file of one actor type's lifecycle methods: a subclass of
///     <see cref="ActorLifecycleHandler" /> that calls each method with its services, as a generated message handler
///     calls <c>Handle</c>
/// </summary>
internal sealed class ActorLifecycleFile : ICodeFile
{
    private readonly Type _actorType;
    private readonly ActorLifecycleMethods _methods;

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    private Type? _generatedType;

    public ActorLifecycleFile(Type actorType, ActorLifecycleMethods methods)
    {
        _actorType = actorType;
        _methods = methods;
        TypeName = HandlerChain.GeneratedTypeNameFor(actorType, "Lifecycle");
    }

    public string TypeName { get; }

    public ActorLifecycleHandler? Handler { get; private set; }

    string ICodeFile.FileName => TypeName;

    void ICodeFile.AssembleTypes(GeneratedAssembly assembly)
    {
        var type = assembly.AddType(TypeName, typeof(ActorLifecycleHandler));
        assembly.ReferenceAssembly(_actorType.Assembly);

        if (_methods.Activated != null)
        {
            build(type.MethodFor(nameof(ActorLifecycleHandler.ActivatedAsync)), _methods.Activated,
                "This copy of the actor has just come into memory");
        }

        if (_methods.Passivating != null)
        {
            build(type.MethodFor(nameof(ActorLifecycleHandler.PassivatingAsync)), _methods.Passivating,
                "This copy of the actor is about to leave memory");
        }
    }

    private void build(GeneratedMethod method, MethodInfo lifecycleMethod, string comment)
    {
        // An ILogger is the actor type's own
        method.Sources.Add(new LoggerVariableSource(_actorType));

        var cast = new ActorCopyFrame(_actorType);
        var call = new MethodCall(_actorType, lifecycleMethod)
        {
            Target = cast.Actor,
            CommentText = comment
        };

        method.Frames.Add(cast);
        method.Frames.Add(call);

        if (call.IsAsync) method.AsyncMode = AsyncMode.AsyncTask;
    }

    Task<bool> ICodeFile.AttachTypes(GenerationRules rules, Assembly assembly, IServiceProvider? services,
        string containingNamespace)
    {
        return Task.FromResult(
            this.As<ICodeFile>().AttachTypesSynchronously(rules, assembly, services, containingNamespace));
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "A name lookup over the generated assembly for the type this file generated, as HandlerChain does for a generated handler.")]
    [UnconditionalSuppressMessage("Trimming", "IL2074",
        Justification = "The generated type carries the public constructor codegen emitted for it.")]
    [UnconditionalSuppressMessage("Trimming", "IL2077",
        Justification = "The generated type carries the public constructor codegen emitted for it.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "QuickBuild closes IFinder<T> for [FromKeyedServices] parameters only; AOT consumers run the pre-generated type.")]
    bool ICodeFile.AttachTypesSynchronously(GenerationRules rules, Assembly assembly, IServiceProvider? services,
        string containingNamespace)
    {
        _generatedType = assembly.GetType($"{containingNamespace}.{TypeName}")
                         ?? assembly.ExportedTypes.FirstOrDefault(x => x.Name == TypeName);

        if (_generatedType == null) return false;

        var container = services!.GetRequiredService<IServiceContainer>();
        Handler = (ActorLifecycleHandler)container.QuickBuild(_generatedType);
        return true;
    }

    public override string ToString() => $"Lifecycle methods of actor type {_actorType.FullNameInCode()}";
}

/// <summary>
///     GH-6957. The first line of a generated lifecycle method: the actor in its own type
/// </summary>
internal sealed class ActorCopyFrame : SyncFrame
{
    private Variable? _actor;

    public ActorCopyFrame(Type actorType)
    {
        Actor = new Variable(actorType, this);
    }

    public Variable Actor { get; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _actor = chain.FindVariable(typeof(Saga));
        yield return _actor;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write($"var {Actor.Usage} = ({Actor.VariableType.FullNameInCode()}){_actor!.Usage};");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine($"let {Actor.FSharpUsage} = {_actor!.FSharpUsage} :?> {Actor.VariableType.FSharpName()}");
        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
///     GH-6957. The lifecycle of every actor type that declares lifecycle methods. Their generated code is handed to the
///     handler graph as files of its own (<see cref="CodeFiles" />), so <c>codegen write</c> and <c>codegen preview</c>
///     see it and <see cref="TypeLoadMode.Static" /> finds it pre-generated, beside the application's message handlers
/// </summary>
internal sealed class ActorLifecycles
{
    private readonly WolverineOptions _options;
    private readonly object _locker = new();
    private ImHashMap<Type, ActorLifecycle?> _lifecycles = ImHashMap<Type, ActorLifecycle?>.Empty;

    public ActorLifecycles(WolverineOptions options)
    {
        _options = options;
    }

    /// <summary>
    ///     The lifecycle of an actor type, or null when it declares no lifecycle method. Throws
    ///     <see cref="InvalidActorException" /> for a lifecycle method Wolverine cannot use
    /// </summary>
    public ActorLifecycle? For(Type actorType)
    {
        if (_lifecycles.TryFind(actorType, out var lifecycle)) return lifecycle;

        lock (_locker)
        {
            if (_lifecycles.TryFind(actorType, out lifecycle)) return lifecycle;

            var methods = ActorLifecycleMethods.Find(actorType);
            lifecycle = methods.Any ? new ActorLifecycle(actorType, methods) : null;
            _lifecycles = _lifecycles.AddOrUpdate(actorType, lifecycle);
            return lifecycle;
        }
    }

    /// <summary>
    ///     One file for each actor type of the application that declares a lifecycle method, in a stable order: the
    ///     generated code is compared byte for byte
    /// </summary>
    public IReadOnlyList<ICodeFile> CodeFiles()
    {
        return _options.HandlerGraph.Chains.OfType<SagaChain>()
            .Where(x => x.IsActor)
            .Select(x => x.SagaType)
            .Distinct()
            .OrderBy(x => x.FullName, StringComparer.Ordinal)
            .Select(For)
            .Where(x => x != null)
            .Select(x => (ICodeFile)x!.File)
            .ToList();
    }
}

/// <summary>
///     GH-6957. In an actor's generated handler, right after the actor is resolved and before its handler method: run
///     its <c>OnActivated</c> method if this copy has only just come into memory
/// </summary>
internal sealed class ActivateActorFrame : AsyncFrame
{
    private readonly Variable _actor;
    private Variable? _context;
    private Variable? _cancellation;

    public ActivateActorFrame(Variable actor)
    {
        _actor = actor;
        uses.Add(actor);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _context = chain.FindVariable(typeof(MessageContext));
        yield return _context;

        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Run the actor's OnActivated method if this copy has only just come into memory");
        writer.Write(
            $"await {typeof(ActorExecution).FullNameInCode()}.{nameof(ActorExecution.ActivateAsync)}({_context!.Usage}, {_actor.Usage}, {_cancellation!.Usage}).ConfigureAwait(false);");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("// Run the actor's OnActivated method if this copy has only just come into memory");
        writer.WriteLine(
            $"do! {typeof(ActorExecution).FSharpName()}.{nameof(ActorExecution.ActivateAsync)}({_context!.FSharpUsage}, {_actor.FSharpUsage}, {_cancellation!.FSharpUsage}).AsTask()");
        Next?.GenerateFSharpCode(method, writer);
    }
}
