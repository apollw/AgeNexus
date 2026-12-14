using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using AgeNexus.Infrastructure;
using AgeNexus.Application;
using AgeNexus.Infrastructure.Persistence;
using AgeNexus.Web.Components;
using AgeNexus.Web.Competition;
using AgeNexus.Web.Identity;
using AgeNexus.Web.Clans;
using AgeNexus.Web.Reports;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options => options.TimestampFormat = "HH:mm:ss ");

builder.Services.AddAgeNexusApplication();
builder.Services.AddAgeNexusInfrastructure(builder.Configuration);
builder.Services.AddHttpClient("AnnualReports", client => client.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<AnnualReportStore>();
builder.Services.AddSingleton<AnnualReportGenerator>();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<AuthenticationStateProvider, HttpContextAuthenticationStateProvider>();
builder.Services.AddCascadingAuthenticationState();

if (builder.Environment.IsDevelopment())
{
    var keyDirectory = new DirectoryInfo(Path.Combine(builder.Environment.ContentRootPath, ".keys"));
    builder.Services
        .AddDataProtection()
        .SetApplicationName("AgeNexus")
        .PersistKeysToFileSystem(keyDirectory);
}

if (!builder.Environment.IsDevelopment())
{
    builder.Services.PostConfigure<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>(
        Microsoft.AspNetCore.Identity.IdentityConstants.ApplicationScheme,
        options => options.Cookie.SecurePolicy = CookieSecurePolicy.Always);
    builder.Services.PostConfigure<Microsoft.AspNetCore.Antiforgery.AntiforgeryOptions>(
        options => options.Cookie.SecurePolicy = CookieSecurePolicy.Always);
}

var app = builder.Build();

if (args.Contains("--diagnose-general-statistics", StringComparer.OrdinalIgnoreCase))
{
    await using var scope = app.Services.CreateAsyncScope();
    var statistics = scope.ServiceProvider
        .GetRequiredService<AgeNexus.Application.Queries.IGeneralStatisticsQueryService>();
    var dashboard = await statistics.GetAsync();
    Console.WriteLine(
        $"Partidas={dashboard.MatchesWithStatistics}; Jogadores={dashboard.PlayersWithStatistics}; " +
        $"Linhas={dashboard.StatisticRows}; Rankings={dashboard.Boards.Count}; " +
        $"ComLider={dashboard.Boards.Count(x => x.Entries.Count > 0)}");
    return;
}

if (args.Contains("--finalize-latest-match", StringComparer.OrdinalIgnoreCase))
{
    await using var scope = app.Services.CreateAsyncScope();
    var database = scope.ServiceProvider.GetRequiredService<AgeNexusDbContext>();
    var reportId = await database.MatchStatisticsReports.AsNoTracking()
        .OrderByDescending(x => x.CreatedAtUtc)
        .Select(x => (Guid?)x.Id)
        .FirstOrDefaultAsync();
    if (!reportId.HasValue)
    {
        Console.WriteLine("Nenhum relatório encontrado.");
        return;
    }

    var performance = scope.ServiceProvider
        .GetRequiredService<AgeNexus.Application.MatchPerformance.IPerformanceStatisticsService>();
    var result = await performance.FinalizeAsync(reportId.Value);
    Console.WriteLine(result.Succeeded
        ? $"Relatório {reportId} finalizado com sucesso."
        : $"Falha ao finalizar relatório {reportId}: {result.ErrorCode}.");
    return;
}

if (args.Contains("--diagnose-latest-match", StringComparer.OrdinalIgnoreCase))
{
    await using var scope = app.Services.CreateAsyncScope();
    var database = scope.ServiceProvider.GetRequiredService<AgeNexusDbContext>();
    var match = await database.Matches.AsNoTracking()
        .OrderByDescending(x => x.PlayedAtUtc)
        .FirstOrDefaultAsync();
    if (match is null)
    {
        Console.WriteLine("Nenhuma partida encontrada.");
        return;
    }

    var report = await database.MatchStatisticsReports.AsNoTracking()
        .SingleOrDefaultAsync(x => x.MatchId == match.Id);
    var statisticCount = report is null
        ? 0
        : await database.PlayerMatchStatistics.AsNoTracking().CountAsync(x => x.ReportId == report.Id);
    var scoreCount = report is null
        ? 0
        : await database.PlayerPerformanceScores.AsNoTracking().CountAsync(x => x.ReportId == report.Id);
    Console.WriteLine(
        $"Partida={match.Id}; MatchStatus={match.Status}; Report={report?.Id}; " +
        $"ReportStatus={report?.Status}; Estatísticas={statisticCount}; Scores={scoreCount}");
    return;
}

if (args.Contains("--sync-aoe2-catalog", StringComparer.OrdinalIgnoreCase))
{
    await using var scope = app.Services.CreateAsyncScope();
    var catalog = scope.ServiceProvider.GetRequiredService<AgeNexus.Application.GameCatalog.ICatalogSetupService>();
    var result = await catalog.SyncAge2DefinitiveEditionAsync();
    Console.WriteLine(result.Succeeded
        ? $"Catálogo AoE II: DE sincronizado: {result.TotalCivilizations} civilizações, {result.TotalMaps} mapas e {result.TotalAiDifficulties} dificuldades de IA."
        : $"Falha ao sincronizar catálogo AoE II: DE: {result.ErrorCode}.");
    return;
}

if (!app.Environment.IsDevelopment())
{
    await using var migrationScope = app.Services.CreateAsyncScope();
    var database = migrationScope.ServiceProvider.GetRequiredService<AgeNexusDbContext>();
    await database.Database.MigrateAsync();
    var catalog = migrationScope.ServiceProvider.GetRequiredService<AgeNexus.Application.GameCatalog.ICatalogSetupService>();
    var syncResult = await catalog.SyncAge2DefinitiveEditionAsync();
    if (!syncResult.Succeeded)
    {
        app.Logger.LogWarning("Não foi possível sincronizar o catálogo AoE II: DE: {ErrorCode}", syncResult.ErrorCode);
    }
}

await using (var identityScope = app.Services.CreateAsyncScope())
{
    var accounts = identityScope.ServiceProvider.GetRequiredService<AgeNexus.Infrastructure.Identity.AccountService>();
    await accounts.EnsureAdministratorRoleAsync();
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    context.Response.Headers["Content-Security-Policy"] = "frame-ancestors 'self'; object-src 'none'; base-uri 'self'";
    await next(context);
});
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
app.MapGet("/health/database", async (AgeNexusDbContext database, CancellationToken cancellationToken) =>
    await database.Database.CanConnectAsync(cancellationToken)
        ? Results.Ok(new { status = "healthy", database = "postgresql" })
        : Results.StatusCode(StatusCodes.Status503ServiceUnavailable));
app.MapAgeNexusAccountEndpoints();
app.MapAgeNexusClanEndpoints();
app.MapAgeNexusMatchEndpoints();
app.MapAnnualReports();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();

public partial class Program;
