using JasperFx.Core.Reflection;
using MQTTnet.Extensions.ManagedClient;
using Wolverine.Configuration;
using Wolverine.MQTT.Internals;
using Wolverine.Runtime;
using Wolverine.Transports.Sending;

namespace Wolverine.MQTT;

public class MqttTransportExpression
{
    private readonly MqttTransport _transport;
    private readonly WolverineOptions _options;

    internal MqttTransportExpression(MqttTransport transport, WolverineOptions options)
    {
        _transport = transport;
        _options = options;
    }

    /// <summary>
    ///     Apply a policy to all listening endpoints
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    public MqttTransportExpression ConfigureListeners(Action<MqttListenerConfiguration> configure)
    {
        var policy = new LambdaEndpointPolicy<MqttTopic>((e, _) =>
        {
            if (e.Role == EndpointRole.System)
            {
                return;
            }

            if (!e.IsListener)
            {
                return;
            }

            var configuration = new MqttListenerConfiguration(e);
            configure(configuration);

            configuration.As<IDelayedEndpointConfiguration>().Apply();
        });

        _options.Policies.Add(policy);

        return this.As<MqttTransportExpression>();
    }

    /// <summary>
    ///     Apply a policy to all MQTT subscribers
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    public MqttTransportExpression ConfigureSenders(Action<MqttSubscriberConfiguration> configure)
    {
        var policy = new LambdaEndpointPolicy<MqttTopic>((e, _) =>
        {
            if (e.Role == EndpointRole.System)
            {
                return;
            }

            if (!e.Subscriptions.Any() && e is not ITopicEndpoint)
            {
                return;
            }

            var configuration = new MqttSubscriberConfiguration(e);
            configure(configuration);

            configuration.As<IDelayedEndpointConfiguration>().Apply();
        });

        _options.Policies.Add(policy);

        return this.As<MqttTransportExpression>();
    }

    /// <summary>
    /// Disable Wolverine's automatic Request/Reply topic (<c>wolverine/response/{node}</c>) subscription for a specific node
    /// </summary>
    /// <returns></returns>
    public MqttTransportExpression DisableSystemRequestReplyTopicDeclaration()
    {
        _transport.DeclareRequestReplySystemTopic = false;

        return this;
    }

    /// <summary>
    /// Put the per-node system reply topic inside a topic namespace of your own: <c>ReplyTopicPrefix("app/acme")</c>
    /// makes it <c>app/acme/wolverine/response/{node}</c>, so that a broker ACL that allows <c>app/acme/#</c> covers it.
    /// This moves the reply topic; to drop it, use <see cref="DisableSystemRequestReplyTopicDeclaration"/>
    /// </summary>
    /// <param name="prefix">One or more topic levels, without wildcards</param>
    /// <returns></returns>
    public MqttTransportExpression ReplyTopicPrefix(string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);

        var trimmed = prefix.Trim().Trim('/');
        if (trimmed.Length == 0 || trimmed.IndexOfAny(['+', '#']) >= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(prefix),
                $"'{prefix}' is not a valid MQTT reply topic prefix. Use one or more topic levels without the '+' or '#' wildcards, like 'app/acme'");
        }

        _transport.ReplyTopicPrefix = trimmed;

        return this;
    }

    /// <summary>
    /// #6793. Put the service name in the per-node system reply topic: <c>wolverine/response/{service name}/{node}</c>
    /// instead of <c>wolverine/response/{node}</c>. In <c>DurabilityMode.Balanced</c> node numbers are elected per
    /// application, so node 1 of two applications on one broker otherwise subscribe to the same reply topic and each
    /// receives the other's replies. The service name is lower cased, and anything but letters, digits, '-' and '_'
    /// becomes '-'. Combines with <see cref="ReplyTopicPrefix"/>. Opt in, because it moves the reply topic, which a
    /// broker ACL may name
    /// </summary>
    /// <returns></returns>
    public MqttTransportExpression ScopeReplyTopicToApplication()
    {
        _transport.IncludeServiceNameInReplyTopic = true;

        return this;
    }

    /// <summary>
    /// GH-7120. Subscribe to the per-node system reply topic at quality of service 0 (<c>AtMostOnce</c>). A broker counts
    /// the unacknowledged messages of quality of service 1 and 2 for the whole connection, so while a paused listener
    /// holds the connection's limit, replies wait too and a request with <c>InvokeAsync&lt;T&gt;()</c> can time out.
    /// Messages at quality of service 0 don't count towards that limit, so replies keep arriving. The price: the broker
    /// doesn't resend a reply at quality of service 0, so a reply that is lost on the way, for example while the
    /// connection drops, is gone, and the request then times out. Off by default. Only for the system reply topic, not
    /// for a listener marked <c>UseForReplies()</c>
    /// </summary>
    /// <returns></returns>
    public MqttTransportExpression ReceiveRepliesAtMostOnce()
    {
        _transport.ReplyTopicAtMostOnce = true;

        return this;
    }

    /// <summary>
    /// Override the routing behavior for unknown or missing tenant ids when using broker-per-tenant MQTT
    /// multi-tenancy (GH-3307). See <see cref="TenantedIdBehavior"/>. Default is
    /// <see cref="Wolverine.Transports.Sending.TenantedIdBehavior.DeadLetterUnknownTenants"/> since Wolverine 7.0 (GH-5196):
    /// an unknown tenant id is dead lettered rather than sent to the default broker. <c>RestoreV6Defaults()</c> restores
    /// <see cref="Wolverine.Transports.Sending.TenantedIdBehavior.FallbackToDefault"/>.
    /// </summary>
    /// <param name="behavior"></param>
    /// <returns></returns>
    public MqttTransportExpression TenantIdBehavior(TenantedIdBehavior behavior)
    {
        _transport.TenantedIdBehavior = behavior;
        return this;
    }

    /// <summary>
    /// Register a tenant that is served by its own dedicated MQTT connection (its own broker) while sharing the
    /// topic topology declared on this transport. Outbound messages carrying a matching
    /// <see cref="Envelope.TenantId"/> are routed to this tenant's connection; inbound messages consumed from it
    /// are stamped with the tenant id. The tenant connection is always given a unique ClientId derived from the
    /// tenant id, because MQTT brokers forcibly disconnect a second connection sharing a ClientId.
    /// </summary>
    /// <param name="tenantId"></param>
    /// <param name="configure">Configuration for the tenant's own broker connection</param>
    /// <param name="jwt">Optional bearer token authentication for the tenant's own connection. The authentication method
    /// defaults to OAUTH2-JWT and is overridable via <see cref="MqttJwtAuthenticationOptions.AuthenticationMethod"/>.</param>
    /// <returns></returns>
    public MqttTransportExpression AddTenant(string tenantId, Action<ManagedMqttClientOptionsBuilder> configure,
        MqttJwtAuthenticationOptions? jwt = null)
    {
        if (string.IsNullOrEmpty(tenantId))
        {
            throw new ArgumentOutOfRangeException(nameof(tenantId), "Empty or null tenantId");
        }

        ArgumentNullException.ThrowIfNull(configure);

        var builder = new ManagedMqttClientOptionsBuilder();
        configure(builder);

        var tenant = _transport.Tenants[tenantId];
        tenant.Options = builder.Build();
        tenant.Jwt = jwt;

        return this;
    }

    /// <summary>
    /// Register a tenant that is served by its own dedicated MQTT connection (its own broker), bypassing the
    /// fluent builder. See <see cref="AddTenant(string, Action{ManagedMqttClientOptionsBuilder}, MqttJwtAuthenticationOptions)"/>.
    /// </summary>
    /// <param name="tenantId"></param>
    /// <param name="mqttOptions">The connection options for the tenant's own broker</param>
    /// <param name="jwt">Optional bearer token authentication for the tenant's own connection. The authentication method
    /// defaults to OAUTH2-JWT and is overridable via <see cref="MqttJwtAuthenticationOptions.AuthenticationMethod"/>.</param>
    /// <returns></returns>
    public MqttTransportExpression AddTenant(string tenantId, ManagedMqttClientOptions mqttOptions,
        MqttJwtAuthenticationOptions? jwt = null)
    {
        if (string.IsNullOrEmpty(tenantId))
        {
            throw new ArgumentOutOfRangeException(nameof(tenantId), "Empty or null tenantId");
        }

        ArgumentNullException.ThrowIfNull(mqttOptions);

        var tenant = _transport.Tenants[tenantId];
        tenant.Options = mqttOptions;
        tenant.Jwt = jwt;

        return this;
    }
}