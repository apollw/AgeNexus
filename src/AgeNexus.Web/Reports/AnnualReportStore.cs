using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace AgeNexus.Web.Reports;

internal sealed class AnnualReportStore(IHttpClientFactory clients, IConfiguration configuration)
{
    private const string Bucket = "annual-reports";
    private readonly SemaphoreSlim setup = new(1, 1);
    private bool ready;
    private Snapshot? latest;

    public bool IsConfigured =>
        StorageOrigin() is not null && !string.IsNullOrWhiteSpace(configuration["Supabase:ServiceRoleKey"]);

    public void Remember(int year, byte[] pdf) => Volatile.Write(ref latest, new Snapshot(year, pdf));

    public async Task SaveAsync(int year, byte[] pdf, CancellationToken token)
    {
        using var client = clients.CreateClient("AnnualReports");
        await EnsureBucketAsync(client, token);
        using var request = Request(HttpMethod.Post, $"object/{Bucket}/{year}.pdf");
        request.Headers.TryAddWithoutValidation("x-upsert", "true");
        request.Content = new ByteArrayContent(pdf);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        request.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.Zero };
        using var response = await client.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
    }

    public async Task<byte[]?> ReadAsync(int year, CancellationToken token)
    {
        if (Volatile.Read(ref latest) is { } snapshot && snapshot.Year == year)
            return snapshot.Pdf;
        if (!IsConfigured)
            return null;

        using var client = clients.CreateClient("AnnualReports");
        using var request = Request(HttpMethod.Get, $"object/authenticated/{Bucket}/{year}.pdf");
        using var response = await client.SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            var error = await response.Content.ReadFromJsonAsync<StorageError>(cancellationToken: token);
            if (error?.StatusCode == "404")
                return null;
        }
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(token);
    }

    private async Task EnsureBucketAsync(HttpClient client, CancellationToken token)
    {
        await setup.WaitAsync(token);
        try
        {
            if (ready)
                return;
            using var lookup = Request(HttpMethod.Get, $"bucket/{Bucket}");
            using var response = await client.SendAsync(lookup, token);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                using var create = Request(HttpMethod.Post, "bucket");
                create.Content = JsonContent.Create(new
                {
                    id = Bucket, name = Bucket, @public = false,
                    file_size_limit = 6 * 1024 * 1024,
                    allowed_mime_types = new[] { "application/pdf" }
                });
                using var created = await client.SendAsync(create, token);
                if (created.StatusCode != HttpStatusCode.Conflict)
                    created.EnsureSuccessStatusCode();
            }
            else
            {
                response.EnsureSuccessStatusCode();
            }
            ready = true;
        }
        finally
        {
            setup.Release();
        }
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var origin = StorageOrigin();
        var key = configuration["Supabase:ServiceRoleKey"]?.Trim();
        if (origin is null || string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException("O armazenamento de relatórios não está configurado.");

        var request = new HttpRequestMessage(method, new Uri(origin, $"storage/v1/{path}"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        request.Headers.TryAddWithoutValidation("apikey", key);
        return request;
    }

    private sealed record StorageError(string? StatusCode);
    private sealed record Snapshot(int Year, byte[] Pdf);

    private Uri? StorageOrigin() =>
        Uri.TryCreate(configuration["Supabase:Url"]?.Trim().TrimEnd('/'), UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps ? uri : null;
}
