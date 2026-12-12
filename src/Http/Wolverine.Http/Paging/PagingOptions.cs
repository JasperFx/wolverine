namespace Wolverine.Http.Paging;

/// <summary>
///     GH-6281. Page sizes for <see cref="PageRequest" /> parameters, and how a paged response is written. Set on
///     <see cref="WolverineHttpOptions.Paging" />
/// </summary>
public class PagingOptions
{
    private int _defaultPageSize = 20;
    private int _maxPageSize = 100;

    /// <summary>
    ///     The page size when a request has no <c>pageSize</c>. 20 by default. <see cref="PagingAttribute" />
    ///     overrides it for one endpoint
    /// </summary>
    public int DefaultPageSize
    {
        get => _defaultPageSize;
        set => _defaultPageSize = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), "Must be 1 or more");
    }

    /// <summary>
    ///     The largest <c>pageSize</c> a request may ask for; anything larger is a 400. 100 by default.
    ///     <see cref="PagingAttribute" /> overrides it for one endpoint
    /// </summary>
    public int MaxPageSize
    {
        get => _maxPageSize;
        set => _maxPageSize = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), "Must be 1 or more");
    }

    /// <summary>
    ///     Writes the response of an endpoint that takes a <see cref="PageRequest" /> and returns an
    ///     <c>IPagedList&lt;T&gt;</c>. <see cref="PagedListEnvelopeWriter" /> by default. Replace it to write your own
    ///     format
    /// </summary>
    public IPagedListWriter Writer { get; set; } = new PagedListEnvelopeWriter();

    /// <summary>
    ///     Write RFC 8288 <c>Link</c> headers (first, prev, next, last) on a paged response, whichever writer is used.
    ///     True by default
    /// </summary>
    public bool WriteLinkHeaders { get; set; } = true;
}

/// <summary>
///     GH-6281. Overrides the default and maximum page size of a <see cref="PageRequest" /> for this endpoint, or every
///     endpoint in a class
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class PagingAttribute : Attribute
{
    /// <summary>
    ///     The page size when a request has no <c>pageSize</c>. 0 uses <see cref="PagingOptions.DefaultPageSize" />
    /// </summary>
    public int DefaultPageSize { get; set; }

    /// <summary>
    ///     The largest <c>pageSize</c> a request may ask for. 0 uses <see cref="PagingOptions.MaxPageSize" />
    /// </summary>
    public int MaxPageSize { get; set; }
}
