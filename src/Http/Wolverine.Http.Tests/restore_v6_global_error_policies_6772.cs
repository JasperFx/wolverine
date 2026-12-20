using System.Collections.Concurrent;
using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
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

    [Fact]
    public async Task a_global_retry_rule_retries_an_http_request_by_default()
    {
        await using var host = await startHostAsync(endpoints: [typeof(TimingOutGh6772Endpoint)],
            globalRetries: true);

        var id = Guid.NewGuid().ToString();
        (await escapes(host, id)).ShouldContain(nameof(TimeoutException));

        // The first attempt and the three retries of the global rule
        TimingOutGh6772Endpoint.Attempts(id).ShouldBe(4);
    }

    [Fact]
    public async Task restoring_the_v6_defaults_runs_an_http_request_once_whatever_the_global_retry_rules()
    {
        await using var host = await startHostAsync(restoreV6Defaults: true,
            endpoints: [typeof(TimingOutGh6772Endpoint)], globalRetries: true);

        var id = Guid.NewGuid().ToString();
        (await escapes(host, id)).ShouldContain(nameof(TimeoutException));

        TimingOutGh6772Endpoint.Attempts(id).ShouldBe(1);
    }

    /// <summary>The exception escaped the endpoint: the test server either answers 500 or throws it</summary>
    private static async Task<string> escapes(IAlbaHost host, string id)
    {
        try
        {
            var result = await host.Scenario(x =>
            {
                x.Post.Url($"/gh-6772/timeout/{id}");
                x.StatusCodeShouldBe(500);
            });

            return await result.ReadAsTextAsync();
        }
        catch (Exception e)
        {
            return e.ToString();
        }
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
        Action<WolverineHttpOptions>? configure = null, Type[]? endpoints = null, bool globalRetries = false)
    {
        endpoints ??= [];

        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            if (restoreV6Defaults)
            {
                opts.RestoreV6Defaults();
            }

            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(restore_v6_global_error_policies_6772).Assembly;
            opts.Discovery.DisableConventionalDiscovery();

            if (globalRetries)
            {
                // An application-wide rule, written for message handlers
                opts.Policies.OnException<TimeoutException>().RetryTimes(3);
            }
        });

        builder.Services.AddWolverineHttp();

        return await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            configure?.Invoke(opts);

            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not an endpoint under test", t => !endpoints.Contains(t));
                q.Includes.WithCondition("The endpoints under test", t => endpoints.Contains(t));
            });
        }));
    }
}

// [WolverineIgnore]d so other hosts scanning this assembly never build it; the tests above opt it back in
[WolverineIgnore]
public static class TimingOutGh6772Endpoint
{
    private static readonly ConcurrentDictionary<string, int> _attempts = new();

    public static int Attempts(string id) => _attempts.GetValueOrDefault(id);

    [WolverinePost("/gh-6772/timeout/{id}")]
    public static string Post(string id)
    {
        _attempts.AddOrUpdate(id, 1, (_, count) => count + 1);
        throw new TimeoutException($"Timed out on attempt {Attempts(id)}");
    }
}
