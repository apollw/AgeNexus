using System.Diagnostics;
using System.Text.Json;
using AgeNexus.Application.Queries;
using AgeNexus.Domain.Matches;
using AgeNexus.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AgeNexus.Web.Reports;

internal sealed class AnnualReportGenerator(IConfiguration configuration, ILogger<AnnualReportGenerator> logger)
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/Fortaleza");
    private readonly SemaphoreSlim gate = new(1, 1);
    private DateTimeOffset nextEmission;

    public static DateTimeOffset LocalTime(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, Zone);

    public async Task<(int Year, byte[] Bytes)?> GenerateAsync(
        AgeNexusDbContext database, IRankingQueryService rankings, IGeneralStatisticsQueryService statistics,
        AnnualReportStore store, CancellationToken token)
    {
        if (!await gate.WaitAsync(0, token))
            return null;

        try
        {
            var now = DateTimeOffset.UtcNow;
            if (now < nextEmission)
                return null;
            nextEmission = now.AddMinutes(1);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var ct = timeout.Token;
            var local = LocalTime(now);
            var january = new DateTime(local.Year, 1, 1);
            var since = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(january, Zone));

            var rows = await (
                from match in database.Matches.AsNoTracking()
                where match.Status == MatchStatus.Validated && match.PlayedAtUtc >= since && match.PlayedAtUtc <= now
                join map in database.MapDefinitions.AsNoTracking()
                    on match.MapDefinitionId equals (Guid?)map.Id into maps
                from map in maps.DefaultIfEmpty()
                from team in match.Teams
                from participant in team.Participants
                join player in database.PlayerProfiles.AsNoTracking()
                    on participant.PlayerProfileId equals (Guid?)player.Id into players
                from player in players.DefaultIfEmpty()
                join ai in database.AiDifficulties.AsNoTracking()
                    on participant.AiDifficultyId equals (Guid?)ai.Id into difficulties
                from ai in difficulties.DefaultIfEmpty()
                orderby match.PlayedAtUtc, match.Id, team.Position, participant.Id
                select new
                {
                    match.Id, match.PlayedAtUtc, match.GameMode, Map = map == null ? null : map.Name,
                    team.Position, team.Result,
                    Name = player != null ? player.DisplayName : ai != null ? ai.Name : null,
                    IsAi = participant.Type == ParticipantType.ArtificialIntelligence
                }).ToArrayAsync(ct);
            var matches = rows.GroupBy(row => new { row.Id, row.PlayedAtUtc, row.GameMode, row.Map })
                .Select(group => new
                {
                    Date = LocalTime(group.Key.PlayedAtUtc).ToString("dd/MM/yyyy HH:mm"),
                    Mode = group.Key.GameMode.ToString(),
                    Map = group.Key.Map ?? "Mapa não informado",
                    Teams = group.GroupBy(row => new { row.Position, row.Result })
                        .Select(team => new
                        {
                            team.Key.Position, Result = team.Key.Result.ToString(),
                            Players = team.Select(row => (row.IsAi ? "IA: " : "") + (row.Name ?? "Participante"))
                        })
                }).ToArray();

            var dashboard = await rankings.GetDashboardAsync(limit: 500, cancellationToken: ct);
            var records = await statistics.GetAsync(leadersPerBoard: 1, cancellationToken: ct);
            var payload = new
            {
                local.Year,
                Issued = local.ToString("dd/MM/yyyy HH:mm zzz"),
                Matches = matches,
                Records = records.Boards
                    .Where(board => board.Entries.Count > 0)
                    .Select(board => new
                    {
                        board.Category, board.Title, board.IsNegative, Kind = board.ValueKind.ToString(),
                        Leader = board.Entries.First().DisplayName, board.Entries.First().Value
                    }),
                Boards = new[]
                {
                    Board("Geral competitivo", dashboard.GeneralCompetitive),
                    Board("Carreira", dashboard.Career),
                    Board("Desempenho das IAs", dashboard.AiPerformance, true),
                    Board("Equipes fixas", dashboard.TeamLineup),
                    Board("Clãs", dashboard.ClanCompetitive)
                }
            };
            var bytes = await RenderAsync(payload, ct);
            token.ThrowIfCancellationRequested();
            store.Remember(local.Year, bytes);
            if (store.IsConfigured)
            {
                try
                {
                    await store.SaveAsync(local.Year, bytes, ct);
                }
                catch (Exception exception) when (!token.IsCancellationRequested)
                {
                    logger.LogWarning(exception, "PDF gerado; não foi possível salvar a cópia no Supabase.");
                }
            }
            return (local.Year, bytes);
        }
        finally
        {
            gate.Release();
        }
    }

    private static object Board(string title, IReadOnlyCollection<RankingEntry> entries, bool ai = false) =>
        new { Title = title, IsAi = ai, Entries = entries.Select(entry => new
        {
            entry.Position, entry.DisplayName, entry.Score, entry.ValidatedMatches, entry.IsProvisional, entry.MvpAwards
        }) };

    private async Task<byte[]> RenderAsync(object payload, CancellationToken token)
    {
        var folder = Directory.CreateTempSubdirectory("agenexus-report-");
        try
        {
            var input = Path.Combine(folder.FullName, "input.json");
            var output = Path.Combine(folder.FullName, "report.pdf");
            await using (var stream = File.Create(input))
                await JsonSerializer.SerializeAsync(stream, payload, cancellationToken: token);

            var start = new ProcessStartInfo(configuration["AnnualReports:PythonExecutable"] ?? "python3")
            {
                UseShellExecute = false
            };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Reports", "annual_report.py"));
            start.ArgumentList.Add(input);
            start.ArgumentList.Add(output);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Gerador de PDF indisponível.");
            try
            {
                await process.WaitForExitAsync(token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
                throw;
            }
            if (process.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length > 6 * 1024 * 1024)
                throw new InvalidOperationException("A geração do PDF falhou ou excedeu o tamanho permitido.");
            return await File.ReadAllBytesAsync(output, token);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
