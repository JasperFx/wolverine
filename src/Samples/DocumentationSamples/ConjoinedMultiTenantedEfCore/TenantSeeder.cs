using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using JasperFx.MultiTenancy;

namespace ConjoinedMultiTenantedEfCore.Tenants;

// Purely for demo convenience: register our two fictional tenants in the
// wolverine_tenants registry at startup so the sample is immediately usable.
// AddTenantAsync is an upsert, so restarting the application is harmless.
//
// This hosted service is registered *after* AddResourceSetupOnStartup() in
// Program.cs, so the registry table is guaranteed to exist by the time it runs
public class TenantSeeder(IDynamicTenantSource<string> tenants, ILogger<TenantSeeder> logger) : IHostedService
{
    public static readonly string[] Tenants = ["acme", "initech"];

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var tenant in Tenants)
        {
            await tenants.AddTenantAsync(tenant, cancellationToken);
        }

        logger.LogInformation("Seeded conjoined tenants {Tenants}", string.Join(", ", Tenants));
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
