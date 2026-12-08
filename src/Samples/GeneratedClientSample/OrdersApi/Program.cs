using System.Text.Json.Serialization;
using JasperFx;
using JasperFx.CodeGeneration;
using Wolverine;
using Wolverine.Http;
using Wolverine.InMemory;

var builder = WebApplication.CreateBuilder(args);

#region sample_generated_client_openapi_setup
// The OpenAPI document Kiota (or NSwag, or Refit's generator) builds the client from
builder.Services.AddOpenApi();

// The OpenAPI document describes JSON the way these options write it, so they shape the generated client too
builder.Services.ConfigureSystemTextJsonForWolverineOrMinimalApi(o =>
{
    // Enums by name, so the document lists their values and the client gets an enum instead of an int
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());

    // ASP.NET Core's web defaults also read numbers from JSON strings, which the document describes as
    // "integer or string". Strict number handling describes them as plain numbers
    o.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
});
#endregion

builder.Services.AddWolverineHttp();

builder.Host.UseWolverine(opts =>
{
    // No database for this sample: the in-memory prototyping store holds the orders
    opts.UseInMemoryStoreForPrototyping();
    opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Dynamic;
});

var app = builder.Build();

app.MapOpenApi();

app.MapWolverineEndpoints();

// "dotnet run -- openapi -o openapi.json" writes the OpenAPI document without starting the host
return await app.RunJasperFxCommands(args);
public partial class Program;
