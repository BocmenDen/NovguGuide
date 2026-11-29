using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NovguGuide.Guide.Providers.Real;

/// <summary>Результат поиска Tavily: адрес, заголовок, короткий фрагмент и оценка.</summary>
public sealed record TavilyHit(string Url, string Title, string Content, double Score, string Query);

/// <summary>Текст страницы из Tavily extract.</summary>
public sealed record TavilyPage(string Url, string RawContent);

/// <summary>Ответ с отметкой «из кэша» и временем исходного запроса (для честных замеров).</summary>
public sealed record TavilyResult<T>(T Value, double Seconds, bool Cached);

/// <summary>
/// Tavily (бесплатный тариф: 1000 кредитов в месяц): search basic = 1 кредит, extract = 1 кредит на 5 адресов.
/// Ключ берётся только из конфигурации и никуда не пишется. Ответы кэшируются в памяти и, если задан каталог,
/// на диске — повторный запрос того же объекта не тратит кредиты.
/// </summary>
public sealed class TavilySource(HttpClient http, string apiKey, string? cacheDir = null, string baseUrl = "https://api.tavily.com")
{
    public const string Name = "tavily";
    public bool IsConfigured => !string.IsNullOrWhiteSpace(apiKey);

    /// <summary>Агрегаторы туров, соцсети и видео — не источники для карточки.</summary>
    public static readonly string[] ExcludeDomains =
    [
        "tripadvisor.ru", "tripadvisor.com", "youtube.com", "vk.com", "ok.ru", "booking.com", "ostrovok.ru", "tutu.ru", "dzen.ru",
        "sputnik8.com", "putevka.com", "tonkosti.ru", "tripster.ru", "101hotels.com", "travelask.ru", "instagram.com", "pinterest.com",
        "kudago.com", "yandex.ru", "dic.academic.ru", "wikiwand.com",
    ];

    readonly ConcurrentDictionary<string, JsonNode> memory = new();

    public async Task<TavilyResult<List<TavilyHit>>> SearchAsync(string query, int maxResults, CancellationToken ct, int timeoutSeconds = 8)
    {
        var body = new JsonObject
        {
            ["query"] = query, ["search_depth"] = "basic", ["max_results"] = maxResults, ["include_raw_content"] = false,
            ["exclude_domains"] = new JsonArray(ExcludeDomains.Select(d => (JsonNode)d).ToArray()),
        };
        var (node, sec, cached) = await CallAsync("search", body, timeoutSeconds, ct);
        var hits = node["results"]?.AsArray().Select(r => new TavilyHit(
            r!["url"]?.GetValue<string>() ?? "", r["title"]?.GetValue<string>() ?? "", r["content"]?.GetValue<string>() ?? "",
            r["score"]?.GetValue<double>() ?? 0, query)).Where(h => h.Url.Length > 0).ToList() ?? [];
        return new(hits, sec, cached);
    }

    public async Task<TavilyResult<List<TavilyPage>>> ExtractAsync(IReadOnlyList<string> urls, CancellationToken ct, int timeoutSeconds = 7)
    {
        if (urls.Count == 0) return new([], 0, true);
        var body = new JsonObject
        {
            ["urls"] = new JsonArray(urls.Select(u => (JsonNode)u).ToArray()), ["extract_depth"] = "basic", ["format"] = "text",
        };
        var (node, sec, cached) = await CallAsync("extract", body, timeoutSeconds, ct);
        var pages = node["results"]?.AsArray().Select(r => new TavilyPage(r!["url"]?.GetValue<string>() ?? "", r["raw_content"]?.GetValue<string>() ?? ""))
            .Where(p => p.Url.Length > 0).ToList() ?? [];
        return new(pages, sec, cached);
    }

    async Task<(JsonNode Node, double Seconds, bool Cached)> CallAsync(string endpoint, JsonObject body, int timeoutSeconds, CancellationToken ct)
    {
        if (!IsConfigured) throw ProviderException.NotConfigured(Name, "Ключ Tavily не задан (Guide:Fast:TavilyApiKey).");
        var json = body.ToJsonString();
        var key = endpoint + "-" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(json)))[..16].ToLowerInvariant();
        if (memory.TryGetValue(key, out var hit)) return (hit, hit["_sec"]?.GetValue<double>() ?? 0, true);
        var path = cacheDir is null ? null : Path.Combine(cacheDir, key + ".json");
        if (path is not null && File.Exists(path))
        {
            var disk = JsonNode.Parse(await File.ReadAllTextAsync(path, ct))!;
            memory[key] = disk;
            return (disk, disk["_sec"]?.GetValue<double>() ?? 0, true);
        }
        var started = System.Diagnostics.Stopwatch.StartNew();
        var node = await HttpJson.SendAsync(http, Name, () =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl.TrimEnd('/')}/{endpoint}") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            req.Headers.Authorization = new("Bearer", apiKey);
            return req;
        }, timeoutSeconds, ct);
        var sec = Math.Round(started.Elapsed.TotalSeconds, 2);
        node["_sec"] = sec;
        memory[key] = node;
        if (path is not null)
        {
            Directory.CreateDirectory(cacheDir!);
            await File.WriteAllTextAsync(path, node.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }), ct);
        }
        return (node, sec, false);
    }
}
