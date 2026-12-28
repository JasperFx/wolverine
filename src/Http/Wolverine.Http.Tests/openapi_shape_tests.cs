using System.Text.Json;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Http.Tests.DifferentAssembly.OpenApi;
using Wolverine.Marten;

namespace Wolverine.Http.Tests;

/// <summary>
/// OpenAPI *shape* coverage: renders the real Microsoft.AspNetCore.OpenApi document for a host built on
/// the database-free "DifferentAssembly" endpoints and asserts on what actually lands in the document —
/// the operation's <c>parameters</c> and <c>requestBody</c>, not just that the route shows up.
///
/// This is the harness that GH-3380 (and the GH-3135 audit before it) said was missing: OpenAPI metadata
/// used to be derived from the endpoint method signature, so anything bound elsewhere in the chain (a
/// compound handler's Load/LoadAsync/Before, an After postprocessor, middleware from a policy) could go
/// undeclared without a single test noticing.
///
/// TO ADD A SHAPE:
///   1. Add an endpoint to Wolverine.Http.Tests.DifferentAssembly/OpenApiShapeEndpoints.cs
///      (keep it free of database/broker dependencies so the document renders with no infrastructure).
///   2. Add a [Fact] below using the ParametersFor / RequestBodyPropertiesFor / HasRequestBody helpers.
///
/// The Swashbuckle half of this coverage lives in WolverineWebApi as attribute-driven expectations
/// ([ExpectParameter] / [ExpectRequestBody] / [ExpectNoRequestBody], validated by
/// open_api_generation.verify_open_api_expectations), so the two OpenAPI stacks Wolverine supports are
/// both exercised.
/// </summary>
public class OpenApiShapeFixture : IAsyncLifetime
{
    public JsonDocument Document { get; private set; } = null!;

    public IReadOnlyList<ApiDescription> ApiDescriptions { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();

        builder.Host.UseWolverine(opts =>
        {
            // Pin endpoint discovery to the isolated, infrastructure-free assembly
            opts.ApplicationAssembly = typeof(CompoundRouteOnlyEndpoint).Assembly;
        });

        // The GH-3420 aggregate shapes need Marten to answer "what is this aggregate's id type?" while the
        // chains are built. Point it at an unreachable database (nothing listens on port 9999) so this
        // fixture stays infrastructure-free by construction: if rendering the document ever opened a
        // connection, every test in here would fail rather than quietly depend on a running Postgres.
        builder.Services.AddMarten(opts =>
        {
            opts.Connection(
                "Host=localhost;Port=9999;Database=does_not_exist;Username=nobody;Password=nobody;Timeout=2;Command Timeout=2");
        }).IntegrateWithWolverine();

        builder.Services.AddOpenApi();
        builder.Services.AddWolverineHttp();

        await using var app = builder.Build();
        app.MapWolverineEndpoints();

        // Generate the document exactly like the `openapi` command does — no host start required
        var documentProvider = OpenApiCommand.PrepareDocumentProvider(app);
        documentProvider.ShouldNotBeNull();

        var writer = new StringWriter();
        await documentProvider!.GenerateAsync("v1", writer);

        Document = JsonDocument.Parse(writer.ToString());

        ApiDescriptions = app.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items.SelectMany(x => x.Items).ToArray();
    }

    public ValueTask DisposeAsync()
    {
        Document?.Dispose();
        return ValueTask.CompletedTask;
    }
}

public record ParameterShape(string Name, string In, bool Required, string? Type, string? Format);

public class openapi_shape_tests : IClassFixture<OpenApiShapeFixture>
{
    private readonly OpenApiShapeFixture _fixture;

    public openapi_shape_tests(OpenApiShapeFixture fixture)
    {
        _fixture = fixture;
    }

    // ApiParameterDescription.ParameterDescriptor is declared non-nullable, and document generators read its Name
    [Fact]
    public void every_described_parameter_has_a_parameter_descriptor()
    {
        _fixture.ApiDescriptions
            .SelectMany(api => api.ParameterDescriptions
                .Where(x => x.ParameterDescriptor is null)
                .Select(x => $"{api.HttpMethod} /{api.RelativePath}: {x.Name}"))
            .ShouldBeEmpty();
    }

    // XML comments are written against the method's own parameter name, not the name on the wire
    [Theory]
    [InlineData("shapes/header-annotated", "x-tenant", "tenant")]
    [InlineData("shapes/complex-query", "pageNumber", "PageNumber")]
    [InlineData("shapes/wrapper", "x-no", "headerNumber")]
    [InlineData("shapes/postprocessor-header", "x-audit", "audit")]
    public void a_renamed_query_or_header_value_keeps_its_parameter_name_in_the_descriptor(string path, string name,
        string parameterName)
    {
        _fixture.ApiDescriptions.Single(x => x.RelativePath == path)
            .ParameterDescriptions.Single(x => x.Name == name)
            .ParameterDescriptor.ShouldNotBeNull().Name.ShouldBe(parameterName);
    }

    [Fact]
    public void compound_handler_route_values_are_declared_as_required_path_parameters()
    {
        // GH-3380: both ids are bound by LoadAsync and appear nowhere in the endpoint method signature
        ParametersFor("/shapes/orders/{orderId}/order-lines/{orderLineId}", "get")
            .ShouldBe([
                new ParameterShape("orderId", "path", true, "integer", "int64"),
                new ParameterShape("orderLineId", "path", true, "integer", "int64")
            ]);

        HasRequestBody("/shapes/orders/{orderId}/order-lines/{orderLineId}", "get").ShouldBeFalse();
    }

    [Fact]
    public void compound_handler_types_an_unconstrained_route_value_from_the_binding_chain()
    {
        // No route constraint to fall back on: the type can only come from the Before() argument
        ParametersFor("/shapes/unconstrained/orders/{orderId}", "get")
            .ShouldBe([new ParameterShape("orderId", "path", true, "integer", "int64")]);
    }

    [Fact]
    public void compound_handler_honors_a_renamed_route_binding()
    {
        ParametersFor("/shapes/renamed/orders/{order-id}", "get")
            .ShouldBe([new ParameterShape("order-id", "path", true, "integer", "int64")]);
    }

    [Fact]
    public void query_and_header_values_bound_only_by_a_compound_handler_are_declared()
    {
        ParametersFor("/shapes/compound-query-header", "get")
            .ShouldBe([
                new ParameterShape("name", "query", false, "string", null),
                new ParameterShape("x-tenant", "header", false, "string", null)
            ]);
    }

    [Fact]
    public void query_values_bound_only_by_a_postprocessor_are_declared()
    {
        ParametersFor("/shapes/postprocessor/{orderId}", "get")
            .ShouldBe([
                new ParameterShape("orderId", "path", true, "integer", "int64"),
                new ParameterShape("audit", "query", false, "string", null)
            ]);
    }

    // GH-3601: header values bound only by a postprocessor are declared as header parameters.
    [Fact]
    public void header_values_bound_only_by_a_postprocessor_are_declared()
    {
        ParametersFor("/shapes/postprocessor-header", "get")
            .ShouldBe([new ParameterShape("x-audit", "header", false, "string", null)]);
    }

    // GH-3601: a postprocessor [FromQuery] colliding with a route segment is route-bound, so the operation
    // carries exactly ONE parameter (the path one) and never a duplicate query parameter.
    [Fact]
    public void route_colliding_postprocessor_query_is_not_duplicated()
    {
        ParametersFor("/shapes/postprocessor-collision/{orderId}", "get")
            .ShouldBe([new ParameterShape("orderId", "path", true, "integer", "int64")]);
    }

    [Fact]
    public void plain_handler_signature_route_and_query_bindings()
    {
        ParametersFor("/shapes/plain/orders/{orderId}", "get")
            .ShouldBe([
                new ParameterShape("orderId", "path", true, "integer", "int64"),
                new ParameterShape("filter", "query", false, "string", null)
            ]);
    }

    [Fact]
    public void request_body_alongside_a_compound_handler_route_binding()
    {
        ParametersFor("/shapes/body/orders/{orderId}/order-lines", "post")
            .ShouldBe([new ParameterShape("orderId", "path", true, "integer", "int64")]);

        HasRequestBody("/shapes/body/orders/{orderId}/order-lines", "post").ShouldBeTrue();

        RequestBodyPropertiesFor("/shapes/body/orders/{orderId}/order-lines", "post", "application/json")
            .ShouldBe(["description", "quantity"], ignoreOrder: true);
    }

    [Fact]
    public void unbound_route_values_are_still_declared_and_fall_back_to_string()
    {
        ParametersFor("/shapes/unbound/{code}", "get")
            .ShouldBe([new ParameterShape("code", "path", true, "string", null)]);
    }

    [Fact]
    public void complex_query_string_type_is_declared_only_through_its_flattened_members()
    {
        ParametersFor("/shapes/complex-query", "get")
            .ShouldBe([
                new ParameterShape("filter", "query", false, "string", null),
                new ParameterShape("pageNumber", "query", false, "integer", "int32"),
                new ParameterShape("PageSize", "query", false, "integer", "int32")
            ]);

        // The container has no wire representation, so it has no business in components/schemas either
        SchemaNames().ShouldNotContain(nameof(OrderSearchQuery));
    }

    [Fact]
    public void complex_query_string_type_alongside_a_compound_handler_query_value()
    {
        ParametersFor("/shapes/complex-query-compound", "get")
            .ShouldBe([
                new ParameterShape("filter", "query", false, "string", null),
                new ParameterShape("pageNumber", "query", false, "integer", "int32"),
                new ParameterShape("PageSize", "query", false, "integer", "int32"),
                new ParameterShape("audit", "query", false, "string", null)
            ]);
    }

    [Fact]
    public void complex_query_string_type_bound_only_by_a_compound_handler()
    {
        ParametersFor("/shapes/complex-query-on-load", "get")
            .ShouldBe([
                new ParameterShape("filter", "query", false, "string", null),
                new ParameterShape("pageNumber", "query", false, "integer", "int32"),
                new ParameterShape("PageSize", "query", false, "integer", "int32")
            ]);

        SchemaNames().ShouldNotContain(nameof(OrderSearchQuery));
    }

    [Fact]
    public void complex_query_string_property_annotations_describe_the_flattened_parameters()
    {
        var name = parameterFor("/shapes/complex-query-annotated", "get", "Name");
        name.GetProperty("required").GetBoolean().ShouldBeTrue();
        name.GetProperty("description").GetString().ShouldBe("The name to search for");
        name.GetProperty("schema").GetProperty("minLength").GetInt32().ShouldBe(5);
        name.GetProperty("schema").GetProperty("maxLength").GetInt32().ShouldBe(255);

        var pageNumber = parameterFor("/shapes/complex-query-annotated", "get", "PageNumber");
        (pageNumber.TryGetProperty("required", out var required) && required.GetBoolean()).ShouldBeFalse();
        pageNumber.GetProperty("schema").GetProperty("minimum").GetRawText().ShouldBe("1");
        pageNumber.GetProperty("schema").GetProperty("default").GetInt32().ShouldBe(1);
    }

    [Fact]
    public void complex_query_string_constructor_parameter_annotations_describe_the_flattened_parameters()
    {
        var code = parameterFor("/shapes/complex-query-annotated-record", "get", "Code");
        code.GetProperty("required").GetBoolean().ShouldBeTrue();
        code.GetProperty("schema").GetProperty("maxLength").GetInt32().ShouldBe(10);

        var limit = parameterFor("/shapes/complex-query-annotated-record", "get", "Limit");
        limit.GetProperty("schema").GetProperty("minimum").GetRawText().ShouldBe("1");
        limit.GetProperty("schema").GetProperty("maximum").GetRawText().ShouldBe("100");
    }

    [Fact]
    public void query_parameter_annotations_and_declared_default_describe_the_parameter()
    {
        var code = parameterFor("/shapes/query-annotated", "get", "code");
        code.GetProperty("required").GetBoolean().ShouldBeTrue();
        code.GetProperty("schema").GetProperty("maxLength").GetInt32().ShouldBe(10);

        var limit = parameterFor("/shapes/query-annotated", "get", "limit");
        limit.GetProperty("schema").GetProperty("default").GetInt32().ShouldBe(100);
    }

    [Fact]
    public void as_parameters_query_member_annotations_describe_the_parameters()
    {
        var code = parameterFor("/shapes/asparameters-annotated", "get", "Code");
        code.GetProperty("required").GetBoolean().ShouldBeTrue();
        code.GetProperty("schema").GetProperty("maxLength").GetInt32().ShouldBe(10);

        var limit = parameterFor("/shapes/asparameters-annotated", "get", "Limit");
        limit.GetProperty("schema").GetProperty("maximum").GetRawText().ShouldBe("100");
    }

    [Fact]
    public void header_parameter_annotations_describe_the_parameter()
    {
        var tenant = parameterFor("/shapes/header-annotated", "get", "x-tenant");
        tenant.GetProperty("required").GetBoolean().ShouldBeTrue();
        tenant.GetProperty("description").GetString().ShouldBe("The tenant");
    }

    [Fact]
    public void as_parameters_header_member_annotations_describe_the_parameter()
    {
        var code = parameterFor("/shapes/asparameters-header-annotated", "get", "x-code");
        code.GetProperty("required").GetBoolean().ShouldBeTrue();
        code.GetProperty("schema").GetProperty("maxLength").GetInt32().ShouldBe(10);
    }

    [Fact]
    public void form_parameter_annotations_describe_the_parameter()
    {
        var (properties, required) = formSchemaFor("/shapes/form-annotated");
        properties.GetProperty("name").GetProperty("maxLength").GetInt32().ShouldBe(100);
        required.ShouldContain("name");
    }

    [Fact]
    public void form_type_property_annotations_describe_the_parameters()
    {
        var (properties, required) = formSchemaFor("/shapes/form-type-annotated");
        properties.GetProperty("Title").GetProperty("maxLength").GetInt32().ShouldBe(20);
        required.ShouldContain("Title");
    }

    [Fact]
    public void as_parameters_route_and_query_members()
    {
        ParametersFor("/shapes/asparameters/orders/{orderId}", "get")
            .ShouldBe([
                new ParameterShape("orderId", "path", true, "integer", "int64"),
                new ParameterShape("Filter", "query", false, "string", null)
            ]);

        HasRequestBody("/shapes/asparameters/orders/{orderId}", "get").ShouldBeFalse();
    }

    [Fact]
    public void as_parameters_container_sharing_a_route_value_with_a_compound_handler()
    {
        // The route value is bound twice (the [AsParameters] member and LoadAsync), but the parameter is
        // declared exactly once
        ParametersFor("/shapes/asparameters-compound/orders/{order-id}", "get")
            .ShouldBe([
                new ParameterShape("order-id", "path", true, "integer", "int64"),
                new ParameterShape("Filter", "query", false, "string", null)
            ]);
    }

    [Fact]
    public void marten_aggregate_handler_types_an_unconstrained_route_id_from_the_aggregate()
    {
        // GH-3420: {id} carries no route constraint and appears nowhere in the endpoint signature. Its type
        // is the Order aggregate's identity, which only Marten knows about.
        ParametersFor("/shapes/marten/orders/{id}/confirm", "post")
            .ShouldBe([new ParameterShape("id", "path", true, "string", "uuid")]);

        HasRequestBody("/shapes/marten/orders/{id}/confirm", "post").ShouldBeTrue();
    }

    [Fact]
    public void marten_aggregate_handler_types_the_conventional_aggregate_id_route_token()
    {
        ParametersFor("/shapes/marten/orders/{shapeOrderId}/confirm-by-convention", "post")
            .ShouldBe([new ParameterShape("shapeOrderId", "path", true, "string", "uuid")]);
    }

    [Fact]
    public void write_aggregate_binds_and_types_the_route_id_itself()
    {
        ParametersFor("/shapes/marten/orders/{id}/ship", "post")
            .ShouldBe([new ParameterShape("id", "path", true, "string", "uuid")]);
    }

    // GH-3586: a [FromQuery]/[FromHeader] whose name collides with a route segment is route-bound, so the
    // operation must carry exactly ONE parameter (the path one) and never a duplicate. Theory data covers
    // every route-bindable CLR family plus the header and nullable variants; a regression in the suppression
    // for any single family fails only its own row.
    [Theory]
    [InlineData("/shapes/collision/string/{id}", "id", "string", null)]
    [InlineData("/shapes/collision/guid/{id}", "id", "string", "uuid")]
    [InlineData("/shapes/collision/int/{id}", "id", "integer", "int32")]
    [InlineData("/shapes/collision/long/{id}", "id", "integer", "int64")]
    [InlineData("/shapes/collision/bool/{flag}", "flag", "boolean", null)]
    [InlineData("/shapes/collision/datetime/{when}", "when", "string", "date-time")]
    [InlineData("/shapes/collision/enum/{color}", "color", "integer", null)]
    [InlineData("/shapes/collision/nullable/{id}", "id", "integer", "int32")]
    [InlineData("/shapes/collision/header/{id}", "id", "string", null)]
    public void route_bound_fromquery_or_fromheader_is_described_once_as_a_path_parameter(
        string path, string name, string? type, string? format)
    {
        ParametersFor(path, "get")
            .ShouldBe([new ParameterShape(name, "path", true, type, format)]);
    }

    [Fact]
    public void query_parameters_render_the_expected_schema_type_and_format_per_clr_family()
    {
        ParametersFor("/shapes/query-types", "get")
            .ShouldBe([
                new ParameterShape("gid", "query", false, "string", "uuid"),
                new ParameterShape("when", "query", false, "string", "date-time"),
                new ParameterShape("flag", "query", false, "boolean", null),
                new ParameterShape("number", "query", false, "integer", "int32"),
                new ParameterShape("big", "query", false, "integer", "int64"),
                new ParameterShape("ratio", "query", false, "number", "double"),
                new ParameterShape("amount", "query", false, "number", "double"),
                new ParameterShape("color", "query", false, "integer", null)
            ], ignoreOrder: true);
    }

    // GH-3602: an explicit [FromQuery] array/collection binds from repeated query values, so it must render
    // as exactly ONE array-typed query parameter apiece — not a flattened complex object, and never pulled
    // into components/schemas the way a genuine complex [FromQuery] container is.
    [Fact]
    public void array_fromquery_renders_as_array_typed_query_parameters()
    {
        ParametersFor("/shapes/query-array", "get")
            .ShouldBe([
                new ParameterShape("tags", "query", false, "array", null),
                new ParameterShape("ids", "query", false, "array", null)
            ], ignoreOrder: true);
    }

    // A problem-details [Entity] miss must advertise the ProblemDetails body it writes, not just the status
    // code. Without a response TYPE the content never reaches the document, and a client generated from it
    // cannot see that the miss carries a problem document.
    [Theory]
    [InlineData("/shapes/entity-miss/problem404/{id}", "404")]
    [InlineData("/shapes/entity-miss/problem400/{id}", "400")]
    public void a_problem_details_entity_miss_advertises_its_problem_document(string path, string status)
    {
        ResponseContentTypesFor(path, "get", status).ShouldContain("application/problem+json");
        ResponseSchemaFor(path, "get", status, "application/problem+json").ShouldBe("ProblemDetails");
    }

    [Fact]
    public void a_simple_404_entity_miss_advertises_no_body()
    {
        ResponseContentTypesFor("/shapes/entity-miss/simple404/{id}", "get", "404").ShouldBeEmpty();
    }

    // The same defect on the Validate() conventions: both write a ProblemDetails body on refusal.
    [Theory]
    [InlineData("/shapes/validation/simple")]
    [InlineData("/shapes/validation/requirement")]
    public void a_validate_refusal_advertises_its_problem_document(string path)
    {
        ResponseContentTypesFor(path, "post", "400").ShouldContain("application/problem+json");
        ResponseSchemaFor(path, "post", "400", "application/problem+json").ShouldBe("ProblemDetails");
    }

    #region harness helpers

    private JsonElement operationFor(string path, string httpMethod)
    {
        var paths = _fixture.Document.RootElement.GetProperty("paths");

        paths.TryGetProperty(path, out var pathItem).ShouldBeTrue(
            $"No path '{path}' in the generated document. Known paths: " +
            string.Join(", ", paths.EnumerateObject().Select(x => x.Name)));

        pathItem.TryGetProperty(httpMethod, out var operation).ShouldBeTrue(
            $"No '{httpMethod}' operation on path '{path}'");

        return operation;
    }

    /// <summary>
    /// The rendered <c>parameters</c> of an operation, in document order.
    /// </summary>
    public IReadOnlyList<ParameterShape> ParametersFor(string path, string httpMethod)
    {
        var operation = operationFor(path, httpMethod);

        if (!operation.TryGetProperty("parameters", out var parameters))
        {
            return [];
        }

        return parameters.EnumerateArray().Select(x =>
        {
            string? type = null;
            string? format = null;

            if (x.TryGetProperty("schema", out var rawSchema))
            {
                // Microsoft.AspNetCore.OpenApi 10 moves an enum parameter's schema into components and refers to it
                var schema = resolveSchema(rawSchema);
                type = schema.TryGetProperty("type", out var t) ? typeName(t) : null;
                format = schema.TryGetProperty("format", out var f) ? f.GetString() : null;
            }

            var required = x.TryGetProperty("required", out var r) && r.GetBoolean();

            return new ParameterShape(x.GetProperty("name").GetString()!, x.GetProperty("in").GetString()!,
                required, type, format);
        }).ToList();
    }

    /// <summary>
    /// The schema's <c>type</c> keyword as one JSON Schema type name. Microsoft.AspNetCore.OpenApi 10 writes
    /// OpenAPI 3.1, where <c>type</c> may be an array: a nullable value adds "null", and a number that
    /// System.Text.Json will also read from a string adds "string" beside "integer" or "number". Neither
    /// changes what the parameter is, so both are left out here.
    /// </summary>
    private static string? typeName(JsonElement type)
    {
        if (type.ValueKind != JsonValueKind.Array)
        {
            return type.GetString();
        }

        var names = type.EnumerateArray().Select(x => x.GetString()!).Where(x => x != "null").ToList();
        if (names.Count > 1)
        {
            names.Remove("string");
        }

        return names.FirstOrDefault();
    }

    private (JsonElement Properties, List<string> Required) formSchemaFor(string path)
    {
        var content = operationFor(path, "post").GetProperty("requestBody").GetProperty("content");
        var media = content.EnumerateObject().First(x => x.Name.Contains("form")).Value;
        var schema = resolveSchema(media.GetProperty("schema"));

        var required = schema.TryGetProperty("required", out var r)
            ? r.EnumerateArray().Select(x => x.GetString()!).ToList()
            : [];

        return (schema.GetProperty("properties"), required);
    }

    private JsonElement parameterFor(string path, string httpMethod, string name)
    {
        var parameters = operationFor(path, httpMethod).GetProperty("parameters").EnumerateArray().ToList();

        var parameter = parameters.FirstOrDefault(x => x.GetProperty("name").GetString() == name);
        parameter.ValueKind.ShouldBe(JsonValueKind.Object,
            $"No parameter '{name}' on {httpMethod} {path}. Known: " +
            string.Join(", ", parameters.Select(x => x.GetProperty("name").GetString())));

        return parameter;
    }

    public bool HasRequestBody(string path, string httpMethod)
    {
        var operation = operationFor(path, httpMethod);
        return operation.TryGetProperty("requestBody", out var body) &&
               body.TryGetProperty("content", out var content) &&
               content.EnumerateObject().Any();
    }

    /// <summary>
    /// The property names of the request body schema for a content type, resolving a top level $ref
    /// against the document's components.
    /// </summary>
    public IReadOnlyList<string> RequestBodyPropertiesFor(string path, string httpMethod, string contentType)
    {
        var operation = operationFor(path, httpMethod);

        operation.TryGetProperty("requestBody", out var requestBody).ShouldBeTrue(
            $"Operation {httpMethod} {path} has no request body");

        var content = requestBody.GetProperty("content");
        content.TryGetProperty(contentType, out var media).ShouldBeTrue(
            $"No '{contentType}' content on the request body of {httpMethod} {path}");

        var schema = media.GetProperty("schema");
        schema = resolveSchema(schema);

        return schema.TryGetProperty("properties", out var properties)
            ? properties.EnumerateObject().Select(x => x.Name).ToList()
            : [];
    }

    /// <summary>
    /// The content types advertised for one response status of an operation, empty for a bodiless response.
    /// </summary>
    public IReadOnlyList<string> ResponseContentTypesFor(string path, string httpMethod, string status)
    {
        var operation = operationFor(path, httpMethod);
        var responses = operation.GetProperty("responses");

        responses.TryGetProperty(status, out var response).ShouldBeTrue(
            $"Operation {httpMethod} {path} advertises no {status} response. Known: " +
            string.Join(", ", responses.EnumerateObject().Select(x => x.Name)));

        return response.TryGetProperty("content", out var content)
            ? content.EnumerateObject().Select(x => x.Name).ToList()
            : [];
    }

    /// <summary>
    /// The components/schemas name a response's content schema refers to.
    /// </summary>
    public string? ResponseSchemaFor(string path, string httpMethod, string status, string contentType)
    {
        var schema = operationFor(path, httpMethod)
            .GetProperty("responses").GetProperty(status)
            .GetProperty("content").GetProperty(contentType)
            .GetProperty("schema");

        return schema.TryGetProperty("$ref", out var reference) ? reference.GetString()!.Split('/').Last() : null;
    }

    /// <summary>
    /// Every type name registered under <c>components/schemas</c> in the rendered document.
    /// </summary>
    public IReadOnlyList<string> SchemaNames()
    {
        var root = _fixture.Document.RootElement;

        if (!root.TryGetProperty("components", out var components) ||
            !components.TryGetProperty("schemas", out var schemas))
        {
            return [];
        }

        return schemas.EnumerateObject().Select(x => x.Name).ToList();
    }

    private JsonElement resolveSchema(JsonElement schema)
    {
        if (schema.TryGetProperty("$ref", out var reference))
        {
            var id = reference.GetString()!.Split('/').Last();
            return _fixture.Document.RootElement
                .GetProperty("components")
                .GetProperty("schemas")
                .GetProperty(id);
        }

        return schema;
    }

    #endregion
}
