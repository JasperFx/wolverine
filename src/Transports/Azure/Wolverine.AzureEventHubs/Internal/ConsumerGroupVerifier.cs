using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Azure.Core;
using JasperFx.Core;
using Microsoft.Extensions.Logging;

namespace Wolverine.AzureEventHubs.Internal;

/// <summary>
/// Looks consumer groups up in Azure Resource Manager. Nothing else can: Event Hubs lets a consumer read through a group
/// that was never created
/// </summary>
internal sealed class ConsumerGroupVerifier
{
    internal static readonly Uri DefaultManagementEndpoint = new("https://management.azure.com");
    private const string ApiVersion = "2024-01-01";
    private static readonly TimeSpan _timeout = 15.Seconds();

    private readonly string _subscriptionId;
    private readonly string _resourceGroup;
    private readonly Uri _managementEndpoint;

    public ConsumerGroupVerifier(string subscriptionId, string resourceGroup, Uri? managementEndpoint)
    {
        _subscriptionId = subscriptionId;
        _resourceGroup = resourceGroup;
        _managementEndpoint = managementEndpoint ?? DefaultManagementEndpoint;
    }

    /// <summary>
    /// Test seam for the HTTP calls
    /// </summary>
    internal Func<HttpMessageHandler> HandlerSource { get; set; } = () => new HttpClientHandler();

    /// <summary>
    /// Throws when the group is known to be missing or may not be looked up. When Azure Resource Manager cannot answer,
    /// only logs it: Event Hubs does not depend on it, and neither should starting this application
    /// </summary>
    public async Task VerifyAsync(AzureEventHub hub, ILogger logger, CancellationToken token = default)
    {
        var credential = hub.Parent.TokenCredential ?? throw new InvalidOperationException(
            "VerifyConsumerGroups() needs a TokenCredential, because Azure Resource Manager accepts neither connection strings nor keys");

        var group = hub.EffectiveConsumerGroup;
        var name = $"consumer group '{group}' of event hub '{hub.HubName}'";

        HttpStatusCode status;
        string? error;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(_timeout);

            var accessToken = await credential.GetTokenAsync(
                new TokenRequestContext([new Uri(_managementEndpoint, ".default").ToString()]), timeout.Token);

            using var client = new HttpClient(HandlerSource());
            using var request = new HttpRequestMessage(HttpMethod.Get, uriFor(hub, group));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken.Token);

            using var response = await client.SendAsync(request, timeout.Token);
            if (response.IsSuccessStatusCode) return;

            status = response.StatusCode;
            error = describe(await response.Content.ReadAsStringAsync(timeout.Token));
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            logger.LogWarning(e, "Could not verify {ConsumerGroup}, so it may not exist", name);
            return;
        }

        switch (status)
        {
            case HttpStatusCode.NotFound:
                throw new InvalidOperationException(
                    $"Azure has no {name} in namespace '{hub.Parent.FullyQualifiedNamespace}', resource group '{_resourceGroup}'. Create the group, or correct the names. {error}");

            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                throw new InvalidOperationException(
                    $"Not allowed to look up {name}. VerifyConsumerGroups() needs the right to read it in Azure Resource Manager, which the role Azure Event Hubs Data Receiver includes. {error}");

            default:
                logger.LogWarning("Could not verify {ConsumerGroup}, so it may not exist. Azure Resource Manager answered {Status}: {Error}",
                    name, (int)status, error);
                return;
        }
    }

    private Uri uriFor(AzureEventHub hub, string group)
    {
        var namespaceName = hub.Parent.FullyQualifiedNamespace!.Split('.')[0];

        return new Uri(_managementEndpoint,
            $"/subscriptions/{Uri.EscapeDataString(_subscriptionId)}/resourceGroups/{Uri.EscapeDataString(_resourceGroup)}/providers/Microsoft.EventHub/namespaces/{Uri.EscapeDataString(namespaceName)}/eventhubs/{Uri.EscapeDataString(hub.HubName)}/consumergroups/{Uri.EscapeDataString(group)}?api-version={ApiVersion}");
    }

    // {"error":{"code":"...","message":"..."}}. The message says which part of the path was not found
    private static string? describe(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.GetProperty("error").GetProperty("message").GetString();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
