using System.Security.Cryptography;
using System.Text;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using JasperFx.Core;
using JasperFx.Descriptors;
using Microsoft.Extensions.Logging;
using Spectre.Console;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.AmazonSqs.Internal;

public class AmazonSqsTransport : BrokerTransport<AmazonSqsQueue>, IAsyncDisposable, IDescribeReplyEndpointSetup
{
    /// <summary>
    ///     GH-6792. What gives this transport a reply endpoint, for the error request/reply throws without one
    /// </summary>
    public string DescribeHowToEnableReplies()
    {
        return "Amazon SQS gives each node a response queue only with EnableSystemQueues() (SystemQueuePrefix() names it), and never in the serverless modes. Or mark an SQS queue listener with UseForReplies()";
    }

    /// <summary>
    /// GH-5201. <see cref="WolverineOptions.V6DefaultsRestored" /> as this transport read it when it started, for
    /// the queue defaults 7.0 flipped
    /// </summary>
    internal bool V6DefaultsRestoredAtStartup => V6DefaultsRestored;

    public const string DeadLetterQueueName = DeadLetterQueueConstants.DefaultQueueName;
    public const string ResponseEndpointName = "AmazonSqsResponses";
    public const char Separator = '-';

    private static readonly TimeSpan OrphanThreshold = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromMinutes(2);
    private const string LastActiveTagKey = "wolverine:last-active";

    internal readonly List<AmazonSqsQueue> SystemQueues = new();

    /// <summary>
    /// GH-4282. The node control queue built eagerly by
    /// <see cref="AmazonSqsTransportConfiguration.EnableWolverineControlQueues" />, tracked here rather than
    /// on the configuration object because one transport can be reached through more than one
    /// configuration instance. Kept so a later <c>SystemQueuePrefix()</c> call can rebuild it under the
    /// prefixed name.
    /// </summary>
    internal AmazonSqsQueue? ControlQueue { get; set; }
    private Task? _keepAliveTask;

    // GH-6884. The response queue's node identity from the first pass, as AzureServiceBusTransport keeps its own (#5202)
    private string? _responseNode;

    public AmazonSqsTransport(string protocol) : base(protocol, "Amazon SQS", ["aws", "sqs"])
    {
        Queues = new LightweightCache<string, AmazonSqsQueue>(name => new AmazonSqsQueue(name, this));
        IdentifierDelimiter = "-";
    }

    public AmazonSqsTransport() : this("sqs")
    {

    }

    /// <summary>
    /// GH-4517: the SQS client is only built during host startup, so a null client has exactly two causes
    /// a user can act on. Name both instead of the bare "has not been initialized".
    /// </summary>
    internal static string NotInitializedMessage(Uri? endpointUri = null)
    {
        var target = endpointUri == null ? string.Empty : $" for endpoint '{endpointUri}'";
        return
            $"The Amazon SQS transport has not been initialized{target}. Either UseAmazonSqsTransport() was never called on WolverineOptions, or the Wolverine host has not been started yet -- the underlying IAmazonSQS client is created during host startup.";
    }

    public override Uri ResourceUri
    {
        get
        {
            // An explicitly set ServiceURL (e.g. LocalStack) wins
            if (Config.ServiceURL.IsNotEmpty())
            {
                return new Uri(Config.ServiceURL);
            }

            // Otherwise fall back to the configured region so that this purely
            // diagnostic Uri doesn't throw when only RegionEndpoint was set
            try
            {
                var region = Config.RegionEndpoint?.SystemName;
                if (region.IsNotEmpty())
                {
                    return new Uri($"https://sqs.{region}.amazonaws.com");
                }
            }
            catch (Exception)
            {
                // RegionEndpoint resolution can probe ambient configuration; ignore and
                // use the generic fallback below
            }

            return new Uri("sqs://amazon");
        }
    }

    internal AmazonSqsTransport(IAmazonSQS client) : this()
    {
        Client = client;
    }

    public override string? DescribeEndpoint()
    {
        // An explicit ServiceURL (e.g. LocalStack) is a plain endpoint URL; AWS credentials are supplied separately.
        if (Config.ServiceURL.IsNotEmpty()) return Config.ServiceURL;

        try
        {
            var region = Config.RegionEndpoint?.SystemName;
            if (region.IsNotEmpty()) return region;
        }
        catch (Exception)
        {
            // RegionEndpoint resolution can probe ambient configuration; ignore.
        }

        return null;
    }

    [DescribeAsConfigurationState]
    public Func<IWolverineRuntime, AWSCredentials>? CredentialSource { get; set; }

    [IgnoreDescription]
    public LightweightCache<string, AmazonSqsQueue> Queues { get; }

    /// <summary>
    /// Broker-per-tenant registrations (GH-3304). Each tenant owns a child transport pointed at its own SQS
    /// account/region/endpoint (and its own queue + QueueUrl cache); outbound is routed by
    /// <see cref="Envelope.TenantId"/> and inbound listeners stamp the tenant id.
    /// </summary>
    [IgnoreDescription]
    internal LightweightCache<string, AmazonSqsTenant> Tenants { get; } = new(name => new AmazonSqsTenant(name));

    [ChildDescription]
    public AmazonSQSConfig Config { get; } = new();

    internal IAmazonSQS? Client { get; set; }

    /// <summary>
    /// GH-5126: when set, <see cref="ConnectAsync"/> takes the SQS client from here (typically the application's
    /// IoC container, e.g. an <c>IAmazonSQS</c> registered by <c>AddAWSService&lt;IAmazonSQS&gt;()</c>) instead of
    /// building one from <see cref="Config"/> and <see cref="CredentialSource"/>. A client obtained this way is
    /// owned by whoever registered it, so Wolverine does not dispose it.
    /// </summary>
    internal Func<IWolverineRuntime, IAmazonSQS>? ClientSource { get; set; }

    private bool _clientIsExternallyOwned;

    public int LocalStackPort { get; set; }

    public bool UseLocalStackInDevelopment { get; set; }
    public bool DisableDeadLetterQueues { get; set; }

    /// <summary>
    /// The dead letter recovery settings when <c>EnableDeadLetterQueueRecovery()</c> is on, otherwise
    /// null. Queues read it to report
    /// <see cref="Wolverine.Configuration.DeadLetterStorageMode.NativeWithRecovery"/> when the recovery
    /// listener drains their dead letter queue. Each broker has its own: a named broker's recovery drains
    /// that broker's dead letter queues with its own SQS client (GH-6066).
    /// </summary>
    public AmazonSqsDeadLetterQueueRecoverySettings? DeadLetterQueueRecovery { get; internal set; }

    /// <summary>
    /// Transport-wide default dead-letter-queue name. Every <see cref="AmazonSqsQueue"/>
    /// that hasn't had an explicit per-listener override applied
    /// (via <c>ConfigureDeadLetterQueue</c> or <c>DisableDeadLetterQueueing</c>) reads
    /// its <see cref="AmazonSqsQueue.DeadLetterQueueName"/> through this property.
    /// Defaults to <see cref="DeadLetterQueueName"/> (<c>"wolverine-dead-letter-queue"</c>),
    /// matching the historical behaviour for hosts that don't opt in.
    ///
    /// Set via <c>AmazonSqsTransportConfiguration.DefaultDeadLetterQueueName(string)</c>
    /// at host bootstrap; also honoured by auto-provision (the default DLQ is provisioned
    /// once under whatever name resolves at that point). Per-listener overrides always
    /// win over this default; <c>DisableAllNativeDeadLetterQueues()</c> disables the
    /// whole DLQ surface regardless of what's configured here.
    /// </summary>
    private string? _defaultDeadLetterQueueName;

    public string? DefaultDeadLetterQueueName
    {
        // GH-4282: resolved on READ rather than assigned in the constructor, so a SystemQueuePrefix set at
        // any point during bootstrap reaches the default dead letter queue. An explicitly assigned name is
        // taken as given and is never prefixed.
        get => _defaultDeadLetterQueueName ?? PrefixSystemQueueName(DeadLetterQueueName);
        set => _defaultDeadLetterQueueName = value;
    }

    /// <summary>
    /// GH-4282. Optional prefix prepended to the names of the queues Wolverine creates for its own use --
    /// the response queue, the node control queue, and the default dead letter queue -- so that several
    /// unrelated applications can share one AWS account and region without colliding. Null or empty (the
    /// default) leaves those names exactly as they have always been.
    ///
    /// <para>Separate from <c>PrefixIdentifiers()</c>, which renames the APPLICATION queues and
    /// deliberately leaves the system queues alone. The two compose: this one only ever touches names
    /// Wolverine chooses for itself.</para>
    /// </summary>
    public string? SystemQueuePrefix { get; set; }

    /// <summary>
    /// GH-4282. Prepend <see cref="SystemQueuePrefix" /> to a Wolverine system queue name using the SQS
    /// identifier delimiter ('-'). Returns the name untouched when no prefix is configured, so the default
    /// naming is byte for byte what it was before the prefix existed. The result still goes through
    /// <see cref="SanitizeSqsName" /> at the call sites, which is what enforces the SQS character set.
    /// </summary>
    public string PrefixSystemQueueName(string name)
    {
        if (SystemQueuePrefix.IsEmpty()) return name;

        return $"{SystemQueuePrefix}{IdentifierDelimiter}{name}";
    }

    /// <summary>
    /// Is this transport connection allowed to build and use response and control queues
    /// for just this node? Default is false, requiring explicit opt-in.
    /// </summary>
    public bool SystemQueuesEnabled { get; set; }

    /// <summary>
    /// The hard limit Amazon SQS puts on a queue name. The <c>.fifo</c> suffix counts against it.
    /// </summary>
    public const int MaximumQueueNameLength = 80;

    private const string FifoSuffix = ".fifo";

    /// <summary>
    /// Coerce an identifier into something Amazon SQS will actually accept: "Can only include
    /// alphanumeric characters, hyphens, or underscores. 1 to 80 in length".
    ///
    /// Conventional routing derives queue names from message type names, so the raw input can carry
    /// characters SQS rejects (<c>Handle(Item[])</c>, generics, nested types) or simply run past 80
    /// characters once a prefix is applied. Either one fails <c>CreateQueue</c> with a 400, and
    /// because broker initialization provisions every queue together, one bad name takes down
    /// startup for every conventionally-routed host in the assembly. See GH-3763, and GH-3786 for
    /// the same defect on Azure Service Bus.
    ///
    /// This is a no-op for every name that works today: a name SQS rejects could never have been
    /// provisioned in the first place.
    /// </summary>
    public static string SanitizeSqsName(string identifier)
    {
        //AWS requires FIFO queues to have a `.fifo` suffix. Only a TRAILING `.fifo` is that suffix
        // (GH-5774); one anywhere else in the name, like My.App.FifoOrderPlaced, is sanitized as usual
        var suffix = string.Empty;
        var name = identifier;

        if (identifier.EndsWith(FifoSuffix, StringComparison.OrdinalIgnoreCase))
        {
            var suffixIndex = identifier.Length - FifoSuffix.Length;
            suffix = identifier[suffixIndex..];
            name = identifier[..suffixIndex];
        }

        return truncateToLimit(substituteIllegalCharacters(name), suffix);
    }

    private static string substituteIllegalCharacters(string name)
    {
        var characters = new char[name.Length];

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];

            // '.' has always mapped to the identifier separator, and plenty of existing queue names
            // depend on that exact spelling. Everything else illegal becomes '_' -- substituting
            // rather than stripping is what keeps Item[] separable from Item.
            characters[i] = c switch
            {
                '.' => Separator,
                '-' or '_' => c,
                _ => char.IsAsciiLetterOrDigit(c) ? c : '_'
            };
        }

        return new string(characters);
    }

    private static string truncateToLimit(string name, string suffix)
    {
        if (name.Length + suffix.Length <= MaximumQueueNameLength)
        {
            return name + suffix;
        }

        // Truncation alone would collide two long names that share a prefix, and conventionally
        // routed names are namespace-qualified type names, which very often do. Append a stable
        // digest of the full name so the result stays unique -- and stays the SAME across processes
        // and machines, which rules out string.GetHashCode() (randomized per process on .NET Core).
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name))).ToLowerInvariant()[..8];
        var budget = MaximumQueueNameLength - suffix.Length - digest.Length - 1;

        return string.Concat(name.AsSpan(0, budget), Separator.ToString(), digest, suffix);
    }

    public override string SanitizeIdentifier(string identifier)
    {
        return SanitizeSqsName(identifier);
    }

    protected override IEnumerable<Endpoint> explicitEndpoints()
    {
        return Queues;
    }

    protected override IEnumerable<AmazonSqsQueue> endpoints()
    {
        if (!DisableDeadLetterQueues)
        {
            var dlqNames = Queues.Where(x => x.IsListener).Select(x => x.DeadLetterQueueName).Where(x => x.IsNotEmpty()).Distinct().ToArray();
            foreach (var dlqName in dlqNames) Queues.FillDefault(dlqName!);
        }

        return Queues;
    }

    protected override AmazonSqsQueue findEndpointByUri(Uri uri)
    {
        if (uri.Scheme != Protocol)
        {
            throw new ArgumentOutOfRangeException(nameof(uri),
                $"Amazon SQS Uris must use the format '{Protocol}://{{queueName}}': {uri}");
        }
        return Queues.Where(x => x.Uri.OriginalString == uri.OriginalString).FirstOrDefault() ?? Queues[uri.OriginalString.Split("//")[1].TrimEnd('/')];
    }

    protected override void tryBuildSystemEndpoints(IWolverineRuntime runtime)
    {
        if (!SystemQueuesEnabled) return;

        // GH-6795. The serverless modes listen for nothing, so each cold start created a response queue nobody
        // consumed, left for the orphan clean-up, and stamped a reply-uri that pointed at it
        if (!SystemReplyEndpoint.ShouldBuild(runtime)) return;

        // Lowercase the name because Uri normalizes the host portion to lowercase,
        // and SQS queue names are case-sensitive. Without this, the sender creates
        // "wolverine-response-MyApp-123" but the receiver resolves the reply URI
        // to "wolverine-response-myapp-123" (lowercased by Uri), creating a different queue.
        // The per-node response queue must be unique to this running node. In Solo mode the assigned
        // node number is always 1 (#3188), and the service name is not unique per host, so multiple
        // Solo hosts (e.g. the request/reply compliance sender + receiver, or successive fixtures on
        // one broker) would share one response queue and cross-deliver each other's replies. Use the
        // always-unique UniqueNodeId in Solo; Balanced gets a unique AssignedNodeNumber via election.
        // See #3189.
        // GH-6884. Resource setup run before the host starts makes a first pass here, and AssignedNodeNumber can
        // change before the second pass at start up. The identity from the first pass is kept, so the runtime
        // listens to the response queue that setup provisioned instead of building a second one
        _responseNode ??= SystemReplyEndpoint.NodeIdentity(runtime);
        var responseName = SanitizeSqsName(
            PrefixSystemQueueName($"wolverine.response.{runtime.Options.ServiceName}.{_responseNode}"))
            .ToLowerInvariant();

        // GH-6883. This runs once per pass, and there are two when resource setup runs before the host starts.
        // Endpoint.Compile() applies the endpoint policies only once, so the defaults are given only to a queue
        // this method creates: assigning them again on the second pass undid a policy on the response queue
        var isNew = !Queues.Contains(responseName);
        var queue = Queues[responseName];
        if (isNew)
        {
            queue.Mode = EndpointMode.BufferedInMemory;
            queue.DeadLetterQueueName = null;
            queue.Configuration.Attributes ??= new Dictionary<string, string>();
            queue.Configuration.Attributes["MessageRetentionPeriod"] = "300";
        }

        queue.IsListener = true;
        queue.EndpointName = ResponseEndpointName;
        queue.IsUsedForReplies = true;
        queue.Role = EndpointRole.System;

        // A second pass added the same queue again, and the keep-alive loop tagged it twice per tick
        if (!SystemQueues.Contains(queue)) SystemQueues.Add(queue);
    }

    public override async ValueTask ConnectAsync(IWolverineRuntime runtime)
    {
        if (Client == null && ClientSource != null)
        {
            Client = ClientSource(runtime);
            _clientIsExternallyOwned = true;
        }

        Client ??= BuildClient(runtime);

        if (SystemQueuesEnabled)
        {
            await CleanupOrphanedSystemQueuesAsync(runtime);
            StartSystemQueueKeepAlive(runtime.DurabilitySettings.Cancellation, runtime);
        }

        // Broker-per-tenant (GH-3304): now that the parent connection is fully resolved, seed each tenant's child
        // transport from it and build the tenant's own SQS client. Clients are lightweight and the queues/QueueUrls
        // are resolved lazily per tenant, so there's no live connection to open here — but when AutoProvision is on
        // we create the shared queue topology on every tenant account, since each is a separate broker.
        if (Tenants.Any())
        {
            foreach (var tenant in Tenants)
            {
                tenant.Compile(this, runtime);
            }

            if (AutoProvision)
            {
                await provisionTenantQueuesAsync(runtime);
            }
        }
    }

    // Create the shared application queues (and their dead letter queues) on each tenant's own account. Mirrors
    // what the default connection provisions lazily via AmazonSqsQueue.InitializeAsync, but runs against the
    // tenant client so a tenant's listener has its queue ready before it starts polling (GH-3304).
    private async Task provisionTenantQueuesAsync(IWolverineRuntime runtime)
    {
        var logger = runtime.LoggerFactory.CreateLogger<AmazonSqsTransport>();

        var applicationQueues = Queues
            .Where(x => x.Role == EndpointRole.Application)
            .ToArray();

        foreach (var tenant in Tenants)
        {
            foreach (var queue in applicationQueues)
            {
                try
                {
                    var tenantQueue = queue.BuildTenantSibling(tenant);
                    await tenantQueue.SetupAsync(tenant.Transport.Client!);

                    if (tenantQueue.DeadLetterQueueName.IsNotEmpty() && !DisableDeadLetterQueues)
                    {
                        // GH-6073: when this broker's dead letter queue is itself one of the queues provisioned here,
                        // its tenant twin is provisioned by this loop too, so create the dead letter queue as that
                        // twin. Created bare, it got other attributes than the twin, whichever came second failed on
                        // the tenant account, and the tenant's listener could never dead letter
                        var deadLetterQueueName = tenantQueue.DeadLetterQueueName!;
                        var deadLetterQueue = applicationQueues.FirstOrDefault(x => x.QueueName == deadLetterQueueName);
                        var tenantDeadLetterQueue = deadLetterQueue == null
                            ? tenant.Transport.Queues[deadLetterQueueName]
                            : deadLetterQueue.BuildTenantSibling(tenant);

                        await tenantDeadLetterQueue.SetupAsync(tenant.Transport.Client!);
                    }
                }
                catch (Exception e)
                {
                    logger.LogWarning(e,
                        "Error while provisioning queue {Queue} for tenant {TenantId}", queue.QueueName,
                        tenant.TenantId);
                }
            }
        }
    }

    public override WolverineTransportHealthCheck BuildHealthCheck(IWolverineRuntime runtime)
    {
        return new SqsHealthCheck(this, runtime.LoggerFactory.CreateLogger<SqsHealthCheck>(),
            runtime.DurabilitySettings.Clock);
    }

    internal async Task CleanupOrphanedSystemQueuesAsync(IWolverineRuntime runtime)
    {
        var logger = runtime.LoggerFactory.CreateLogger<AmazonSqsTransport>();
        var prefixes = new[] { "wolverine-response-", "wolverine-control-" };

        foreach (var prefix in prefixes)
        {
            try
            {
                var response = await Client!.ListQueuesAsync(new ListQueuesRequest { QueueNamePrefix = prefix });

                foreach (var queueUrl in response.QueueUrls)
                {
                    try
                    {
                        var tags = await Client.ListQueueTagsAsync(new ListQueueTagsRequest { QueueUrl = queueUrl });

                        if (tags.Tags.TryGetValue(LastActiveTagKey, out var lastActiveStr)
                            && DateTimeOffset.TryParse(lastActiveStr, out var lastActive))
                        {
                            // wall clock: the tag was written by another process on its own real clock
                            if (DateTimeOffset.UtcNow - lastActive > OrphanThreshold)
                            {
                                await Client.DeleteQueueAsync(new DeleteQueueRequest(queueUrl));
                                logger.LogInformation("Deleted orphaned Wolverine system queue {QueueUrl}", queueUrl);
                            }
                        }
                        else
                        {
                            // No valid tag — consider it orphaned
                            await Client.DeleteQueueAsync(new DeleteQueueRequest(queueUrl));
                            logger.LogInformation("Deleted untagged Wolverine system queue {QueueUrl}", queueUrl);
                        }
                    }
                    catch (Exception e)
                    {
                        logger.LogWarning(e, "Error checking orphaned queue {QueueUrl}", queueUrl);
                    }
                }
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Error listing queues with prefix {Prefix}", prefix);
            }
        }
    }

    internal async Task TagSystemQueueAsync(string queueUrl)
    {
        await Client!.TagQueueAsync(new TagQueueRequest
        {
            QueueUrl = queueUrl,
            Tags = new Dictionary<string, string>
            {
                // wall clock: other processes' orphan sweeps read this tag against their own real clocks
                [LastActiveTagKey] = DateTime.UtcNow.ToString("o")
            }
        });
    }

    internal void StartSystemQueueKeepAlive(CancellationToken cancellation, IWolverineRuntime runtime)
    {
        if (_keepAliveTask != null) return;

        var logger = runtime.LoggerFactory.CreateLogger<AmazonSqsTransport>();

        _keepAliveTask = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(KeepAliveInterval);
            while (await timer.WaitForNextTickAsync(cancellation))
            {
                // GH-6927. A Balanced node with an SQS control queue connects, and so starts this loop, before it
                // registers and before tryBuildSystemEndpoints adds the response queue, so iterate a copy
                foreach (var queue in SystemQueues.ToArray())
                {
                    if (queue.QueueUrl.IsNotEmpty())
                    {
                        try
                        {
                            await TagSystemQueueAsync(queue.QueueUrl!);
                        }
                        catch (Exception e)
                        {
                            logger.LogWarning(e, "Error refreshing keep-alive tag for system queue {QueueName}", queue.QueueName);
                        }
                    }
                }
            }
        }, cancellation);
    }

    public override IEnumerable<PropertyColumn> DiagnosticColumns()
    {
        yield return new PropertyColumn("Queue Name", "name");
        yield return new PropertyColumn("Messages", nameof(GetQueueAttributesResponse.ApproximateNumberOfMessages),
            Justify.Right);
        yield return new PropertyColumn("Delayed",
            nameof(GetQueueAttributesResponse.ApproximateNumberOfMessagesDelayed), Justify.Right);
        yield return new PropertyColumn("Not Visible",
            nameof(GetQueueAttributesResponse.ApproximateNumberOfMessagesNotVisible), Justify.Right);
    }

    public IAmazonSQS BuildClient(IWolverineRuntime runtime)
    {
        if (CredentialSource == null)
        {
            return new AmazonSQSClient(Config);
        }

        var credentials = CredentialSource(runtime);
        return new AmazonSQSClient(credentials, Config);
    }

    internal AmazonSqsQueue EndpointForQueue(string queueName)
    {
        return Queues[queueName];
    }

    internal void ConnectToLocalStack(int port = 4566)
    {
        CredentialSource = _ => new BasicAWSCredentials("ignore", "ignore");
        Config.ServiceURL = $"http://localhost:{port}";
    }

    /// <summary>
    /// GH-5126: apply the value of a named connection string. The Aspire hosting integrations for local AWS
    /// emulators (LocalStack's <c>AddLocalStack</c>, the CommunityToolkit's <c>AddFlociAws</c>) put the emulator's
    /// service URL (e.g. <c>http://localhost:4566</c>) at <c>ConnectionStrings:{name}</c>, so the value is the
    /// <see cref="ClientConfig.ServiceURL"/>. Unless credentials were configured explicitly, the same placeholder
    /// credentials <see cref="ConnectToLocalStack"/> uses are applied, as an emulator does not validate them.
    /// </summary>
    internal void ApplyNamedServiceUrl(string connectionStringName, string value)
    {
        Config.ServiceURL = ParseNamedServiceUrl("Amazon SQS", connectionStringName, value);
        CredentialSource ??= _ => new BasicAWSCredentials("ignore", "ignore");
    }

    internal static string ParseNamedServiceUrl(string kind, string connectionStringName, string value)
    {
        var trimmed = value.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return trimmed;
        }

        throw new InvalidOperationException(
            $"The connection string named '{connectionStringName}' for the {kind} transport must be an absolute http(s) service URL such as 'http://localhost:4566', which is what the Aspire LocalStack and Floci integrations supply.");
    }

    public string ServerHost => Config.ServiceURL?.ToUri().Host!;

    public ValueTask DisposeAsync()
    {
        // GH-5126: a client taken from the container belongs to the container
        if (!_clientIsExternallyOwned)
        {
            Client?.Dispose();
        }

        // Broker-per-tenant (GH-3304): each tenant owns its own SQS client through its child transport; dispose them.
        foreach (var tenant in Tenants)
        {
            tenant.Transport.Client?.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}