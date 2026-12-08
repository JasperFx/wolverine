using Wolverine.Http;
using Wolverine.Http.ContentNegotiation;

namespace WolverineWebApi;

// GH-6278: RFC 9110 content negotiation, opted into per endpoint class

public record Report(string Title, int Pages);

#region sample_negotiate_media_types_writers
[NegotiateMediaTypes]
public static class NegotiatedReportEndpoints
{
    [WolverineGet("/negotiated/report")]
    public static Report Get() => new("Quarterly", 12);

    [Writes("text/plain")]
    public static Task WriteText(HttpContext context, Report report)
        => context.Response.WriteAsync($"{report.Title} ({report.Pages} pages)");

    [Writes("text/csv")]
    public static Task WriteCsv(HttpContext context, Report report)
        => context.Response.WriteAsync($"Title,Pages\n{report.Title},{report.Pages}");
}
#endregion

[NegotiateMediaTypes]
public static class StrictNegotiatedReportEndpoints
{
    [StrictConneg]
    [WolverineGet("/negotiated/report/strict")]
    public static Report Get() => new("Annual", 40);

    [Writes("text/csv")]
    public static Task WriteCsv(HttpContext context, Report report)
        => context.Response.WriteAsync($"Title,Pages\n{report.Title},{report.Pages}");

    [Writes("application/vnd.report+json")]
    public static Task WriteVendorJson(HttpContext context, Report report)
        => context.Response.WriteAsync($"{{\"report\":\"{report.Title}\"}}");
}

#region sample_negotiate_media_types_readers
[NegotiateMediaTypes]
public static class NegotiatedReportUploadEndpoints
{
    [WolverinePost("/negotiated/report")]
    public static string Post(Report report) => $"{report.Title}:{report.Pages}";

    // Reads a text/csv request body: "Title,Pages" on one line
    [Reads("text/csv")]
    public static async Task<Report> ReadCsv(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body);
        var parts = (await reader.ReadToEndAsync()).Trim().Split(',');
        return new Report(parts[0], int.Parse(parts[1]));
    }
}
#endregion

// The same endpoints without [NegotiateMediaTypes] keep the substring matching
public static class SubstringReportEndpoints
{
    [WolverineGet("/negotiated/report/substring")]
    public static Report Get() => new("Quarterly", 12);

    [Writes("text/plain")]
    public static Task WriteText(HttpContext context, Report report)
        => context.Response.WriteAsync($"{report.Title} ({report.Pages} pages)");
}
