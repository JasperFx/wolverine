using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Http.Tests.OperationStatus;

namespace Wolverine.Http.Tests;

// GH-6631: Wolverine.HTTP refuses a bad endpoint or configuration at startup with a specific exception type, each an
// InvalidOperationException so that a catch written for the plain type keeps working. These are the refusals no other
// test pinned. The endpoints are [WolverineIgnore] so the shared application host never discovers them.
public class startup_exception_types_6631
{
    public static TheoryData<Type> ExceptionTypes =>
    [
        typeof(InvalidHttpBindingException),
        typeof(InvalidHttpEndpointException),
        typeof(InvalidUnionResponseException),
        typeof(InvalidOperationStatusEndpointException),
        typeof(InvalidHttpDeduplicationException),
        typeof(InvalidApiVersioningException),
        typeof(InvalidWolverineHttpConfigurationException)
    ];

    [Theory]
    [MemberData(nameof(ExceptionTypes))]
    public void each_type_is_an_invalid_operation_exception_with_a_help_link(Type exceptionType)
    {
        var ex = (Exception)Activator.CreateInstance(exceptionType, "Something is wrong")!;

        ex.ShouldBeAssignableTo<InvalidOperationException>();
        ex.HelpLink.ShouldNotBeNull();
        ex.Message.ShouldStartWith("Something is wrong");
        ex.Message.ShouldEndWith("See " + ex.HelpLink);
    }

    [Fact]
    public void the_error_policy_exception_links_to_its_page_6634()
    {
        // GH-6634. Not an InvalidOperationException: it was new in 7.2 and derives from Exception
        var ex = new InvalidHttpErrorPolicyException("Something is wrong");

        ex.HelpLink.ShouldBe(WolverineErrorReference.For("invalid-http-error-policy-exception"));
        ex.Message.ShouldStartWith("Something is wrong");
        ex.Message.ShouldEndWith("See " + ex.HelpLink);
    }

    [Fact]
    public void a_named_route_argument_that_is_not_in_the_route()
    {
        var ex = Should.Throw<InvalidHttpBindingException>(() =>
            HttpChain.ChainFor<MissingRouteArgumentEndpoint>(x => x.Get(0)));

        ex.Message.ShouldContain("Unable to find a route argument 'nope'");
    }

    [Fact]
    public void a_route_argument_on_an_as_parameters_member_that_is_not_in_the_route()
    {
        var ex = Should.Throw<InvalidHttpBindingException>(() =>
            HttpChain.ChainFor<MissingRouteMemberEndpoint>(x => x.Get(null!)));

        ex.Message.ShouldContain("Unable to find a route argument 'nope'");
    }

    [Fact]
    public void an_as_parameters_type_with_a_form_and_a_body()
    {
        var ex = Should.Throw<InvalidHttpBindingException>(() =>
            HttpChain.ChainFor<FormAndBodyEndpoint>(x => x.Post(null!)));

        ex.Message.ShouldContain("both [FromForm] and [FromBody]");
    }

    [Fact]
    public void an_as_parameters_type_with_several_constructors()
    {
        // An ArgumentOutOfRangeException before GH-6631
        var ex = Should.Throw<InvalidHttpBindingException>(() =>
            HttpChain.ChainFor<SeveralConstructorsEndpoint>(x => x.Get(null!)));

        ex.Message.ShouldContain("only one public constructor");
    }

    [Fact]
    public void a_claim_bound_to_a_type_that_cannot_be_parsed()
    {
        var ex = Should.Throw<InvalidHttpBindingException>(() =>
            HttpChain.ChainFor<UnparseableClaimEndpoint>(x => x.Get(null!)));

        ex.Message.ShouldContain("[FromClaim");
    }

    [Fact]
    public void a_stream_response_that_is_not_an_async_enumerable()
    {
        var ex = Should.Throw<InvalidHttpEndpointException>(() =>
            HttpChain.ChainFor<StreamResponseOfAStringEndpoint>(x => x.Get()));

        ex.Message.ShouldContain("is marked [StreamResponse]");
    }

    [Fact]
    public async Task a_status_endpoint_for_something_that_is_not_a_saga_or_an_actor()
    {
        var ex = await startupFailureAsync<InvalidOperationStatusEndpointException>(typeof(NotASagaOperationEndpoint));

        ex.Message.ShouldContain("is not a saga or an actor");
    }

    [Fact]
    public async Task a_non_positive_operation_status_retention()
    {
        var ex = await startupFailureAsync<InvalidWolverineHttpConfigurationException>(typeof(ImportEndpoint),
            http => http.OperationStatusRetention = TimeSpan.Zero, typeof(ImportJob));

        ex.Message.ShouldContain("OperationStatusRetention must be a positive period");
    }

    [Fact]
    public async Task mapping_endpoints_without_add_wolverine_http()
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.Discovery.DisableConventionalDiscovery();
        });

        var ex = await Should.ThrowAsync<Exception>(async () =>
        {
            await using var host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints());
        });

        var refusal = find<InvalidWolverineHttpConfigurationException>(ex);
        refusal.Message.ShouldContain("AddWolverineHttp()");
    }

    private static async Task<T> startupFailureAsync<T>(Type endpointType, Action<WolverineHttpOptions>? configure = null,
        Type? sagaType = null) where T : Exception
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.ApplicationAssembly = typeof(startup_exception_types_6631).Assembly;
            opts.Discovery.DisableConventionalDiscovery();
            if (sagaType != null) opts.Discovery.IncludeType(sagaType);
        });

        builder.Services.AddWolverineHttp();

        var ex = await Should.ThrowAsync<Exception>(async () =>
        {
            await using var host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            {
                opts.CustomizeHttpEndpointDiscovery(q =>
                {
                    q.Excludes.WithCondition("Not the endpoint under test", t => t != endpointType);
                    q.Includes.WithCondition("The endpoint under test", t => t == endpointType);
                });

                configure?.Invoke(opts);
            }));
        });

        return find<T>(ex);
    }

    private static T find<T>(Exception ex) where T : Exception
    {
        return tryFind<T>(ex) ?? throw new ShouldAssertException($"Expected a {typeof(T).Name}, but got {ex}");
    }

    private static T? tryFind<T>(Exception? ex) where T : Exception
    {
        while (ex != null)
        {
            if (ex is T found) return found;
            if (ex is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (tryFind<T>(inner) is { } nested) return nested;
                }
            }

            ex = ex.InnerException;
        }

        return null;
    }
}

public class MissingRouteArgumentEndpoint
{
    [WolverineIgnore]
    [WolverineGet("/gh6631/route/{id}")]
    public string Get([FromRoute(Name = "nope")] int id) => id.ToString();
}

public class RouteMemberQuery
{
    [FromRoute(Name = "nope")] public int Id { get; set; }
}

public class MissingRouteMemberEndpoint
{
    [WolverineIgnore]
    [WolverineGet("/gh6631/member/{id}")]
    public string Get([AsParameters] RouteMemberQuery query) => query.Id.ToString();
}

public record FormAndBodyBody(string Name);

public class FormAndBodyRequest
{
    [FromForm] public string? Title { get; set; }
    [FromBody] public FormAndBodyBody? Body { get; set; }
}

public class FormAndBodyEndpoint
{
    [WolverineIgnore]
    [WolverinePost("/gh6631/form-and-body")]
    public string Post([AsParameters] FormAndBodyRequest request) => "ok";
}

public class SeveralConstructorsQuery
{
    public SeveralConstructorsQuery()
    {
    }

    public SeveralConstructorsQuery(string name)
    {
        Name = name;
    }

    [FromQuery] public string? Name { get; set; }
}

public class SeveralConstructorsEndpoint
{
    [WolverineIgnore]
    [WolverineGet("/gh6631/several-constructors")]
    public string Get([AsParameters] SeveralConstructorsQuery query) => query.Name ?? "";
}

public record ClaimWidget(string Name);

public class UnparseableClaimEndpoint
{
    [WolverineIgnore]
    [WolverineGet("/gh6631/claim")]
    public string Get([FromClaim("widget")] ClaimWidget widget) => widget.Name;
}

public class StreamResponseOfAStringEndpoint
{
    [WolverineIgnore]
    [StreamResponse]
    [WolverineGet("/gh6631/stream")]
    public string Get() => "not a stream";
}

public record StartNotASaga(Guid Id);

public class NotASaga
{
    public Guid Id { get; set; }
}

// [WolverineIgnore] on the class: the test's own host names this type explicitly, which maps it anyway
[WolverineIgnore]
public static class NotASagaOperationEndpoint
{
    [WolverinePost("/gh6631/not-a-saga")]
    public static AcceptedOperation<NotASaga> Post(StartNotASaga command) => new(command.Id);
}
