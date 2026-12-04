using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace NeuralDamage.Infrastructure.Services.WebImages;

/// <summary>One news story a search found.</summary>
/// <param name="Source">Who ran it and how long ago, as the engine says it ("7 minutes ago | Sky Sports").</param>
public record NewsResult(string Title, string? Summary, string? Source, Uri Url);

/// <summary>
/// Current news, from the same self-hosted SearXNG as the picture search
/// (<c>categories=news</c>, the past week), so a bot can post about something
/// that really happened. It needs a news engine turned on there, such as
/// <c>bing news</c>; without one it finds nothing and the bots post without news.
/// </summary>
public class NewsSearch(HttpClient http, IOptions<ImageSearchOptions> options, ILogger<NewsSearch> logger)
{
    public const int MaxResults = 6;
    private const int MaxJsonBytes = 2 * 1024 * 1024;

    private readonly ImageSearchOptions _options = options.Value;

    public virtual bool IsEnabled => _options.Enabled;

    /// <summary>The newest stories for <paramref name="query"/>, best first; none when the search fails.</summary>
    public virtual async Task<IReadOnlyList<NewsResult>> SearchAsync(string query, CancellationToken ct = default)
    {
        query = query.Trim();
        if (!IsEnabled || query.Length == 0)
            return [];
        if (query.Length > SearxngImageSearch.MaxQueryLength)
            query = query[..SearxngImageSearch.MaxQueryLength];

        var url = new Uri(_options.BaseUri!, $"search?q={Uri.EscapeDataString(query)}&categories=news&format=json&time_range=week&safesearch=1");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.Timeout);
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxJsonBytes)
            {
                logger.LogWarning("News search answered {Status}", (int)response.StatusCode);
                return [];
            }
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
            var results = Parse(json.RootElement);
            logger.LogInformation("News search for {Query} found {Count} stories", query, results.Count);
            return results;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("News search took longer than {Seconds} s", _options.Timeout.TotalSeconds);
            return [];
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            logger.LogWarning("News search failed: {Reason}", ex.Message);
            return [];
        }
    }

    /// <summary>The stories in a SearXNG JSON answer, in its order, one per title.</summary>
    public static List<NewsResult> Parse(JsonElement root)
    {
        var results = new List<NewsResult>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("results", out var items) || items.ValueKind != JsonValueKind.Array)
            return results;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items.EnumerateArray())
        {
            if (results.Count >= MaxResults)
                break;
            var title = Text(item, "title")?.Trim();
            if (string.IsNullOrEmpty(title) || !seen.Add(title)
                || !Uri.TryCreate(Text(item, "url"), UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
                continue;
            results.Add(new NewsResult(Cut(title, 200)!, Cut(Text(item, "content")?.Trim(), 300), Cut(Text(item, "metadata")?.Trim(), 100), url));
        }
        return results;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Cut(string? text, int max) =>
        string.IsNullOrEmpty(text) ? null : text.Length > max ? text[..max] + "..." : text;
}
