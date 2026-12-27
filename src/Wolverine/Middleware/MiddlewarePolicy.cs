using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Middleware;

public class MiddlewarePolicy : IChainPolicy
{
    /// <summary>
    ///     The method names found as "before" middleware, on a middleware type or on the handler or endpoint type itself.
    ///     <c>Authorize</c> / <c>AuthorizeAsync</c> (GH-6582) are only more names for the same convention, picked to say
    ///     what the method is for: discovery, arguments, return values, ordering and codegen are exactly those of
    ///     <c>Before</c> and <c>Validate</c>. A method that is itself an HTTP endpoint is never one of them, whatever its
    ///     name (GH-6773).
    /// </summary>
    public static readonly string[] BeforeMethodNames =
        ["Before", "BeforeAsync", "Load", "LoadAsync", "Validate", "ValidateAsync", "Authorize", "AuthorizeAsync"];
    public static readonly string[] AfterMethodNames = ["After", "AfterAsync", "PostProcess", "PostProcessAsync"];
    /// <summary>
    ///     GH-3975. Runs AFTER the transactional commit, unlike <see cref="AfterMethodNames" />, which is
    ///     inserted at the front of the postprocessors and therefore runs BEFORE it.
    /// </summary>
    public static readonly string[] AfterCommitMethodNames = ["AfterCommit", "AfterCommitAsync"];
    public static readonly string[] FinallyMethodNames = ["Finally", "FinallyAsync"];
    public static readonly string[] OnExceptionMethodNames = ["OnException", "OnExceptionAsync"];

    /// <summary>
    ///     GH-6551. Runs when the chain's transactional commit throws. See <see cref="CommitFailureFrame" />.
    /// </summary>
    public static readonly string[] OnCommitFailedMethodNames = ["OnCommitFailed", "OnCommitFailedAsync"];

    /// <summary>
    /// A public static bool method with this name and a single exception parameter, declared next to an
    /// OnException method taking that same exception type, becomes a <c>when (...)</c> filter on the
    /// generated catch clause.
    /// </summary>
    public const string OnExceptionFilterMethodName = "OnExceptionFilter";

    /// <summary>
    ///     GH-6013. The members <see cref="Application" /> reads off a middleware type by reflection: its public
    ///     constructor (for a non-static middleware class) and its public methods, which is where the
    ///     Before/After/Finally/OnException methods are found by name. Every <c>Type</c> that reaches
    ///     <see cref="AddType" /> is annotated with these, so that under Native AOT the trimmer keeps them, and
    ///     so that the trim analyzer refuses, at build time, any new registration path that forgets to. Without the
    ///     annotation ILC keeps only what the pre-generated code calls, <c>GetMethods()</c> comes back empty, and a
    ///     perfectly good middleware type is refused at startup as having no middleware methods -- which is what
    ///     GH-5985 did to every native Wolverine.Http application.
    /// </summary>
    public const DynamicallyAccessedMemberTypes MiddlewareMembers =
        DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicMethods;

    private readonly List<Application> _applications = [];

    public void Apply(IReadOnlyList<IChain> chains, GenerationRules rules, IServiceContainer container)
    {
        var applications = _applications;

        foreach (var chain in chains)
        {
            ApplyToChain(applications, rules, chain);
        }
    }

    public static void AssertMethodDoesNotHaveDuplicateReturnValues(MethodCall call)
    {
        if (call.Method.ReturnType.IsValueType)
        {
            var duplicates = call.Method.ReturnType.GetGenericArguments().GroupBy(x => x).ToArray();
            if (duplicates.Any(x => x.Count() > 1))
            {
                throw new InvalidWolverineMiddlewareException(
                    $"Wolverine middleware cannot support multiple 'creates' variables of the same type. Method {call}, arguments {duplicates.Select(x => x.Key.Name).Join(", ")}");
            }
        }
    }

    internal static void ApplyToChain(List<Application> applications, GenerationRules rules, IChain chain)
    {
        var befores = applications.SelectMany(x => x.BuildBeforeCalls(chain, rules)).ToArray();

        if (chain.InputType() != null &&
            befores.SelectMany(x => x.Creates).Any(x => x.VariableType == chain.InputType()))
        {
            throw new InvalidWolverineMiddlewareException(
                $"It's not currently legal in Wolverine to return the message type for a handler or the request type for an HTTP chain from middleware. Chain: {chain}. If you receive this on the compilation for an HTTP endpoint, you may want to use [NotBody] on the HTTP endpoint parameter so Wolverine will not use that parameter as the request body model");
        }

        var position = 0;

        // GH-7032. Counts across all the middleware of the chain, so that two of them can each return messages. That
        // includes middleware that the chain already has: [Middleware] attributes and policies are applied one by one
        var taken = chain.Middleware.SelectMany(x => x.Creates).Select(x => x.Usage).ToHashSet();
        var start = 200;

        string uniqueName(Variable outgoing)
        {
            do
            {
                start++;
            } while (taken.Contains(outgoing.Usage + start));

            return outgoing.Usage + start;
        }

        foreach (var before in befores)
        {
            chain.Middleware.Insert(position, before);
            if (before is MethodCall frame)
            {
                AssertMethodDoesNotHaveDuplicateReturnValues(frame);

                // TODO -- might generalize this a bit. Have a more generic mode of understanding return values
                // like the HTTP support has
                var outgoings = frame.Creates.Where(x => x.VariableType == typeof(OutgoingMessages)).ToArray();
                foreach (var outgoing in outgoings)
                {
                    outgoing.OverrideName(uniqueName(outgoing));
                    chain.Middleware.Insert(++position, new CaptureCascadingMessages(outgoing));
                }

                // Potentially add handling for IResult or HandlerContinuation
                if (rules.TryFindContinuationHandler(chain, frame, out var continuation))
                {
                    chain.Middleware.Insert(++position, continuation!);
                }
            }
            else if (before is TryFinallyWrapperFrame { Inner: MethodCall wrapped } wrapper)
            {
                // GH-7032. The stop check of this call is generated inside the wrapper, so its messages have to be
                // enqueued in there too, ahead of the stop
                foreach (var outgoing in wrapped.Creates.Where(x => x.VariableType == typeof(OutgoingMessages)).ToArray())
                {
                    wrapper.CaptureCascadingMessages(outgoing, uniqueName(outgoing));
                }
            }

            position++;
        }

        var afters = applications.ToArray().Reverse().SelectMany(x => x.BuildAfterCalls(chain, rules)).ToArray();

        if (afters.Any())
        {
            for (int i = 0; i < afters.Length; i++)
            {
                chain.Postprocessors.Insert(i, afters[i]);
            }

            //chain.Postprocessors.AddRange(afters);
        }

        // GH-3975: APPENDED, not inserted. These have to land after the persistence provider's commit
        // frame, and Insert(0) is precisely what puts the After methods above on the wrong side of it.
        var afterCommits = applications.SelectMany(x => x.BuildAfterCommitCalls(chain, rules)).ToArray();
        chain.PostCommitPostprocessors.AddRange(afterCommits);

        // GH-6551. After any the handler or endpoint type declares, in the order the middleware was registered
        chain.CommitFailureHandlers.AddRange(applications.SelectMany(x => x.BuildOnCommitFailedHandlers(chain)));

        // Build exception handlers from all applications
        ApplyExceptionHandling(applications, rules, chain);
    }

    /// <summary>
    /// Give an OnException method's return value a name that cannot collide with the enclosing scope.
    /// The catch block is emitted *inside* the scope that already declares the chain's message body
    /// variable, and both names are derived from their type -- so an OnException that returns the same
    /// type the chain handles produced two locals called e.g. "cascadedFromOnException" nested one
    /// inside the other, and the generated handler failed to compile with CS0136. The handler then
    /// never ran, which is silent: the cascading message is still *sent*, so anything asserting on
    /// sent messages rather than executed ones stayed green.
    /// </summary>
    internal static void DisambiguateOnExceptionReturnValue(MethodCall call)
    {
        var returnVariable = call.ReturnVariable;
        if (returnVariable == null)
        {
            return;
        }

        var usage = returnVariable.Usage;
        if (usage.IsEmpty())
        {
            return;
        }

        returnVariable.OverrideName($"onException{char.ToUpperInvariant(usage[0])}{usage[1..]}");
    }

    internal static void ApplyExceptionHandling(List<Application> applications, GenerationRules rules, IChain chain)
    {
        var exceptionHandlers = applications
            .Where(x => x.HasOnExceptions)
            .SelectMany(x => x.BuildOnExceptionCalls(chain, rules))
            .ToArray();

        if (exceptionHandlers.Length == 0 && !applications.Any(x => x.HasFinally))
        {
            return;
        }

        // Only create TryCatchFinallyFrame if there are exception handlers
        // (TryFinallyWrapperFrame already handles finally-only cases)
        if (exceptionHandlers.Length == 0) return;

        var tryCatchFinally = chain.GetOrCreateTryCatchFinallyFrame();

        foreach (var (exceptionType, call, filter) in exceptionHandlers)
        {
            var frames = new List<Frame> { call };

            // A continuation strategy (IResult, HandlerContinuation, HTTP ProblemDetails response, ...)
            // gets first claim on the return value. If one claims it, that frame *is* the handling of
            // the return value and we must not also cascade it as a message.
            if (rules.TryFindContinuationHandler(chain, call, out var continuation))
            {
                frames.Add(continuation!);
            }
            else if (call.ReturnVariable != null)
            {
                // Otherwise a value returned from OnException is published as a cascading message,
                // mirroring the return-value semantics of handler methods (GH-3000). void/Task returns
                // have no ReturnVariable; EnqueueCascadingAsync unwraps OutgoingMessages/IEnumerable too.
                // Must be the catch-safe frame: CaptureCascadingMessages is a MethodCall whose
                // FindVariables would expose the dependency on the OnException call's return variable,
                // making the arranger pre-link the catch frames and collide with TryCatchFinallyFrame.
                //
                // A tuple return has one variable per element and its ReturnVariable's usage is the whole
                // deconstruction "(var a, var b)", which is not an expression, so cascade each element.
                if (call.Creates.Count() > 1)
                {
                    foreach (var element in call.Creates)
                    {
                        frames.Add(new CaptureCascadingMessagesInCatch(element));
                    }
                }
                else
                {
                    frames.Add(new CaptureCascadingMessagesInCatch(call.ReturnVariable));
                }
            }

            tryCatchFinally.AddCatchBlock(exceptionType, frames.ToArray(), filter);
        }
    }

    public Application AddType([DynamicallyAccessedMembers(MiddlewareMembers)] Type middlewareType,
        Func<IChain, bool>? filter = null)
    {
        filter ??= _ => true;
        var application = new Application(null, middlewareType, filter);
        _applications.Add(application);
        return application;
    }

    public static IEnumerable<MethodInfo> FilterMethods<T>(IChain? chain, IEnumerable<MethodInfo> methods,
        string[] validNames)
        where T : ScopedMiddlewareAttribute
    {
        // MatchesScope watches out for null chain. GH-6773: another entry point of the class, such as an HTTP endpoint
        // named Authorize, is never middleware, whatever its name. GH-6776 / GH-6790: gRPC RPC methods, message
        // handlers and endpoints routed only through HttpGraph.Add are entry points too. That question is asked last,
        // so only a method that would otherwise be middleware pays for it
        return methods
            .Where(x => !x.HasAttribute<WolverineIgnoreAttribute>() && chain!.MatchesScope(x))
            .Where(x => validNames.Contains(x.Name) || x.HasAttribute<T>())
            .Where(x => chain is not IHasEntryPointMethods entryPoints || !entryPoints.IsEntryPoint(x));
    }

    public class Application
    {
        private readonly IChain? _chain;
        private readonly MethodInfo[] _afters;
        private readonly MethodInfo[] _afterCommits;
        private readonly MethodInfo[] _befores;
        private readonly ConstructorInfo? _constructor;
        private readonly MethodInfo[] _finals;
        private readonly MethodInfo[] _onExceptions;
        private readonly MethodInfo[] _onCommitFaileds;
        private readonly MethodInfo[] _onExceptionFilters;

        // GetConstructors / GetMethods walk over the middleware type, so the type has to arrive annotated with
        // MiddlewareMembers: the IL2070 that used to be suppressed here on the grounds that "the registration
        // call site roots the type" was wrong under Native AOT, where a typeof() roots the type and not its
        // methods' reflection metadata. GH-6013 is what that cost; the annotation is what makes the requirement
        // explicit and lets the trim analyzer enforce it on every path that reaches this constructor.
        public Application(IChain? chain, [DynamicallyAccessedMembers(MiddlewareMembers)] Type middlewareType,
            Func<IChain, bool> filter)
        {
            if (!middlewareType.IsPublic && !middlewareType.IsVisible)
            {
                throw new InvalidWolverineMiddlewareException(middlewareType);
            }

            _chain = chain;

            // GH-6753. F#'s `type Middleware = static member Before(...)` is a class with no constructor at all, not a C#
            // static class (abstract sealed). With nothing to construct and nothing but static methods, it is used the
            // way a static class is
            if (!middlewareType.IsStatic() && !hasOnlyStaticMethodsAndNoConstructor(middlewareType))
            {
                var constructors = middlewareType.GetConstructors();
                if (constructors.Length != 1)
                {
                    throw new InvalidWolverineMiddlewareException(middlewareType);
                }

                _constructor = constructors.Single();
            }

            MiddlewareType = middlewareType;
            Filter = filter;

            var methods = middlewareType.GetMethods().Where(x => x.DeclaringType != typeof(object)).ToArray();

            // GH-6750. The methods are found here without regard to their MiddlewareScoping, and filtered by the scope
            // of each chain the middleware is applied to (scopedTo() below). A policy builds its Application once,
            // with no chain, so filtering here applied every scoped method to every kind of chain. A middleware type
            // whose methods are all scoped to other kinds of chain is still valid: it just adds nothing to this one
            _befores = FilterMethods<WolverineBeforeAttribute>(null, methods, BeforeMethodNames).ToArray();
            _afters = FilterMethods<WolverineAfterAttribute>(null, methods, AfterMethodNames).ToArray();
            _afterCommits = FilterMethods<WolverineAfterCommitAttribute>(null, methods, AfterCommitMethodNames).ToArray();
            _finals = FilterMethods<WolverineFinallyAttribute>(null, methods, FinallyMethodNames).ToArray();
            _onExceptions = FilterMethods<WolverineOnExceptionAttribute>(null, methods, OnExceptionMethodNames).ToArray();
            _onCommitFaileds = FilterMethods<WolverineOnCommitFailedAttribute>(null, methods, OnCommitFailedMethodNames).ToArray();
            _onExceptionFilters = methods
                .Where(x => x.IsStatic && x.Name == OnExceptionFilterMethodName && x.ReturnType == typeof(bool) &&
                            x.GetParameters().Length == 1)
                .ToArray();

            if (_befores.Length == 0 &&
                _afters.Length == 0 &&
                _afterCommits.Length == 0 &&
                _finals.Length == 0 &&
                _onExceptions.Length == 0 &&
                _onCommitFaileds.Length == 0)
            {
                throw new InvalidWolverineMiddlewareException(middlewareType);
            }
        }

        public Type MiddlewareType { get; }
        public Func<IChain, bool> Filter { get; }

        private static bool hasOnlyStaticMethodsAndNoConstructor(
            [DynamicallyAccessedMembers(MiddlewareMembers)] Type middlewareType)
        {
            return middlewareType.GetConstructors().Length == 0 &&
                   middlewareType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                       .All(x => x.DeclaringType == typeof(object));
        }

        // GH-6750. Only the methods whose MiddlewareScoping matches this chain
        private static MethodInfo[] scopedTo(IChain chain, MethodInfo[] methods)
        {
            return methods.All(chain.MatchesScope) ? methods : methods.Where(chain.MatchesScope).ToArray();
        }

        public bool MatchByMessageType { get; set; }

        public IEnumerable<Frame> BuildBeforeCalls(IChain chain, GenerationRules rules)
        {
            var frames = buildBefores(chain, rules).ToArray();
            if (frames.Length != 0 && _constructor != null)
            {
                var constructorFrame = new ConstructorFrame(MiddlewareType, _constructor!);
                if (MiddlewareType.CanBeCastTo<IDisposable>() || MiddlewareType.CanBeCastTo<IAsyncDisposable>())
                {
                    constructorFrame.Mode = ConstructorCallMode.UsingNestedVariable;
                }

                yield return constructorFrame;
            }

            foreach (var frame in frames) yield return frame;
        }

        private IEnumerable<Frame> wrapBeforeFrame(IChain chain, MethodCall call, GenerationRules rules,
            bool wrapWithFinals)
        {
            // GH-6791. Only the first before method of this middleware type is wrapped: its try block holds the rest
            // of the chain, the middleware type's other before methods included, so wrapping each one ran every
            // Finally method once per before method
            var scopedFinals = wrapWithFinals ? scopedTo(chain, _finals) : Array.Empty<MethodInfo>();
            if (scopedFinals.Length == 0)
            {
                // GH-6870. ApplyToChain inserts the continuation for this call, after any cascading messages
                // it returns. Yielding one here as well put a second stop check into the chain.
                yield return call;
            }
            else
            {
                // GH-3892: the continuation frame (IResult / HandlerContinuation short-circuit)
                // is handed to the wrapper so that it is generated *inside* the try block and
                // has its variables resolved. Hanging it off call.Next left its variables
                // unresolved (NRE at codegen time) and would have skipped the Finally methods
                // when the middleware short-circuited.
                rules.TryFindContinuationHandler(chain, call, out var continuation);

                var finals = scopedFinals.Select(x => new MethodCall(MiddlewareType, x)).OfType<Frame>().ToArray();

                yield return new TryFinallyWrapperFrame(call, continuation, finals);
            }
        }

        private MethodCall? buildCallForBefore(IChain chain, MethodInfo before)
        {
            if (MatchByMessageType)
            {
                var inputType = chain.InputType();
                var messageType = before.MessageType();

                if (messageType != null && inputType.CanBeCastTo(messageType))
                {
                    return new MethodCallAgainstMessage(MiddlewareType, before, inputType!);
                }
            }
            else
            {
                return new MethodCall(MiddlewareType, before);
            }

            return null;
        }

        private IEnumerable<Frame> buildBefores(IChain chain, GenerationRules rules)
        {
            if (!Filter(chain))
            {
                yield break;
            }

            var befores = scopedTo(chain, _befores);
            if (befores.Length == 0)
            {
                var finals = buildFinals(chain).ToArray();
                if (finals.Length != 0)
                {
                    yield return new TryFinallyWrapperFrame(new CommentFrame("Wrapped by middleware"), finals);
                }

                yield break;
            }

            var wrapped = false;
            foreach (var before in befores)
            {
                var call = buildCallForBefore(chain, before);
                if (call != null)
                {
                    AssertMethodDoesNotHaveDuplicateReturnValues(call);

                    chain.ApplyParameterMatching(call);

                    foreach (var frame in wrapBeforeFrame(chain, call, rules, !wrapped)) yield return frame;
                    wrapped = true;
                }
            }
        }

        private IEnumerable<Frame> buildFinals(IChain chain)
        {
            foreach (var final in scopedTo(chain, _finals))
            {
                if (MatchByMessageType)
                {
                    var messageType = final.MessageType();
                    if (messageType != null && chain.InputType().CanBeCastTo(messageType))
                    {
                        yield return new MethodCallAgainstMessage(MiddlewareType, final, chain.InputType()!);
                    }
                }
                else
                {
                    yield return new MethodCall(MiddlewareType, final);
                }
            }
        }

        public IEnumerable<Frame> BuildAfterCalls(IChain chain, GenerationRules rules)
        {
            var afters = buildAfters(chain).ToArray();

            if (afters.Length != 0 && _constructor != null)
            {
                if (chain.Middleware.OfType<ConstructorFrame>().All(x => x.Variable.VariableType != MiddlewareType))
                {
                    yield return new ConstructorFrame(MiddlewareType, _constructor!);
                }
            }

            foreach (var after in afters) yield return after;
        }

        /// <summary>
        ///     GH-3975. Mirrors <see cref="BuildAfterCalls" />, but the frames are appended to
        ///     <see cref="IChain.PostCommitPostprocessors" /> so they run after the transactional commit.
        /// </summary>
        public IEnumerable<Frame> BuildAfterCommitCalls(IChain chain, GenerationRules rules)
        {
            var afterCommits = buildAfterCommits(chain).ToArray();

            if (afterCommits.Length != 0 && _constructor != null)
            {
                if (chain.Middleware.OfType<ConstructorFrame>().All(x => x.Variable.VariableType != MiddlewareType))
                {
                    yield return new ConstructorFrame(MiddlewareType, _constructor!);
                }
            }

            foreach (var afterCommit in afterCommits) yield return afterCommit;
        }

        private IEnumerable<Frame> buildAfterCommits(IChain chain)
        {
            if (!Filter(chain))
            {
                yield break;
            }

            foreach (var afterCommit in scopedTo(chain, _afterCommits))
            {
                if (MatchByMessageType)
                {
                    var messageType = afterCommit.MessageType();
                    if (messageType != null && chain.InputType().CanBeCastTo(messageType))
                    {
                        yield return new MethodCallAgainstMessage(MiddlewareType, afterCommit, chain.InputType()!);
                    }
                }
                else
                {
                    var call = new MethodCall(MiddlewareType, afterCommit);
                    chain.ApplyParameterMatching(call);
                    yield return call;
                }
            }
        }

        public IEnumerable<(Type ExceptionType, MethodCall Call, MethodInfo? Filter)> BuildOnExceptionCalls(IChain chain, GenerationRules rules)
        {
            if (!Filter(chain)) yield break;

            foreach (var method in scopedTo(chain, _onExceptions))
            {
                var parameters = method.GetParameters();
                if (parameters.Length == 0 || !typeof(Exception).IsAssignableFrom(parameters[0].ParameterType))
                {
                    throw new InvalidWolverineMiddlewareException(
                        $"OnException method '{method.Name}' on type '{MiddlewareType.FullName}' must have an Exception type as its first parameter.");
                }

                var exceptionType = parameters[0].ParameterType;
                var call = new MethodCall(MiddlewareType, method);
                chain.ApplyParameterMatching(call);
                DisambiguateOnExceptionReturnValue(call);
                var filter = _onExceptionFilters.FirstOrDefault(x => x.GetParameters()[0].ParameterType == exceptionType);
                yield return (exceptionType, call, filter);
            }
        }

        public bool HasOnExceptions => _onExceptions.Length > 0;

        /// <summary>
        ///     GH-6551. This middleware type's OnCommitFailed methods, for a chain it applies to
        /// </summary>
        public IEnumerable<CommitFailureHandler> BuildOnCommitFailedHandlers(IChain chain)
        {
            if (!Filter(chain)) yield break;

            foreach (var method in scopedTo(chain, _onCommitFaileds))
            {
                yield return CommitFailureHandler.For(chain, MiddlewareType, method, fromMiddleware: true);
            }
        }
        public bool HasFinally => _finals.Length > 0;

        private IEnumerable<Frame> buildAfters(IChain chain)
        {
            if (!Filter(chain))
            {
                yield break;
            }

            foreach (var after in scopedTo(chain, _afters))
            {
                if (MatchByMessageType)
                {
                    var messageType = after.MessageType();
                    if (messageType != null && chain.InputType().CanBeCastTo(messageType))
                    {
                        yield return new MethodCallAgainstMessage(MiddlewareType, after, chain.InputType()!);
                    }
                }
                else
                {
                    var methodCall = new MethodCall(MiddlewareType, after);
                    chain.ApplyParameterMatching(methodCall);
                    yield return methodCall;
                }
            }
        }
    }
}

/// <summary>
/// Wraps a single frame just inside of a dedicated try/finally block, with the
/// "finallys" executed in the finally{} block.
/// </summary>
public class TryFinallyWrapperFrame : Frame
{
    private readonly Frame _inner;
    private readonly Frame? _continuation;
    private readonly Frame[] _finallys;
    private readonly List<Frame> _cascading = [];

    public TryFinallyWrapperFrame(Frame inner, Frame[] finallys) : this(inner, null, finallys)
    {
    }

    /// <summary>
    /// GH-3892: overload that carries the short-circuiting continuation frame
    /// (IResult / HandlerContinuation evaluation) produced by the same Before
    /// method that owns the finallys. The continuation is generated inside the
    /// try block so the Finally methods still run when the middleware stops the
    /// rest of the chain
    /// </summary>
    public TryFinallyWrapperFrame(Frame inner, Frame? continuation, Frame[] finallys)
        : base(inner.IsAsync || continuation is { IsAsync: true } || finallys.Any(x => x.IsAsync))
    {
        _inner = inner;
        _continuation = continuation;
        _finallys = finallys;

        // GH-6870. Later frames bind to these, not to the variables the nested call creates: those are not
        // in the chain's frame list, so a frame that used one pulled the call out ahead of this wrapper and
        // ahead of the stop check generated inside it. A shadow this frame creates keeps that frame after
        // the wrapper, which emits the stop before it continues.
        foreach (var created in inner.Creates)
        {
            _ = new Variable(created.VariableType, created.Usage, this);
        }
    }

    /// <summary>
    ///     The stop check generated inside the <c>try</c>, when this wrapper was built for a
    ///     <c>Before</c> that returns one. Null when the call does not stop the chain.
    /// </summary>
    internal Frame? Continuation => _continuation;

    /// <summary>
    ///     GH-6886. The <c>Before</c> call this wraps, so a policy can see the parameters it asks for
    /// </summary>
    internal Frame Inner => _inner;

    /// <summary>
    ///     GH-7032. Enqueue messages that the wrapped call returned, inside the <c>try</c> and ahead of the stop check
    /// </summary>
    internal void CaptureCascadingMessages(Variable outgoing, string usage)
    {
        // The shadow that later frames bind to has to keep the name of the variable it stands for
        foreach (var shadow in creates.Where(x => x.VariableType == outgoing.VariableType && x.Usage == outgoing.Usage).ToArray())
        {
            shadow.OverrideName(usage);
        }

        outgoing.OverrideName(usage);

        _cascading.Add(new CaptureCascadingMessages(outgoing));
        IsAsync = true;
    }

    // The frames inside the try block, in the order they run: cascading messages, stop check, rest of the chain
    private Frame? linkFramesInsideTry()
    {
        var next = Next;

        if (_continuation != null)
        {
            // The short-circuit evaluation goes inside the try block so that a
            // stopped chain still unwinds through the finally below (GH-3892)
            _continuation.Next = next;
            next = _continuation;
        }

        for (var i = _cascading.Count - 1; i >= 0; i--)
        {
            _cascading[i].Next = next;
            next = _cascading[i];
        }

        return next;
    }

    /// <summary>
    ///     The middleware <c>Finally</c> calls generated inside this frame's <c>finally</c> block. Exposed
    ///     because these are the only <see cref="MethodCall" />s in a chain's <see cref="IChain.Middleware" />
    ///     that are NOT reachable by walking that list -- they are nested one level in here. A chain type that
    ///     has to bind or describe every method call it will generate (Wolverine.HTTP does both) cannot see
    ///     them otherwise, which is how GH-4339's silently-inert [FromQuery]/[FromHeader]/[FromRoute]
    ///     parameters went unnoticed.
    /// </summary>
    public IReadOnlyList<Frame> Finallys => _finallys;

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        _inner.GenerateCode(method, writer);
        writer.Write("BLOCK:try");
        linkFramesInsideTry()?.GenerateCode(method, writer);

        writer.FinishBlock();
        writer.Write("BLOCK:finally");

        if (_finallys.Length > 1)
        {
            for (var i = 1; i < _finallys.Length; i++)
            {
                _finallys[i - 1].Next = _finallys[i];
            }
        }

        _finallys[0].GenerateCode(method, writer);

        writer.FinishBlock();
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        _inner.GenerateFSharpCode(method, writer);
        writer.Write("BLOCK:try");
        linkFramesInsideTry()?.GenerateFSharpCode(method, writer);

        writer.FinishBlock();
        writer.Write("BLOCK:finally");

        if (_finallys.Length > 1)
        {
            for (var i = 1; i < _finallys.Length; i++)
            {
                _finallys[i - 1].Next = _finallys[i];
            }
        }

        _finallys[0].GenerateFSharpCode(method, writer);

        writer.FinishBlock();
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        foreach (var variable in _inner.FindVariables(chain))
        {
            yield return variable;
        }

        // The continuation frame is generated from within this frame, so it never
        // has its variables resolved by the normal frame arrangement. Leaving this
        // out is the GH-3892 NullReferenceException
        if (_continuation != null)
        {
            foreach (var variable in _continuation.FindVariables(chain))
            {
                yield return variable;
            }
        }

        // GH-7032. The messages themselves come from the wrapped call, which is generated by this frame, so
        // yielding them would pull that call out of here
        foreach (var variable in _cascading.SelectMany(x => x.FindVariables(chain)))
        {
            if (!ReferenceEquals(variable.Creator, _inner)) yield return variable;
        }

        // NOT letting the finallys get involved with ordering frames
        // because that way lies madness
        foreach (var @finally in _finallys)
        {
            foreach (var variable in @finally.FindVariables(chain))
            {
                yield return variable;
            }
        }
    }
}
