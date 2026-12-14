using AgeNexus.Application.Queries;
using AgeNexus.Infrastructure.Persistence;
using Microsoft.AspNetCore.Antiforgery;

namespace AgeNexus.Web.Reports;

internal static class AnnualReportEndpoints
{
    public static void MapAnnualReports(this IEndpointRouteBuilder endpoints)
    {
        var reports = endpoints.MapGroup("/relatorio-anual").RequireAuthorization();
        reports.MapPost("/gerar", GenerateAsync);
        reports.MapGet("/pdf", DownloadAsync);
    }

    private static async Task<IResult> GenerateAsync(HttpContext context, IAntiforgery antiforgery,
        AnnualReportGenerator generator, AnnualReportStore store, AgeNexusDbContext database,
        IRankingQueryService rankings, IGeneralStatisticsQueryService statistics,
        ILogger<AnnualReportGenerator> logger, CancellationToken token)
    {
        if (!await antiforgery.IsRequestValidAsync(context))
            return Results.BadRequest();
        try
        {
            var report = await generator.GenerateAsync(database, rankings, statistics, store, token);
            return report is { } result ? Pdf(context, result.Year, result.Bytes) : Redirect("aguarde");
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            logger.LogError(exception, "Falha ao gerar relatório anual.");
            return Redirect("indisponivel");
        }
    }

    private static async Task<IResult> DownloadAsync(HttpContext context, AnnualReportStore store,
        ILogger<AnnualReportStore> logger, CancellationToken token)
    {
        var year = AnnualReportGenerator.LocalTime(DateTimeOffset.UtcNow).Year;
        try
        {
            var pdf = await store.ReadAsync(year, token);
            return pdf is null ? Redirect("sem-relatorio") : Pdf(context, year, pdf);
        }
        catch (Exception exception) when (!token.IsCancellationRequested)
        {
            logger.LogError(exception, "Falha ao baixar relatório anual.");
            return Redirect("indisponivel");
        }
    }

    private static IResult Pdf(HttpContext context, int year, byte[] content)
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.File(content, "application/pdf", $"agenexus-relatorio-{year}.pdf");
    }

    private static IResult Redirect(string status) => Results.LocalRedirect($"/relatorio-anual?status={status}");
}
