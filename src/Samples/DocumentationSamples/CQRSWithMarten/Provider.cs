using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Http;
using Wolverine.Persistence;

namespace TeleHealth.Providers;

// Reference data: a plain Marten document, not event sourced
public class Provider
{
    public Guid Id { get; set; }
    public string FirstName { get; set; } = null!;
    public string LastName { get; set; } = null!;
}

public record AddProvider(string FirstName, string LastName);

public static class AddProviderEndpoint
{
    [WolverinePost("/providers")]
    public static (CreationResponse<Guid>, IStorageAction<Provider>) Post(AddProvider command)
    {
        var provider = new Provider { Id = Guid.CreateVersion7(), FirstName = command.FirstName, LastName = command.LastName };
        return (new CreationResponse<Guid>($"/providers/{provider.Id}", provider.Id), Storage.Insert(provider));
    }
}
