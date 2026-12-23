using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using AngleSharp.Dom;
using Soenneker.AngleSharp.Parser.Abstract;

namespace Soenneker.Finra.Runners.OpenApiClient.Utils;

internal sealed class ReferenceSource(ILogger<ReferenceSource> logger, IConfiguration configuration, IAngleSharpParser angleSharpParser)
{
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All
    })
    {
        DefaultRequestHeaders =
        {
            { "Accept", "application/json, application/yaml, text/yaml, */*" }
        },
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = 32 * 1024 * 1024
    };

    internal async Task<JsonObject> Load(CancellationToken token)
    {
        var uri = new Uri(configuration["Finra:ClientGenerationUrl"] ?? "https://developer.finra.org/docs");
        var parser = await angleSharpParser.Get(token);
        using var html = await parser.ParseDocumentAsync(await Get(uri, token), token);
        var catalog = new DatasetCatalog();
        var sections = html.QuerySelectorAll("[id^='query_api'][class*='dataset'],[id^='notification_api'][class*='dataset'],[id^='submission_api'][class*='dataset']");
        if (sections.Length == 0)
            throw new InvalidDataException("Missing Query API documentation.");

        foreach (IElement section in sections)
        {
            if (section.QuerySelector("table") == null)
                continue;

            if (section.Id?.StartsWith("notification_api", StringComparison.Ordinal) == true)
            {
                catalog.AddEvent(section);
                continue;
            }
            JsonObject? schema = null;
            foreach (var link in section.QuerySelectorAll("a[href]"))
            {
                if (!Uri.TryCreate(link.GetAttribute("href"), UriKind.Absolute, out Uri? target) ||
                    target.Scheme != "https" || !target.IsDefaultPort || target.UserInfo.Length != 0 ||
                    !(target.Host == "api.finra.org" && target.AbsolutePath.StartsWith("/metadata/group/", StringComparison.OrdinalIgnoreCase) ||
                      target.Host is "schemas.api.finra.org" or "static.rampweb.finra.org" && target.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)))
                    continue;
                try
                {
                    var payload = JsonNode.Parse(await Get(target, token)) as JsonObject;
                    if (payload?["fields"] is JsonArray || payload?["properties"] != null || payload?["items"] != null)
                    {
                        schema = payload;
                        break;
                    }
                }
                catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                {
                    logger.LogWarning("Schema unavailable at {Target}, trying documentation examples", target);
                }
            }
            if (section.Id?.StartsWith("submission_api", StringComparison.Ordinal) == true)
                catalog.AddFiling(section, schema);
            else
                catalog.Add(section, schema);
        }
        return catalog.Build();
    }

    private async Task<string> Get(Uri uri, CancellationToken token)
    {
        for (int attempt = 1; ; attempt++)
        {
            TimeSpan delay = TimeSpan.FromSeconds(Math.Pow(2, attempt) + Random.Shared.NextDouble());
            try
            {
                using HttpResponseMessage response = await Client.GetAsync(uri, token);
                if (response.Headers.RetryAfter is { } retry)
                    delay = retry.Delta ?? retry.Date - DateTimeOffset.UtcNow ?? delay;
                response.EnsureSuccessStatusCode();
                string text = await response.Content.ReadAsStringAsync(token);
                if (string.IsNullOrWhiteSpace(text))
                    throw new InvalidDataException($"Incomplete documentation at {uri}.");
                return text;
            }
            catch (Exception e) when (attempt < 4 && !token.IsCancellationRequested && e is
                (HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError }
                or TaskCanceledException or InvalidDataException))
            {
                if (delay > TimeSpan.FromMinutes(2))
                    throw;
                logger.LogWarning(e, "Retrying {Page} after attempt {Attempt}", uri, attempt);
                await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.FromSeconds(1), token);
            }
        }
    }
}






