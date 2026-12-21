using System.Reflection;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using JasperFx.Pagination;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http.Paging;

namespace Wolverine.Http;

public partial class HttpChain
{
    /// <summary>
    ///     GH-6281. The page size when a request to this endpoint has no <c>pageSize</c>. Null uses
    ///     <see cref="PagingAttribute" />, then <see cref="PagingOptions.DefaultPageSize" />
    /// </summary>
    public int? DefaultPageSize { get; set; }

    /// <summary>
    ///     GH-6281. The largest <c>pageSize</c> a request to this endpoint may ask for. Null uses
    ///     <see cref="PagingAttribute" />, then <see cref="PagingOptions.MaxPageSize" />
    /// </summary>
    public int? MaxPageSize { get; set; }

    /// <summary>
    ///     GH-6281. True when the endpoint takes a <see cref="PageRequest" />
    /// </summary>
    public bool TakesPageRequest { get; internal set; }

    internal (int DefaultPageSize, int MaxPageSize) ResolvePageSizes()
    {
        var attribute = Method.Method.GetCustomAttribute<PagingAttribute>() ??
                        Method.HandlerType.GetCustomAttribute<PagingAttribute>();
        var options = _parent.Paging;

        var max = MaxPageSize ?? (attribute is { MaxPageSize: > 0 } ? attribute.MaxPageSize : options.MaxPageSize);
        var defaultSize = DefaultPageSize ??
                          (attribute is { DefaultPageSize: > 0 } ? attribute.DefaultPageSize : options.DefaultPageSize);

        if (defaultSize < 1 || max < 1 || defaultSize > max)
        {
            throw new InvalidHttpEndpointException(
                $"HTTP endpoint {Method.HandlerType.FullNameInCode()}.{Method.Method.Name} has a default page size of " +
                $"{defaultSize} and a maximum page size of {max}. Both must be 1 or more, and the default can't be larger than the maximum.");
        }

        return (defaultSize, max);
    }

    /// <summary>
    ///     GH-6281. The element type when the endpoint takes a <see cref="PageRequest" /> and returns JasperFx's
    ///     <see cref="IPagedList{T}" /> (Polecat's and Fisher's paged lists, or Marten's through Wolverine.Http.Marten)
    /// </summary>
    internal bool TryFindPagedListElementType(out Type? elementType)
    {
        elementType = null;
        if (!TakesPageRequest || ResourceType == null) return false;

        elementType = ResourceType.FindInterfaceThatCloses(typeof(IPagedList<>))?.GetGenericArguments()[0];
        return elementType != null;
    }
}

/// <summary>
///     GH-6281. Binds a <see cref="PageRequest" /> parameter from the query string
/// </summary>
internal class PageRequestParameterStrategy : CodeGen.IParameterStrategy
{
    public bool TryMatch(HttpChain chain, JasperFx.IServiceContainer container, ParameterInfo parameter,
        out Variable? variable)
    {
        if (parameter.ParameterType != typeof(PageRequest))
        {
            variable = null;
            return false;
        }

        chain.TakesPageRequest = true;

        var existing = chain.Middleware.OfType<ReadPageRequestFrame>().FirstOrDefault();
        if (existing != null)
        {
            variable = existing.PageRequest;
            return true;
        }

        var frame = new ReadPageRequestFrame(chain);
        variable = frame.PageRequest;
        return true;
    }
}

internal class ReadPageRequestFrame : AsyncFrame
{
    private readonly HttpChain _chain;
    private Variable? _context;

    public ReadPageRequestFrame(HttpChain chain)
    {
        _chain = chain;
        PageRequest = new Variable(typeof(PageRequest), "pageRequest", this);
    }

    public Variable PageRequest { get; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _context = chain.FindVariable(typeof(HttpContext));
        yield return _context;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        var (defaultSize, max) = _chain.ResolvePageSizes();

        writer.WriteComment("GH-6281: bind the page and pageSize query string values, 400 when out of range");
        writer.Write(
            $"var {PageRequest.Usage} = await {typeof(PageRequest).FullNameInCode()}.{nameof(Paging.PageRequest.ReadAsync)}({_context!.Usage}, {defaultSize}, {max}).ConfigureAwait(false);");
        writer.Write($"if ({PageRequest.Usage} == null) return;");
        writer.BlankLine();

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        var (defaultSize, max) = _chain.ResolvePageSizes();

        writer.WriteComment("GH-6281: bind the page and pageSize query string values, 400 when out of range");
        writer.Write(
            $"let! {PageRequest.FSharpUsage} = {typeof(PageRequest).FSharpName()}.{nameof(Paging.PageRequest.ReadAsync)}({_context!.FSharpUsage}, {defaultSize}, {max})");
        // GH-6753. F# has no early return: a `return ()` inside task { } does not leave it, so the rest of the
        // chain goes in the else branch
        Wolverine.Configuration.FSharpEmitHelpers.WriteAbortGuard(writer, method, $"isNull {PageRequest.FSharpUsage}", Next);
    }
}

/// <summary>
///     GH-6281. An endpoint that takes a <see cref="PageRequest" /> and returns an <see cref="IPagedList{T}" /> writes it
///     through <see cref="PagingOptions.Writer" />, with RFC 8288 <c>Link</c> headers
/// </summary>
internal class PagedListWriterPolicy : Resources.IResourceWriterPolicy
{
    public bool TryApply(HttpChain chain)
    {
        if (!chain.TryFindPagedListElementType(out var elementType)) return false;

        var resourceVariable = chain.ResourceVariable ?? chain.Method.Creates.First();
        resourceVariable.OverrideName(resourceVariable.Usage + "_response");

        chain.Postprocessors.Add(new WritePagedListFrame(resourceVariable, elementType!, chain.MissingResponseBodyStatusCode));
        return true;
    }
}

internal class WritePagedListFrame : AsyncFrame
{
    private readonly Variable _page;
    private readonly Type _elementType;
    private readonly int _missingStatusCode;

    public WritePagedListFrame(Variable page, Type elementType, int missingStatusCode)
    {
        _page = page;
        _elementType = elementType;
        _missingStatusCode = missingStatusCode;
        uses.Add(page);
    }

    private string call(string page) =>
        $"{nameof(HttpHandler.WritePagedListAsync)}<{_elementType.FullNameInCode()}>(httpContext, {page}, {_missingStatusCode})";

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-6281: write the page through the paged list writer, with Link headers");
        writer.Write($"await {call(_page.Usage)};");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-6281: write the page through the paged list writer, with Link headers");
        var fsharp = $"this.{nameof(HttpHandler.WritePagedListAsync)}<{_elementType.FSharpName()}>(httpContext, {_page.FSharpUsage}, {_missingStatusCode})";
        writer.Write(method.AsyncMode == AsyncMode.AsyncTask ? $"do! {fsharp}" : fsharp);
        Next?.GenerateFSharpCode(method, writer);
    }
}
