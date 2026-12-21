using Amazon.Runtime;
using Amazon.SimpleNotificationService;
using Amazon.SQS;
using JasperFx.Core;
using JasperFx.Descriptors;
using Spectre.Console;
using Wolverine.AmazonSqs.Internal;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.AmazonSns.Internal;

public class AmazonSnsTransport : BrokerTransport<AmazonSnsTopic>, IAsyncDisposable, IDescribeReplyEndpointSetup
{
    public const string SnsProtocol = "sns";

    public const char Separator = '-';

    public AmazonSnsTransport(string protocol) : base(protocol, "Amazon SNS", ["aws", "sns"])
    {
        Topics = new LightweightCache<string, AmazonSnsTopic>(name => new AmazonSnsTopic(name, this));

        IdentifierDelimiter = "-";
    }

    public AmazonSnsTransport() : this(SnsProtocol)
    {
    }

    /// <summary>
    /// GH-4517: the SNS client is only built during host startup, so a null client has exactly two causes
    /// a user can act on. Name both instead of the bare "has not been initialized".
    /// </summary>
    internal static string NotInitializedMessage(Uri? endpointUri = null)
    {
        var target = endpointUri == null ? string.Empty : $" for endpoint '{endpointUri}'";
        return
            $"The Amazon SNS transport has not been initialized{target}. Either UseAmazonSnsTransport() was never called on WolverineOptions, or the Wolverine host has not been started yet -- the underlying IAmazonSimpleNotificationService client is created during host startup.";
    }

    internal AmazonSnsTransport(IAmazonSimpleNotificationService snsClient, IAmazonSQS sqsClient) : this()
    {
        SnsClient = snsClient;
        SqsClient = sqsClient;
    }

    public override Uri ResourceUri
    {
        get
        {
            // An explicitly set ServiceURL (e.g. LocalStack) wins
            if (SnsConfig.ServiceURL.IsNotEmpty())
            {
                return new Uri(SnsConfig.ServiceURL);
            }

            // Otherwise fall back to the configured region so that this purely
            // diagnostic Uri doesn't throw when only RegionEndpoint was set
            try
            {
                var region = SnsConfig.RegionEndpoint?.SystemName;
                if (region.IsNotEmpty())
                {
                    return new Uri($"https://sns.{region}.amazonaws.com");
                }
            }
            catch (Exception)
            {
                // RegionEndpoint resolution can probe ambient configuration; ignore and
                // use the generic fallback below
            }

            return new Uri("sns://amazon");
        }
    }

    [DescribeAsConfigurationState]
    public Func<IWolverineRuntime, AWSCredentials>? CredentialSource { get; set; }
    [IgnoreDescription]
    public LightweightCache<string, AmazonSnsTopic> Topics { get; }

    /// <summary>
    /// Broker-per-tenant registrations (GH-3305). Each tenant owns a child transport pointed at its own SNS
    /// account/region/endpoint (and its own paired SQS client for subscription provisioning); outbound is routed by
    /// <see cref="Envelope.TenantId"/> through a <see cref="Wolverine.Transports.Sending.TenantedSender"/>. SNS is
    /// publish-only, so there is no per-tenant listener — inbound tenant traffic is consumed by the paired per-tenant
    /// SQS subscriptions (see the Amazon SQS broker-per-tenant support).
    /// </summary>
    [IgnoreDescription]
    internal LightweightCache<string, AmazonSnsTenant> Tenants { get; } = new(name => new AmazonSnsTenant(name));

    [ChildDescription]
    public AmazonSimpleNotificationServiceConfig SnsConfig { get; } = new();
    internal IAmazonSimpleNotificationService? SnsClient { get; set; }
    internal IAmazonSQS? SqsClient { get; set; }

    /// <summary>
    /// GH-5126: when set, <see cref="ConnectAsync"/> takes the SNS client from here (typically the application's
    /// IoC container) instead of building one from <see cref="SnsConfig"/>. Not disposed by Wolverine.
    /// </summary>
    internal Func<IWolverineRuntime, IAmazonSimpleNotificationService>? SnsClientSource { get; set; }

    /// <summary>
    /// GH-5126: when set and it returns a client, the SNS-side SQS client used for subscription provisioning
    /// comes from here instead of being built from the paired SQS config. Not disposed by Wolverine.
    /// </summary>
    internal Func<IWolverineRuntime, IAmazonSQS?>? SqsClientSource { get; set; }

    private bool _snsClientIsExternallyOwned;
    private bool _sqsClientIsExternallyOwned;

    public override string? DescribeEndpoint()
    {
        // An explicit ServiceURL (e.g. LocalStack) is a plain endpoint URL; AWS credentials are supplied separately.
        if (SnsConfig.ServiceURL.IsNotEmpty()) return SnsConfig.ServiceURL;

        try
        {
            var region = SnsConfig.RegionEndpoint?.SystemName;
            if (region.IsNotEmpty()) return region;
        }
        catch (Exception)
        {
            // RegionEndpoint resolution can probe ambient configuration; ignore.
        }

        return null;
    }

    public int LocalStackPort { get; set; }

    public bool UseLocalStackInDevelopment { get; set; }
    internal AmazonSqsTransport SQS { get; set; } = null!;

    /// <summary>
    /// True when <see cref="SQS"/> is a standalone helper transport (named-broker case, GH-3305) rather than a
    /// transport registered in the <see cref="TransportCollection"/>. When true, its connection config is seeded
    /// from this transport's own SNS connection in <see cref="ConnectAsync"/> so the subscription-provisioning
    /// client targets the same account/region as the named SNS broker.
    /// </summary>
    internal bool PairedSqsIsStandalone { get; set; }

    private const string FifoSuffix = ".fifo";

    // TODO duplicated code in SqsTransport
    public static string SanitizeSnsName(string identifier)
    {
        //AWS requires FIFO topics to have a `.fifo` suffix. Only a TRAILING `.fifo` is that suffix
        // (GH-5774); one anywhere else in the name, like My.App.FifoOrderPlaced, is sanitized as usual
        if (identifier.EndsWith(FifoSuffix, StringComparison.OrdinalIgnoreCase))
        {
            var suffixIndex = identifier.Length - FifoSuffix.Length;
            var prefix = identifier[..suffixIndex];
            var suffix = identifier[suffixIndex..];

            prefix = prefix.Replace('.', Separator);

            return prefix + suffix;
        }

        // ".fifo" suffix not found
        return identifier.Replace('.', Separator);
    }

    public override string SanitizeIdentifier(string identifier)
    {
        return SanitizeSnsName(identifier);
    }
    
    protected override IEnumerable<AmazonSnsTopic> endpoints()
    {
        return Topics;
    }

    protected override AmazonSnsTopic findEndpointByUri(Uri uri)
    {
        if (uri.Scheme != Protocol)
        {
            throw new ArgumentOutOfRangeException(nameof(uri),
                $"Amazon SNS Uris must use the format '{Protocol}://{{topicName}}': {uri}");
        }

        return Topics.FirstOrDefault(x => x.Uri.OriginalString == uri.OriginalString) ?? Topics[uri.OriginalString.Split("//")[1].TrimEnd('/')];
    }

    /// <summary>
    /// GH-6794. SNS has no listeners, so it never had a reply endpoint of its own, and every envelope it published went
    /// out with no reply-uri: request/reply over an SNS topic always timed out. It now uses the dedicated reply endpoint
    /// of the SQS transport it is paired with: the per-node response queue from <c>EnableSystemQueues()</c>, or an SQS
    /// listener marked <c>UseForReplies()</c>. Never an ordinary SQS listener, which every node consumes
    /// </summary>
    public override Endpoint? ReplyEndpoint()
    {
        if (PairedSqsIsStandalone) return null;

        return SQS?.ReplyEndpoint() is { IsUsedForReplies: true } reply ? reply : null;
    }

    /// <summary>
    ///     GH-6792. What gives this transport a reply endpoint, for the error request/reply throws without one
    /// </summary>
    public string DescribeHowToEnableReplies()
    {
        return
            "Amazon SNS has no listeners, so replies come back through the SQS transport's reply endpoint: turn on its per-node response queue with EnableSystemQueues() on UseAmazonSqsTransport() (never in the serverless modes), or mark an SQS queue listener that only this node consumes with UseForReplies()";
    }

    public override ValueTask ConnectAsync(IWolverineRuntime runtime)
    {
        // Named broker (GH-3305): the standalone paired SQS transport is not user-configured, so align its
        // connection with this SNS broker's own so subscription provisioning targets the same account/region.
        if (PairedSqsIsStandalone)
        {
            if (SnsConfig.ServiceURL.IsNotEmpty())
            {
                SQS.Config.ServiceURL = SnsConfig.ServiceURL;
            }
            else if (SnsConfig.RegionEndpoint != null)
            {
                SQS.Config.RegionEndpoint = SnsConfig.RegionEndpoint;
            }

            SQS.Config.AuthenticationRegion = SnsConfig.AuthenticationRegion;
        }

        if (SnsClient == null && SnsClientSource != null)
        {
            SnsClient = SnsClientSource(runtime);
            _snsClientIsExternallyOwned = true;
        }

        if (SqsClient == null && SqsClientSource != null)
        {
            SqsClient = SqsClientSource(runtime);
            _sqsClientIsExternallyOwned = SqsClient != null;
        }

        SnsClient ??= BuildSnsClient(runtime);
        SqsClient ??= BuildSqsClient(runtime);

        // Broker-per-tenant (GH-3305): now that the parent connection is fully resolved, seed each tenant's child
        // transport from it and build the tenant's own SNS + paired SQS clients. There is no listener to start (SNS
        // is publish-only); the tenant's topic + subscriptions are provisioned lazily on first publish through the
        // tenant's own clients (AmazonSnsTopic.InitializeAsync).
        foreach (var tenant in Tenants)
        {
            tenant.Compile(this, runtime);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// GH-4518: this used to be a bare NotImplementedException, which crashed any read-only tooling that
    /// enumerates transports for diagnostics -- `wolverine-diagnostics describe`, CritterWatch's transport
    /// view -- on any host that registered SNS at all. The keys are attribute names from
    /// <see cref="AmazonSnsTopic.GetAttributesAsync"/>.
    /// </summary>
    public override IEnumerable<PropertyColumn> DiagnosticColumns()
    {
        yield return new PropertyColumn("Topic Name", "name");
        yield return new PropertyColumn("Subscriptions", "SubscriptionsConfirmed", Justify.Right);
        yield return new PropertyColumn("Pending", "SubscriptionsPending", Justify.Right);
    }
    
    internal AmazonSnsTopic EndpointForTopic(string topicName)
    {
        return Topics[topicName];
    }
    
    internal void ConnectToLocalStack(int port = 4566)
    {
        CredentialSource = _ => new BasicAWSCredentials("ignore", "ignore");
        SnsConfig.ServiceURL = $"http://localhost:{port}";
        SQS.Config.ServiceURL = $"http://localhost:{port}";
    }

    /// <summary>
    /// GH-5126: apply the value of a named connection string -- the service URL (e.g. <c>http://localhost:4566</c>)
    /// that the Aspire LocalStack and Floci hosting integrations put at <c>ConnectionStrings:{name}</c>. It is
    /// applied to the SNS config and, unless the paired SQS config already has its own ServiceURL (e.g. from
    /// <c>UseAmazonSqsTransportUsingNamedConnection</c>), to the paired SQS config used for subscription
    /// provisioning, as <see cref="ConnectToLocalStack"/> does. Unless credentials were configured explicitly, the
    /// same placeholder credentials as <see cref="ConnectToLocalStack"/> are applied.
    /// </summary>
    internal void ApplyNamedServiceUrl(string connectionStringName, string value)
    {
        var serviceUrl = parseNamedServiceUrl(connectionStringName, value);
        SnsConfig.ServiceURL = serviceUrl;
        if (SQS.Config.ServiceURL.IsEmpty())
        {
            SQS.Config.ServiceURL = serviceUrl;
        }

        CredentialSource ??= _ => new BasicAWSCredentials("ignore", "ignore");
    }

    private static string parseNamedServiceUrl(string connectionStringName, string value)
    {
        var trimmed = value.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return trimmed;
        }

        throw new InvalidOperationException(
            $"The connection string named '{connectionStringName}' for the Amazon SNS transport must be an absolute http(s) service URL such as 'http://localhost:4566', which is what the Aspire LocalStack and Floci integrations supply.");
    }
    
    internal IAmazonSimpleNotificationService BuildSnsClient(IWolverineRuntime runtime)
    {
        if (CredentialSource == null)
        {
            return new AmazonSimpleNotificationServiceClient(SnsConfig);
        }

        var credentials = CredentialSource(runtime);
        return new AmazonSimpleNotificationServiceClient(credentials, SnsConfig);
    }

    internal AmazonSQSClient BuildSqsClient(IWolverineRuntime runtime)
    {
        if (CredentialSource == null)
        {
            return new AmazonSQSClient(SQS.Config);
        }

        var credentials = CredentialSource(runtime);
        return new AmazonSQSClient(credentials, SQS.Config);
    }

    public async ValueTask DisposeAsync()
    {
        // GH-5126: clients taken from the container belong to the container
        if (!_snsClientIsExternallyOwned) SnsClient?.Dispose();
        if (!_sqsClientIsExternallyOwned) SqsClient?.Dispose();

        // Broker-per-tenant (GH-3305): each tenant owns its own SNS + paired SQS clients through its child transport.
        foreach (var tenant in Tenants)
        {
            await tenant.Transport.DisposeAsync();
        }
    }

    /// <summary>
    /// Override to customize the queue policy for permissions for an AWS SQS queue that subscribes to
    /// an SNS topic
    /// </summary>
    [IgnoreDescription]
    public Func<SqsTopicDescription, string> QueuePolicyBuilder { get; set; } = description =>
    {
        var queuePolicy = $$"""
                            {
                              "Version": "2012-10-17",
                              "Statement": [{
                                  "Effect": "Allow",
                                  "Principal": {
                                      "Service": "sns.amazonaws.com"
                                  },
                                  "Action": "sqs:SendMessage",
                                  "Resource": "{{description.QueueArn}}",
                                  "Condition": {
                                    "ArnEquals": {
                                        "aws:SourceArn": "{{description.TopicArn}}"
                                    }
                                  }
                              }]
                            }
                            """;

        return queuePolicy;
    };
}
