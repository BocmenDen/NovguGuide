using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NovguGuide.Sdk.Example;

/// <summary>Документ источника: текст, который будет читать модель.</summary>
public sealed record SourceDoc(int Id, string Title, string Url, string Text);

/// <summary>Результат поиска в открытом источнике (Text — если источник сразу отдал текст страницы).</summary>
public sealed record SearchItem(string Title, string Url, string Passage, string? Text = null);

/// <summary>Исторический снимок PastVu рядом с объектом.</summary>
public sealed record HistoricalPhoto(long Cid, string Title, string YearText, int Year, string ImageUrl, string PageUrl);

/// <summary>
/// Бесплатные открытые источники без ключей (Википедия, КиберЛенинка, PastVu) и Tavily (бесплатный тариф, нужен ключ).
/// </summary>
public sealed partial class OpenSources(HttpClient http, string tavilyApiKey)
{
    // Википедия требует User-Agent с контактом/адресом проекта, иначе отвечает 429.
    private const string UserAgent = "NovguGuideSdkExample/1.0 (https://www.novsu.ru; educational prototype)";

    public bool HasTavily => !string.IsNullOrWhiteSpace(tavilyApiKey);

    /// <summary>Статья русской Википедии: поиск названия → полный текст (plain text).</summary>
    public async Task<SourceDoc?> WikipediaAsync(string query, int maxChars, CancellationToken ct)
    {
        var search = JsonNode.Parse(await GetAsync(
            "https://ru.wikipedia.org/w/api.php?action=query&list=search&format=json&srlimit=1&srsearch=" + Uri.EscapeDataString(query), ct));
        var title = search?["query"]?["search"]?[0]?["title"]?.GetValue<string>();
        if (title is null) return null;
        var page = JsonNode.Parse(await GetAsync(
            "https://ru.wikipedia.org/w/api.php?action=query&prop=extracts&explaintext=1&redirects=1&format=json&titles=" + Uri.EscapeDataString(title), ct))
            ?["query"]?["pages"]?.AsObject().FirstOrDefault().Value;
        var text = page?["extract"]?.GetValue<string>();
        return string.IsNullOrWhiteSpace(text) ? null
            : new SourceDoc(0, title + " — Википедия", "https://ru.wikipedia.org/wiki/" + Uri.EscapeDataString(title.Replace(' ', '_')), Cut(text, maxChars));
    }

    /// <summary>Поиск статей в Википедии (для режима агента).</summary>
    public async Task<string> WikiSearchAsync(string query, CancellationToken ct)
    {
        var json = JsonNode.Parse(await GetAsync(
            "https://ru.wikipedia.org/w/api.php?action=query&list=search&format=json&srlimit=6&srsearch=" + Uri.EscapeDataString(query), ct));
        var items = json?["query"]?["search"]?.AsArray() ?? [];
        return items.Count == 0 ? "Ничего не найдено"
            : string.Join("\n", items.Select(i => $"- {i?["title"]}: {StripHtml(i?["snippet"]?.GetValue<string>() ?? "")}"));
    }

    /// <summary>Tavily: веб-поиск, сразу возвращает очищенный текст страниц (1 кредит за запрос).</summary>
    public async Task<List<SearchItem>> TavilyAsync(string query, int maxResults, IEnumerable<string> excludeDomains, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.tavily.com/search");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tavilyApiKey);
        req.Content = JsonContent.Create(new
        {
            query, search_depth = "basic", max_results = maxResults, include_raw_content = true,
            exclude_domains = excludeDomains.ToArray(),
        });
        using var resp = await http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"Tavily {(int)resp.StatusCode}: {Cut(body, 200)}");
        return (JsonNode.Parse(body)?["results"]?.AsArray() ?? [])
            .Select(r => new SearchItem(r?["title"]?.GetValue<string>() ?? "", r?["url"]?.GetValue<string>() ?? "",
                r?["content"]?.GetValue<string>() ?? "", r?["raw_content"]?.GetValue<string>()))
            .Where(x => x.Url.Length > 0).ToList();
    }

    /// <summary>КиберЛенинка: поиск научных статей (бесплатно, без ключа).</summary>
    public async Task<List<SearchItem>> CyberLeninkaAsync(string query, int size, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://cyberleninka.ru/api/search");
        req.Headers.UserAgent.ParseAdd(UserAgent);
        req.Content = JsonContent.Create(new { mode = "articles", q = query, size, from = 0 });
        using var resp = await http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        return (JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct))?["articles"]?.AsArray() ?? [])
            .Select(a => new SearchItem(StripHtml(a?["name"]?.GetValue<string>() ?? ""),
                "https://cyberleninka.ru" + a?["link"]?.GetValue<string>(), StripHtml(a?["annotation"]?.GetValue<string>() ?? "")))
            .ToList();
    }

    /// <summary>Текст страницы без разметки (для КиберЛенинки — только тело статьи).</summary>
    public async Task<string> PageTextAsync(string url, int maxChars, CancellationToken ct)
    {
        var html = await GetAsync(url, ct);
        int body = html.IndexOf("itemprop=\"articleBody\"", StringComparison.Ordinal);
        if (body > 0) html = html[body..];
        return Cut(StripHtml(html), maxChars);
    }

    /// <summary>PastVu: исторические снимки рядом с точкой (бесплатно, без ключа).</summary>
    public async Task<List<HistoricalPhoto>> PastVuAsync(double lat, double lon, int limit, CancellationToken ct)
    {
        var p = Uri.EscapeDataString($$"""{"geo":[{{lat.ToString(System.Globalization.CultureInfo.InvariantCulture)}},{{lon.ToString(System.Globalization.CultureInfo.InvariantCulture)}}],"limit":{{limit}}}""");
        var json = JsonNode.Parse(await GetAsync("https://pastvu.com/api2?method=photo.giveNearestPhotos&params=" + p, ct));
        return (json?["result"]?["photos"]?.AsArray() ?? []).Select(x =>
        {
            int year = x?["year"]?.GetValue<int>() ?? 0;
            int year2 = x?["year2"]?.GetValue<int>() ?? year;
            var file = x?["file"]?.GetValue<string>() ?? "";
            long cid = x?["cid"]?.GetValue<long>() ?? 0;
            return new HistoricalPhoto(cid, x?["title"]?.GetValue<string>() ?? "", year2 != year ? $"{year}–{year2}" : $"{year}", year,
                "https://pastvu.com/_p/d/" + file, "https://pastvu.com/p/" + cid);
        }).Where(x => x.Cid > 0).ToList();
    }

    private async Task<string> GetAsync(string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(UserAgent);
        using var resp = await http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    public static string Cut(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    public static string StripHtml(string html)
    {
        html = ScriptRe().Replace(html, " ");
        html = TagRe().Replace(html, " ");
        return SpaceRe().Replace(WebUtility.HtmlDecode(html), " ").Trim();
    }

    [GeneratedRegex(@"<(script|style)[^>]*>.*?</\1>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ScriptRe();
    [GeneratedRegex("<[^>]+>")]
    private static partial Regex TagRe();
    [GeneratedRegex(@"\s+")]
    private static partial Regex SpaceRe();
}
