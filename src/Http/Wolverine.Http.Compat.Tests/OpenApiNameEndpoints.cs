using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Wolverine.Http.Compat.Tests
{
    // ─── GH-6291: what an endpoint is called in the OpenAPI document ───

    public record NamedOrder(int Id, string Customer);

    public static class NamedOrderEndpoint
    {
        // "Post" says nothing on its own, so the class name goes in front: NamedOrderEndpoint_Post
        [WolverinePost("/compat/names/orders")]
        public static NamedOrder Post(NamedOrder order) => order;

        // Also a verb: NamedOrderEndpoint_Get
        [WolverineGet("/compat/names/orders/{id}")]
        public static NamedOrder Get(int id) => new(id, "Acme");
    }

    public static class FindNamedOrdersEndpoint
    {
        // No other endpoint method is called FindNamedOrders, so the method name alone
        [WolverineGet("/compat/names/orders")]
        public static NamedOrder[] FindNamedOrders(string? customer) => [];

        // "Async" is dropped: CountNamedOrders, which a generator makes CountNamedOrdersAsync()
        [WolverineGet("/compat/names/orders/count")]
        public static Task<int> CountNamedOrdersAsync() => Task.FromResult(0);
    }

    // Two classes with a method of the same name: each takes its class name, NamedReportEndpoint_Summarize and
    // NamedInvoiceEndpoint_Summarize
    public static class NamedReportEndpoint
    {
        [WolverineGet("/compat/names/reports/summary")]
        public static string Summarize() => "report";
    }

    public static class NamedInvoiceEndpoint
    {
        [WolverineGet("/compat/names/invoices/summary")]
        public static string Summarize() => "invoice";
    }

    public static class ChosenNameEndpoints
    {
        // The route attribute's OperationId is the operationId, and also the endpoint name, as in 6.x
        [WolverineGet("/compat/names/chosen/attribute", OperationId = "ChosenByAttribute",
            Summary = "Chosen by the attribute", Description = "Described by the attribute")]
        public static string ByAttribute() => "attribute";

        [WolverineGet("/compat/names/chosen/endpoint-name")]
        [EndpointName("ChosenByEndpointName")]
        [EndpointSummary("Chosen by [EndpointSummary]")]
        [EndpointDescription("Described by [EndpointDescription]")]
        [Tags("Chosen")]
        public static string ByEndpointName() => "endpoint-name";

        // A policy changes OperationId in the test's configuration
        [WolverineGet("/compat/names/chosen/policy")]
        public static string ByPolicy() => "policy";
    }

    public static class ConfiguredSummaryEndpoint
    {
        public static void Configure(HttpChain chain)
        {
            chain.Metadata.WithSummary("Summarized in Configure()").WithDescription("Described in Configure()");
        }

        [WolverineGet("/compat/names/chosen/configure")]
        public static string Get() => "configure";
    }

    public static class FluentlyNamedEndpoint
    {
        // WithName() and WithTags() are applied by a policy in the test's configuration
        [WolverineGet("/compat/names/chosen/with-name/{id}")]
        public static string Get(int id) => $"with-name {id}";
    }
}

namespace Wolverine.Http.Compat.Tests.Names.Alpha
{
    // The same class and method name in two namespaces: each is qualified with its namespace
    public static class DuplicateNameEndpoint
    {
        [WolverineGet("/compat/names/alpha")]
        public static string Get() => "alpha";
    }
}

namespace Wolverine.Http.Compat.Tests.Names.Beta
{
    public static class DuplicateNameEndpoint
    {
        [WolverineGet("/compat/names/beta")]
        public static string Get() => "beta";
    }
}
