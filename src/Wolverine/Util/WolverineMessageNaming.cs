using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.RegularExpressions;
using ImTools;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Wolverine.Attributes;

namespace Wolverine.Util;

public interface IMessageTypeNaming
{
    bool TryDetermineName(Type messageType, out string messageTypeName);
}

internal class WebSocketMessageNaming : IMessageTypeNaming
{
    public bool TryDetermineName(Type messageType, out string messageTypeName)
    {
        if (messageType.CanBeCastTo<WebSocketMessage>())
        {
            messageTypeName = PascalToKebabCase(messageType.NameInCode());
            return true;
        }

        messageTypeName = default!;
        return false;
    }
    
    public static string PascalToKebabCase(string value)
    {
        return value.SplitPascalCase().Replace(' ', '_').ToLowerInvariant();
    }
}

internal class InteropAttributeForwardingNaming : IMessageTypeNaming
{
    public bool TryDetermineName(Type messageType, out string messageTypeName)
    {
        if (messageType.TryGetAttribute<InteropMessageAttribute>(out var att))
        {
            messageTypeName = att.InteropType.ToMessageTypeName();
            return true;
        }

        messageTypeName = default!;
        return false;
    }
}

internal class MessageIdentityAttributeNaming : IMessageTypeNaming
{
    public bool TryDetermineName(Type messageType, out string messageTypeName)
    {
        if (messageType.TryGetAttribute<MessageIdentityAttribute>(out var att))
        {
            messageTypeName = att.GetName()!;

            return true;
        }

        messageTypeName = default!;
        return false;
    }
}

internal class ForwardNaming : IMessageTypeNaming
{
    [UnconditionalSuppressMessage("Trimming", "IL2067",
        Justification = "messageType originates from Wolverine's message-type registry (HandlerDiscovery / RegisterMessageType). The IForwardsTo<> interface closure inspection runs against application-rooted forwarder types preserved by the registration.")]
    public bool TryDetermineName(Type messageType, out string messageTypeName)
    {
        if (messageType.Closes(typeof(IForwardsTo<>)))
        {
            var forwardedType = messageType.FindInterfaceThatCloses(typeof(IForwardsTo<>))!.GetGenericArguments()
                .Single();
            messageTypeName = forwardedType.ToMessageTypeName();
            return true;
        }

        messageTypeName = default!;
        return false;
    }
}

internal class FullTypeNaming : IMessageTypeNaming
{
    private static readonly Regex _aliasSanitizer = new("<|>", RegexOptions.Compiled);

    public bool TryDetermineName(Type messageType, out string messageTypeName)
    {
        var nameToAlias = messageType.FullName;
        if (messageType.IsGenericType)
        {
            nameToAlias = _aliasSanitizer.Replace(messageType.GetPrettyName(), string.Empty);
        }

        var parts = new List<string> { nameToAlias! };
        if (messageType.IsNested)
        {
            parts.Insert(0, messageType.DeclaringType!.Name);
        }

        messageTypeName = string.Join("_", parts).Replace(',', '_');
        return true;
    }
}

internal class InteropAssemblyInterfaces : IMessageTypeNaming
{
    // GH-6528. Immutable: adding an assembly builds a new instance (see WolverineMessageNaming.AddMessageInterfaceAssembly),
    // so a host resolving names on another thread never enumerates a list while it is being written
    private readonly Assembly[] _assemblies;

    public InteropAssemblyInterfaces() : this([])
    {
    }

    private InteropAssemblyInterfaces(Assembly[] assemblies)
    {
        _assemblies = assemblies;
    }

    internal IReadOnlyList<Assembly> Assemblies => _assemblies;

    internal InteropAssemblyInterfaces With(Assembly assembly)
    {
        return _assemblies.Contains(assembly) ? this : new InteropAssemblyInterfaces([.._assemblies, assembly]);
    }

    // Suppression rather than annotating the IMessageTypeNaming interface +
    // 6 implementations: the messageType comes from runtime-resolved message
    // types that are already kept by virtue of being instantiated. Trimming
    // could in theory remove an interface from messageType's interface list,
    // but the impl is opt-in interop naming — Apps that need it register the
    // assemblies explicitly via opts.AddInteropAssembly(...), which keeps
    // those assemblies' types in the trim graph.
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "InteropAssemblyInterfaces is opt-in interop naming; consumers register assemblies explicitly which preserves the relevant interfaces in the trim graph.")]
    public bool TryDetermineName(Type messageType, out string messageTypeName)
    {
        var @interface = messageType.GetInterfaces()
            .FirstOrDefault(x => _assemblies.Contains(x.Assembly));

        if (@interface != null)
        {
            messageTypeName = @interface.ToMessageTypeName();
            return true;
        }

        messageTypeName = default!;
        return false;
    }
}

public static class WolverineMessageNaming
{
    /// <summary>
    /// GH-6528. The naming strategies and the names they resolved, swapped together copy-on-write. These are
    /// process-wide statics: one host's configuration (<see cref="InsertFirst{T}"/>,
    /// <see cref="AddMessageInterfaceAssembly"/>) can run while another host in the same process resolves names, so
    /// the strategies are an immutable array, and a name is only memoized into the state whose strategies computed
    /// it. A name resolved by the previous strategies never lands in the cache a change just cleared (GH-3703).
    /// </summary>
    private sealed class NamingState
    {
        public NamingState(IMessageTypeNaming[] strategies, ImHashMap<Type, string> names)
        {
            Strategies = strategies;
            Names = names;
        }

        public IMessageTypeNaming[] Strategies { get; }
        public ImHashMap<Type, string> Names { get; }
    }

    private static readonly object _configurationLock = new();

    private static NamingState _state = new(
    [
        new MessageIdentityAttributeNaming(),
        new WebSocketMessageNaming(),
        new InteropAttributeForwardingNaming(),
        new ForwardNaming(),
        new InteropAssemblyInterfaces(),
        new FullTypeNaming()
    ], ImHashMap<Type, string>.Empty);

    public static void InsertFirst<T>() where T : IMessageTypeNaming, new()
    {
        lock (_configurationLock)
        {
            var strategies = Volatile.Read(ref _state).Strategies;
            if (strategies[0] is T) return;

            // A new strategy set invalidates every memoized name (GH-3703)
            Volatile.Write(ref _state, new NamingState([new T(), ..strategies], ImHashMap<Type, string>.Empty));
        }
    }

    /// <summary>
    ///     Tag an assembly as containing message types that should be used for interoperability with
    ///     NServiceBus or MassTransit
    /// </summary>
    /// <param name="assembly"></param>
    public static void AddMessageInterfaceAssembly(Assembly assembly)
    {
        lock (_configurationLock)
        {
            var strategies = Volatile.Read(ref _state).Strategies;
            var naming = strategies.OfType<InteropAssemblyInterfaces>().Single();
            var replacement = naming.With(assembly);
            if (ReferenceEquals(replacement, naming)) return;

            var changed = strategies.Select(x => ReferenceEquals(x, naming) ? replacement : x).ToArray();

            // Discard every memoized message type name. Changing the naming strategies invalidates any name
            // already resolved by the previous set -- a type cached under its full name by an earlier
            // ToMessageTypeName() call (or by PrepopulateCache during a host start) would otherwise keep that
            // name forever and silently ignore the new strategy. See GH-3703.
            Volatile.Write(ref _state, new NamingState(changed, ImHashMap<Type, string>.Empty));
        }
    }

    public static string GetPrettyName(this Type t)
    {
        if (!t.IsGenericType)
        {
            return t.Name;
        }

        var name = t.Name[..t.Name.LastIndexOf('`')];
        var generics = t.GetGenericArguments()
            .Aggregate("<",
                (aggregate, type) =>
                {
                    var prettyName = GetPrettyName(type);

                    if (aggregate == "<")
                    {
                        return $"{aggregate}{prettyName}";
                    }

                    return $"{aggregate},{prettyName}";
                });
        return $"{name}{generics}>";
    }

    public static string ToMessageTypeName(this Type type)
    {
        var state = Volatile.Read(ref _state);
        if (state.Names.TryFind(type, out var alias))
        {
            return alias;
        }

        var name = toMessageTypeName(state.Strategies, type);
        memoize(state, type, name);

        return name;
    }

    /// <summary>
    /// Pre-populate the message-type-name cache with the supplied types. Called during
    /// Wolverine startup so the per-message <see cref="ToMessageTypeName(Type)"/> hot
    /// path never pays the first-occurrence reflection cost (attribute reads, interface
    /// walks, generic-type pretty-printing) inside <c>Envelope</c> construction or
    /// dispatch. See issue #1577 (cold-start optimizations).
    /// </summary>
    /// <param name="types">Types to resolve and cache. Duplicates are tolerated.</param>
    public static void PrepopulateCache(IEnumerable<Type> types)
    {
        if (types == null) return;

        foreach (var type in types)
        {
            if (type == null) continue;

            var state = Volatile.Read(ref _state);
            if (state.Names.TryFind(type, out _)) continue;

            var name = toMessageTypeName(state.Strategies, type);
            memoize(state, type, name);
        }
    }

    // GH-6528. CAS, so two threads memoizing different types never lose each other's names, and a name computed by
    // strategies that have since changed is never written into the state that replaced them
    private static void memoize(NamingState computedBy, Type type, string name)
    {
        while (true)
        {
            var current = Volatile.Read(ref _state);
            if (!ReferenceEquals(current.Strategies, computedBy.Strategies)) return;

            var next = new NamingState(current.Strategies, current.Names.AddOrUpdate(type, name));
            if (ReferenceEquals(Interlocked.CompareExchange(ref _state, next, current), current)) return;
        }
    }

    private static string toMessageTypeName(IMessageTypeNaming[] strategies, Type type)
    {
        foreach (var namingStrategy in strategies)
        {
            if (namingStrategy.TryDetermineName(type, out var name))
            {
                return name;
            }
        }

        return type.Name;
    }
}
