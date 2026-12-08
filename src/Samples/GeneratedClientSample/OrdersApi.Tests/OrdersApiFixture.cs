using Alba;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using OrdersApi.Client;

namespace GeneratedClientTests;

/// <summary>OrdersApi in an Alba host, and the generated client calling it over the host's in-memory server</summary>
public class OrdersApiFixture : IAsyncLifetime
{
    public IAlbaHost Host { get; private set; } = null!;
    public OrdersClient Client { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        // Development: the in-memory prototyping store refuses to run in Production
        Host = await AlbaHost.For<Program>(x => x.UseEnvironment(Environments.Development));

        #region sample_generated_client_against_alba
        // The generated client sends its requests through the Alba host's in-memory TestServer
        Client = OrdersClientFactory.Create(Host.Server.CreateClient());
        #endregion
    }

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}
