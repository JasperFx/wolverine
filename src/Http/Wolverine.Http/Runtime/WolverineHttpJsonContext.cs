using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using JsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace Wolverine.Http.Runtime;

/// <summary>
/// GH-6565. Source generated metadata for the response shapes Wolverine.Http writes itself: the ProblemDetails of its
/// 400s, 409s, 422s and validation failures, the values it puts in <c>ProblemDetails.Extensions</c> (a
/// <c>long</c> line number, a <c>string[]</c> of errors, ...) and the common <see cref="CreationResponse{T}" />
/// closures. An application whose JSON options carry only its own source generated context -- every Native AOT
/// application -- otherwise fails to write a malformed body's 400, answers 500 with an empty body, and logs
/// <c>JsonTypeInfo metadata for type 'System.Int64' was not provided</c>.
/// </summary>
/// <remarks>
/// Appended to the END of the resolver chain by <see cref="WolverineHttpJsonOptionsSetup" />, so a context of the
/// application's own still answers first for any type both of them know.
/// </remarks>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ProblemDetails))]
[JsonSerializable(typeof(HttpValidationProblemDetails))]
[JsonSerializable(typeof(ValidationProblemDetails))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(Dictionary<string, string[]>))]
[JsonSerializable(typeof(AcceptResponse))]
[JsonSerializable(typeof(CreationResponse))]
[JsonSerializable(typeof(CreationResponse<Guid>), TypeInfoPropertyName = "CreationResponseOfGuid")]
[JsonSerializable(typeof(CreationResponse<int>), TypeInfoPropertyName = "CreationResponseOfInt32")]
[JsonSerializable(typeof(CreationResponse<long>), TypeInfoPropertyName = "CreationResponseOfInt64")]
[JsonSerializable(typeof(CreationResponse<string>), TypeInfoPropertyName = "CreationResponseOfString")]
internal partial class WolverineHttpJsonContext : JsonSerializerContext
{
    /// <summary>
    /// Add the context to the end of <paramref name="options" />'s resolver chain, unless something in that chain
    /// already resolves every type by reflection, or the options resolve by reflection because they name no resolver
    /// at all; adding to an empty chain there would replace reflection with this context alone.
    /// </summary>
    internal static void AppendTo(JsonSerializerOptions options)
    {
        if (options.IsReadOnly) return;

        if (options.TypeInfoResolver == null && JsonSerializer.IsReflectionEnabledByDefault) return;

        var chain = options.TypeInfoResolverChain;
        if (chain.Any(x => x is DefaultJsonTypeInfoResolver || x is WolverineHttpJsonContext)) return;

        chain.Add(Default);
    }
}

/// <summary>
/// GH-6565. Appends <see cref="WolverineHttpJsonContext" /> to ASP.NET Core's HTTP JSON options, which are also the
/// options Wolverine.Http writes responses with. A post-configure step, so it runs after every
/// <c>ConfigureHttpJsonOptions()</c> of the application's and the application's resolvers stay in front.
/// </summary>
internal class WolverineHttpJsonOptionsSetup : IPostConfigureOptions<JsonOptions>
{
    public void PostConfigure(string? name, JsonOptions options)
    {
        WolverineHttpJsonContext.AppendTo(options.SerializerOptions);
    }
}
