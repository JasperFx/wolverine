using Alba;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Tracking;
using WolverineWebApi;
using WolverineWebApi.TestSupport;

namespace Wolverine.Http.Tests;

// GH-6283: ?validateOnly=true runs the checks and stops before the endpoint
public class validate_only_requests_6283 : IntegrationContext
{
    public validate_only_requests_6283(AppFixture fixture) : base(fixture)
    {
    }

    private async Task<VersionedNote> storeNoteAsync()
    {
        var note = new VersionedNote { Id = Guid.NewGuid().ToString(), Text = "first", Version = 1 };
        await using var session = Store.LightweightSession();
        session.Store(note);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return note;
    }

    private async Task<VersionedNote> loadNoteAsync(string id)
    {
        await using var session = Store.QuerySession();
        return (await session.LoadAsync<VersionedNote>(id, TestContext.Current.CancellationToken))!;
    }

    #region sample_testing_validate_only_request
    [Fact]
    public async Task a_valid_request_is_an_empty_204_and_changes_nothing()
    {
        var note = await storeNoteAsync();

        var (tracked, result) = await TrackedHttpCall(x =>
        {
            x.Post.Json(new RenameNote("second")).ToUrl($"/validate-only/notes/{note.Id}").QueryString("validateOnly", "true");
            x.StatusCodeShouldBe(204);
        });

        (await result.ReadAsTextAsync()).ShouldBeEmpty();

        // Not committed, and the outbox was not flushed
        (await loadNoteAsync(note.Id)).Text.ShouldBe("first");
        tracked.Sent.MessagesOf<NoteRenamed>().ShouldBeEmpty();
    }
    #endregion

    [Fact]
    public async Task the_real_request_still_does_the_work()
    {
        var note = await storeNoteAsync();

        var (tracked, _) = await TrackedHttpCall(x =>
        {
            x.Post.Json(new RenameNote("second")).ToUrl($"/validate-only/notes/{note.Id}").QueryString("validateOnly", "false");
            x.StatusCodeShouldBeOk();
        });

        (await loadNoteAsync(note.Id)).Text.ShouldBe("second");
        tracked.Sent.SingleMessage<NoteRenamed>().Text.ShouldBe("second");
    }

    [Fact]
    public async Task a_validation_failure_is_the_same_problem_the_real_request_gets()
    {
        var note = await storeNoteAsync();

        var real = await Scenario(x =>
        {
            x.Post.Json(new RenameNote("")).ToUrl($"/validate-only/notes/{note.Id}");
            x.StatusCodeShouldBe(400);
            x.ContentTypeShouldBe("application/problem+json");
        });

        var checkOnly = await Scenario(x =>
        {
            x.Post.Json(new RenameNote("")).ToUrl($"/validate-only/notes/{note.Id}").QueryString("validateOnly", "true");
            x.StatusCodeShouldBe(400);
            x.ContentTypeShouldBe("application/problem+json");
        });

        (await checkOnly.ReadAsTextAsync()).ShouldBe(await real.ReadAsTextAsync());
    }

    [Fact]
    public async Task a_refusal_from_validate_is_returned()
    {
        var note = await storeNoteAsync();

        await Scenario(x =>
        {
            x.Post.Json(new RenameNote("first")).ToUrl($"/validate-only/notes/{note.Id}").QueryString("validateOnly", "true");
            x.StatusCodeShouldBe(409);
        });
    }

    [Fact]
    public async Task a_missing_entity_is_the_same_404()
    {
        await Scenario(x =>
        {
            x.Post.Json(new RenameNote("second")).ToUrl($"/validate-only/notes/{Guid.NewGuid()}").QueryString("validateOnly", "true");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task a_value_that_is_not_a_boolean_is_a_400()
    {
        var note = await storeNoteAsync();

        await Scenario(x =>
        {
            x.Post.Json(new RenameNote("second")).ToUrl($"/validate-only/notes/{note.Id}").QueryString("validateOnly", "maybe");
            x.StatusCodeShouldBe(400);
            x.ContentTypeShouldBe("application/problem+json");
        });

        (await loadNoteAsync(note.Id)).Text.ShouldBe("first");
    }

    [Fact]
    public void openapi_describes_the_flag_and_the_204()
    {
        EndpointFor("/validate-only/notes/{id}").Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>()
            .ShouldContain(x => x.StatusCode == 204);

        var (_, operation) = FindOpenApiDocument(OperationType.Post, "/validate-only/notes/{id}");
        operation.Parameters!.ShouldContain(x =>
            x.Name == "validateOnly" && x.In == ParameterLocation.Query && !x.Required);
        operation.Responses!.Keys.ShouldContain("204");
    }

    [Fact]
    public void endpoints_that_did_not_opt_in_do_not_describe_the_flag()
    {
        var (_, operation) = FindOpenApiDocument(OperationType.Put, "/conditional/notes/{id}");
        (operation.Parameters ?? []).ShouldNotContain(x => x.Name == "validateOnly");
    }
}

// The application wide switch, Before methods, deduplication and the startup failures
public class validate_only_requests_globally_6283
{
    private static async Task<IAlbaHost> startHostAsync(Type endpointType, bool onAllEndpoints)
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(validate_only_requests_globally_6283).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
        });

        builder.Services.AddWolverineHttp();

        return await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the endpoint under test", t => t != endpointType);
                q.Includes.WithCondition("The endpoint under test", t => t == endpointType);
            });

            if (onAllEndpoints)
            {
                #region sample_validate_only_on_all_endpoints
                // Every endpoint takes ?validateOnly=true, except those with a Before
                // method or deduplication, which answer it with a 400
                opts.ValidateOnlyRequests = true;
                #endregion
            }
        }));
    }

    [Fact]
    public async Task off_by_default_so_the_flag_is_ignored()
    {
        ValidateOnlyCounters.Reset();
        await using var host = await startHostAsync(typeof(PlainValidateOnlyEndpoints), false);

        await host.Scenario(x =>
        {
            x.Post.Json(new ValidateOnlyCommand("one")).ToUrl("/global-validate-only/plain").QueryString("validateOnly", "true");
            x.StatusCodeShouldBeOk();
        });

        ValidateOnlyCounters.Handled.ShouldBe(1);
    }

    [Fact]
    public async Task the_global_switch_turns_it_on()
    {
        ValidateOnlyCounters.Reset();
        await using var host = await startHostAsync(typeof(PlainValidateOnlyEndpoints), true);

        await host.Scenario(x =>
        {
            x.Post.Json(new ValidateOnlyCommand("one")).ToUrl("/global-validate-only/plain").QueryString("validateOnly", "true");
            x.StatusCodeShouldBe(204);
        });

        ValidateOnlyCounters.Validated.ShouldBe(1);
        ValidateOnlyCounters.Handled.ShouldBe(0);

        await host.Scenario(x =>
        {
            x.Post.Json(new ValidateOnlyCommand("one")).ToUrl("/global-validate-only/plain");
            x.StatusCodeShouldBeOk();
        });

        ValidateOnlyCounters.Handled.ShouldBe(1);
    }

    [Fact]
    public async Task an_endpoint_can_opt_out_of_the_global_switch()
    {
        ValidateOnlyCounters.Reset();
        await using var host = await startHostAsync(typeof(OptedOutValidateOnlyEndpoints), true);

        await host.Scenario(x =>
        {
            x.Post.Json(new ValidateOnlyCommand("one")).ToUrl("/global-validate-only/opted-out").QueryString("validateOnly", "true");
            x.StatusCodeShouldBeOk();
        });

        ValidateOnlyCounters.Handled.ShouldBe(1);
    }

    [Fact]
    public async Task an_endpoint_with_a_before_method_refuses_under_the_global_switch()
    {
        ValidateOnlyCounters.Reset();
        await using var host = await startHostAsync(typeof(BeforeValidateOnlyEndpoints), true);

        var result = await host.Scenario(x =>
        {
            x.Post.Json(new ValidateOnlyCommand("one")).ToUrl("/global-validate-only/before").QueryString("validateOnly", "true");
            x.StatusCodeShouldBe(400);
            x.ContentTypeShouldBe("application/problem+json");
        });

        (await result.ReadAsJsonAsync<ProblemDetails>())!.Detail.ShouldBe(
            "This endpoint does not take validate-only requests.");

        // Refused before anything ran
        ValidateOnlyCounters.Before.ShouldBe(0);
        ValidateOnlyCounters.Handled.ShouldBe(0);
    }

    [Fact]
    public async Task an_endpoint_with_a_before_method_can_opt_in_explicitly()
    {
        ValidateOnlyCounters.Reset();
        await using var host = await startHostAsync(typeof(BeforeOptedInValidateOnlyEndpoints), false);

        await host.Scenario(x =>
        {
            x.Post.Json(new ValidateOnlyCommand("one")).ToUrl("/global-validate-only/before-opted-in").QueryString("validateOnly", "true");
            x.StatusCodeShouldBe(204);
        });

        ValidateOnlyCounters.Before.ShouldBe(1);
        ValidateOnlyCounters.Handled.ShouldBe(0);
    }

    [Fact]
    public async Task an_explicit_attribute_on_an_endpoint_with_a_before_method_fails_at_startup()
    {
        var ex = await Should.ThrowAsync<Exception>(async () =>
        {
            await using var host = await startHostAsync(typeof(BeforeExplicitValidateOnlyEndpoints), false);
        });

        var message = ex.ToString();
        message.ShouldContain("asks for validate-only requests");
        message.ShouldContain("Before");
        message.ShouldContain("IncludeBeforeMethods = true");
    }

    [Fact]
    public async Task the_chain_setting_works_from_a_configure_method()
    {
        ValidateOnlyCounters.Reset();
        await using var host = await startHostAsync(typeof(ConfiguredValidateOnlyEndpoints), false);

        await host.Scenario(x =>
        {
            x.Post.Json(new ValidateOnlyCommand("one")).ToUrl("/global-validate-only/configured").QueryString("validateOnly", "true");
            x.StatusCodeShouldBe(204);
        });

        ValidateOnlyCounters.Handled.ShouldBe(0);
    }
}

public record ValidateOnlyCommand(string Name);

public static class ValidateOnlyCounters
{
    public static int Validated;
    public static int Before;
    public static int Handled;

    public static void Reset()
    {
        Validated = 0;
        Before = 0;
        Handled = 0;
    }
}

[WolverineIgnore]
public static class PlainValidateOnlyEndpoints
{
    public static void Validate(ValidateOnlyCommand command) => ValidateOnlyCounters.Validated++;

    [WolverinePost("/global-validate-only/plain")]
    public static string Post(ValidateOnlyCommand command)
    {
        ValidateOnlyCounters.Handled++;
        return "done";
    }
}

[WolverineIgnore]
[ValidateOnly(Disabled = true)]
public static class OptedOutValidateOnlyEndpoints
{
    [WolverinePost("/global-validate-only/opted-out")]
    public static string Post(ValidateOnlyCommand command)
    {
        ValidateOnlyCounters.Handled++;
        return "done";
    }
}

[WolverineIgnore]
public static class BeforeValidateOnlyEndpoints
{
    public static void Before(ValidateOnlyCommand command) => ValidateOnlyCounters.Before++;

    [WolverinePost("/global-validate-only/before")]
    public static string Post(ValidateOnlyCommand command)
    {
        ValidateOnlyCounters.Handled++;
        return "done";
    }
}

#region sample_validate_only_with_before_methods
[WolverineIgnore]
public static class BeforeOptedInValidateOnlyEndpoints
{
    // Wolverine can't tell whether a Before method changes something, so the
    // endpoint has to say that it doesn't
    public static void Before(ValidateOnlyCommand command) => ValidateOnlyCounters.Before++;

    [ValidateOnly(IncludeBeforeMethods = true)]
    [WolverinePost("/global-validate-only/before-opted-in")]
    public static string Post(ValidateOnlyCommand command)
    {
        ValidateOnlyCounters.Handled++;
        return "done";
    }
}
#endregion

[WolverineIgnore]
public static class BeforeExplicitValidateOnlyEndpoints
{
    public static void Before(ValidateOnlyCommand command) => ValidateOnlyCounters.Before++;

    [ValidateOnly]
    [WolverinePost("/global-validate-only/before-explicit")]
    public static string Post(ValidateOnlyCommand command) => "done";
}

[WolverineIgnore]
public static class ConfiguredValidateOnlyEndpoints
{
    public static void Configure(HttpChain chain) => chain.ValidateOnly = ValidateOnlyMode.On;

    [WolverinePost("/global-validate-only/configured")]
    public static string Post(ValidateOnlyCommand command)
    {
        ValidateOnlyCounters.Handled++;
        return "done";
    }
}
