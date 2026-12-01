using System.Collections;
using System.Diagnostics.CodeAnalysis;
using JasperFx.Core;
using Wolverine.Configuration;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Wolverine.Transports.Stub;
using Wolverine.Transports.Tcp;

namespace Wolverine;

public class TransportCollection : IEnumerable<ITransport>, IAsyncDisposable
{
    private readonly List<IEndpointPolicy> _policies = new();
    private readonly Dictionary<string, ITransport> _transports = new();
    private Endpoint? _nodeControlEndpoint;

    internal TransportCollection()
    {
        Add(new StubTransport());
        Add(new LocalTransport());
        Add(new TcpTransport());
    }

    /// <summary>
    ///     The endpoint to use for sending system messages to a specific Node
    /// </summary>
    public Endpoint? NodeControlEndpoint
    {
        get => _nodeControlEndpoint;
        set
        {
            if (value != null)
            {
                value.IsListener = true;

                // CritterWatch GH-907: whatever endpoint carries node control traffic is system
                // traffic by definition. The database and shared-memory control endpoints are born
                // with the System role, but a generic endpoint promoted to control duty (e.g.
                // UseTcpForControlEndpoint) was not — leaving its agent-command traffic visible to
                // metrics as apparent application volume.
                value.Role = EndpointRole.System;

                // GH-1670 follow-up: node control traffic is nothing but IAgentCommand executions
                // and their replies. The receive span and the pipeline-level execution span are
                // gated by the ENDPOINT's telemetry flag, not the agent-command chain's, so a
                // broker control queue (EnableWolverineControlQueues) or TCP control endpoint was
                // still publishing send/receive/execution Open Telemetry spans for every agent
                // command. The database control endpoint is already born with telemetry off; this
                // closes the same hole for promoted endpoints.
                value.TelemetryEnabled = false;
            }

            _nodeControlEndpoint = value;
        }
    }

    internal IEnumerable<IEndpointPolicy> EndpointPolicies => _policies;

    ValueTask IAsyncDisposable.DisposeAsync() =>
        _transports.Values.MaybeDisposeAllAsync();

    public IEnumerator<ITransport> GetEnumerator()
    {
        return _transports.Values.GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    internal void AddPolicy(IEndpointPolicy policy)
    {
        _policies.Add(policy);
    }

    public ITransport? ForScheme(string scheme)
    {
        var key = scheme.ToLowerInvariant();
        if (_transports.TryGetValue(key, out var transport))
        {
            return transport;
        }

        // GH-4200: a transport may answer to more than one scheme -- HTTP declares `https` but `http://…`
        // is an ordinary address on a container network. Deliberately a fallback scan rather than extra
        // dictionary keys: registering one transport under several keys would make it appear twice in
        // this collection's own enumeration, double-initializing it and double-counting its endpoints in
        // AllEndpoints(). The scan only runs on a miss, which previously threw outright, and there are
        // never more than a handful of transports.
        return _transports.Values.FirstOrDefault(x => x.AdditionalProtocols.Contains(key));
    }

    public void Add(ITransport transport)
    {
        _transports[transport.Protocol] = transport;
    }

    public T GetOrCreate<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(BrokerName? name = null) where T : ITransport, new()
    {
        if (name == null)
        {
            return getOrCreateDefault<T>();
        }
        else
        {
            var transport = _transports.Values.OfType<T>().FirstOrDefault(x => x.Protocol == name.Name);
            if (transport == null)
            {
                transport = (T)Activator.CreateInstance(typeof(T), name.Name)!;
                _transports[name.Name] = transport!;
            }

            return transport!;
        }

    }

    // GH-6065: with no broker name, resolve the *default* broker for T -- the transport registered under the
    // protocol a parameterless T answers to -- rather than the first T registered under any name. Otherwise
    // AddNamedXBroker("b") followed by UseX() silently configured broker b and never created the default.
    private T getOrCreateDefault<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : ITransport, new()
    {
        var protocol = DefaultProtocol<T>.Value;
        if (protocol != null && _transports.TryGetValue(protocol, out var cached) && cached is T cachedTransport)
        {
            return cachedTransport;
        }

        // Only built when the default broker is missing or the protocol is not yet known for T; the protocol
        // of a parameterless transport is fixed per type, so it is cached for every later lookup
        var created = new T();
        DefaultProtocol<T>.Value = created.Protocol;

        if (_transports.TryGetValue(created.Protocol, out var existing))
        {
            if (existing is T existingTransport)
            {
                return existingTransport;
            }

            // Something else holds T's default protocol key; keep the old "any instance of T" behaviour
            // rather than displacing it
            var any = _transports.Values.OfType<T>().FirstOrDefault();
            if (any != null)
            {
                return any;
            }

            throw new InvalidOperationException(
                $"Cannot register the default {typeof(T).Name} because the protocol '{created.Protocol}' is already used by {existing.GetType().Name}");
        }

        _transports[created.Protocol] = created;
        return created;
    }

    private static class DefaultProtocol<T>
    {
        public static string? Value;
    }

    internal ITransport Find(Uri uri)
    {
        var transport = ForScheme(uri.Scheme);
        if (transport == null)
        {
            throw new InvalidOperationException($"Unknown Transport scheme '{uri.Scheme}'");
        }

        return transport;
    }

    public Endpoint? TryGetEndpoint(Uri uri)
    {
        return Find(uri).TryGetEndpoint(uri);
    }

    public Endpoint GetOrCreateEndpoint(Uri uri)
    {
        return Find(uri).GetOrCreateEndpoint(uri);
    }

    public Endpoint[] AllEndpoints()
    {
        return _transports.Values.SelectMany(x => x.Endpoints()).ToArray();
    }

    internal void RemoveLocal()
    {
        _transports.Remove(TransportConstants.Local);
    }
}