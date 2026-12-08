using Microsoft.Kiota.Abstractions.Authentication;
using Microsoft.Kiota.Bundle;

namespace OrdersApi.Client;

public static class OrdersClientFactory
{
    #region sample_creating_the_generated_client
    public static OrdersClient Create(HttpClient httpClient)
    {
        // The request adapter does the HTTP work for every request builder of the generated client. This API has
        // no authentication; for one that does, pass an IAuthenticationProvider instead
        var adapter = new DefaultRequestAdapter(new AnonymousAuthenticationProvider(), httpClient: httpClient)
        {
            // The OpenAPI document names no server, so the base address comes from here
            BaseUrl = httpClient.BaseAddress?.ToString().TrimEnd('/')
        };

        return new OrdersClient(adapter);
    }
    #endregion
}
