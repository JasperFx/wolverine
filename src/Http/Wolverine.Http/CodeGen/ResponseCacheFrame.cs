using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Util;

namespace Wolverine.Http.CodeGen;

internal class HttpChainResponseCacheHeaderPolicy : IHttpPolicy
{
    public void Apply(IReadOnlyList<HttpChain> chains, GenerationRules rules, IServiceContainer container)
    {
        foreach (var chain in chains.Where(x => x.HasAttribute<ResponseCacheAttribute>()))
        {
            Apply(chain, container);
        }
    }

    public void Apply(HttpChain chain, IServiceContainer container)
    {
        if (chain.Method.Method.TryGetAttribute<ResponseCacheAttribute>(out var cache) || chain.Method.HandlerType.TryGetAttribute<ResponseCacheAttribute>(out cache) )
        {
            chain.Postprocessors.Add(new ResponseCacheFrame(cache));
        }
    }
}

internal class ResponseCacheFrame : SyncFrame
{
    private readonly ResponseCacheAttribute _cache;

    public ResponseCacheFrame(ResponseCacheAttribute cache)
    {
        _cache = cache;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Write caching headers from a [ResponseCache] usage");
        writer.Write($"{nameof(HttpHandler.WriteCacheControls)}(httpContext, {_cache.Duration}, {_cache.NoStore.ToString().ToLowerInvariant()});");

        if (_cache.VaryByHeader.IsNotEmpty())
        {
            // Constant.ForString only wraps the value in quotes; a header name may hold a backtick
            writer.Write($"httpContext.Response.Headers[\"vary\"] = {_cache.VaryByHeader.ToStringLiteral()};");
        }
        
        Next?.GenerateCode(method, writer);
    }

    /// <summary>
    ///     GH-6753. The F# form of <see cref="GenerateCode" />. <c>WriteCacheControls</c> is an inherited instance
    ///     method, so F# reaches it through the member's <c>this</c> self identifier
    /// </summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Write caching headers from a [ResponseCache] usage");
        writer.Write($"this.{nameof(HttpHandler.WriteCacheControls)}(httpContext, {_cache.Duration}, {_cache.NoStore.ToString().ToLowerInvariant()})");

        if (_cache.VaryByHeader.IsNotEmpty())
        {
            writer.Write(
                $"httpContext.Response.Headers[\"vary\"] <- Microsoft.Extensions.Primitives.StringValues({_cache.VaryByHeader.ToStringLiteral()})");
        }

        Next?.GenerateFSharpCode(method, writer);
    }
}