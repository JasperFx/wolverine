using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Wolverine.Http.Tests;

/// <summary>
/// GH-6772. <see cref="WolverineHttpOptions.ApplyGlobalErrorPolicies"/> flipped to true in 7.2 (GH-6575), so
/// <see cref="WolverineOptions.RestoreV6Defaults"/> has to put the 6.x value, false, back, while an explicit
/// setting still wins. Read from the settled options, beside the other flips in <c>restore_v6_http_defaults</c>.
/// </summary>
public class restore_v6_global_error_policies_6772
{
    [Fact]
    public async Task global_error_policies_apply_to_http_endpoints_by_default()
    {
        await using var host = await startHostAsync();

        applied(host).ShouldBeTrue();
    }

    [Fact]
    public async Task restoring_the_v6_defaults_stops_applying_the_global_error_policies()
    {
        await using var host = await startHostAsync(restoreV6Defaults: true);

        applied(host).ShouldBeFalse();
    }

    [Fact]
    public async Task an_explicit_true_wins_over_restoring_the_v6_defaults()
    {
        await using var host = await startHostAsync(restoreV6Defaults: true,
            configure: opts => opts.ApplyGlobalErrorPolicies = true);

        applied(host).ShouldBeTrue();
    }

    [Fact]
    public async Task an_explicit_false_turns_the_default_off()
    {
        await using var host = await startHostAsync(configure: opts => opts.ApplyGlobalErrorPolicies = false);

        applied(host).ShouldBeFalse();
    }

    private static bool applied(IAlbaHost host)
    {
        var options = host.Services.GetRequiredService<WolverineHttpOptions>();
        var settled = options.ApplyGlobalErrorPolicies;

        // The graph copies the setting when it discovers the endpoints; both must agree
        options.Endpoints!.ShouldNotBeNull();
        settled.ShouldBe(options.Endpoints!.ApplyGlobalErrorPolicies);
        return settled;
    }

    private static async Task<IAlbaHost> startHostAsync(bool restoreV6Defaults = false,
        Action<WolverineHttpOptions>? configure = null)
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            if (restoreV6Defaults)
            {
                opts.RestoreV6Defaults();
            }

            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.Discovery.DisableConventionalDiscovery();
        });

        builder.Services.AddWolverineHttp();

        return await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            configure?.Invoke(opts);

            opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("No endpoints needed", _ => true));
        }));
    }
}
