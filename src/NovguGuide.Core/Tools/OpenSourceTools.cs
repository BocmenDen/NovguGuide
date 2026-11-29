using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using NovguGuide.Core.Models;

namespace NovguGuide.Core.Tools;

/// <summary>
/// Инструменты, которые LLM может вызывать (function calling): поиск в открытых источниках.
/// Каждый инструмент возвращает обычный текст — его модель и читает.
/// </summary>
public sealed partial class OpenSourceTools(HttpClient http, GuideOptions options)
{
    private const int MaxChars = 6000;
    private const string UserAgent = "NovguGuideDemo/0.1 (https://www.novsu.ru; educational prototype) dotnet-HttpClient";

    /// <summary>Описание инструментов в формате OpenAI tools.</summary>
    public static JsonArray Definitions() =>
    [
        Tool("web_search", "Поиск в интернете через Яндекс. Возвращает заголовки, адреса и фрагменты страниц.",
            new JsonObject { ["query"] = Str("Поисковый запрос на русском") }, ["query"]),
        Tool("wiki_search", "Поиск статей в русской Википедии. Возвращает названия статей и фрагменты.",
            new JsonObject { ["query"] = Str("Что искать") }, ["query"]),
        Tool("wiki_page", "Текст статьи русской Википедии по точному названию (начало статьи, до 6000 символов).",
            new JsonObject { ["title"] = Str("Точное название статьи") }, ["title"]),
        Tool("fetch_url", "Загрузить веб-страницу и вернуть её текст без разметки (до 6000 символов).",
            new JsonObject { ["url"] = Str("Адрес страницы http(s)://") }, ["url"]),
    ];

    public async Task<string> InvokeAsync(string name, string argumentsJson, CancellationToken ct)
    {
        try
        {
            var args = JsonNode.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson)!.AsObject();
            string Arg(string key) => args[key]?.GetValue<string>() ?? throw new ArgumentException($"нет аргумента {key}");
            return name switch
            {
                "web_search" => await WebSearchAsync(Arg("query"), ct),
                "wiki_search" => await WikiSearchAsync(Arg("query"), ct),
                "wiki_page" => await WikiPageAsync(Arg("title"), ct),
                "fetch_url" => await FetchUrlAsync(Arg("url"), ct),
                _ => $"Ошибка: неизвестный инструмент {name}",
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"Ошибка инструмента {name}: {ex.Message}";
        }
    }

    /// <summary>Один результат веб-поиска.</summary>
    public sealed record SearchItem(string Title, string Url, string Passage, string? Text = null);

    // --- Yandex Search API: веб-поиск (v2, ответ — XML в base64) ---
    public async Task<string> WebSearchAsync(string query, CancellationToken ct)
    {
        try
        {
            var items = await WebSearchItemsAsync(query, ct);
            if (items.Count == 0) return "Ничего не найдено";
            var sb = new StringBuilder();
            int n = 0;
            foreach (var it in items) sb.AppendLine($"{++n}. {it.Title}\n   {it.Url}\n   {it.Passage}");
            return Cut(sb.ToString(), MaxChars);
        }
        catch (HttpRequestException ex)
        {
            return "Ошибка веб-поиска: " + ex.Message;
        }
    }

    /// <summary>Веб-поиск Яндекса в виде списка (для сбора источников кодом).</summary>
    public async Task<List<SearchItem>> WebSearchItemsAsync(string query, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://searchapi.api.cloud.yandex.net/v2/web/search");
        req.Headers.Authorization = new AuthenticationHeaderValue("Api-Key", options.YandexApiKey);
        req.Content = JsonContent.Create(new
        {
            query = new { searchType = "SEARCH_TYPE_RU", queryText = query },
            folderId = options.YandexFolderId,
            responseFormat = "FORMAT_XML",
            groupSpec = new { groupMode = "GROUP_MODE_DEEP", groupsOnPage = "8", docsInGroup = "1" },
            l10n = "LOCALIZATION_RU",
        });
        using var resp = await http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"{(int)resp.StatusCode} {Cut(body, 300)}");

        var raw = JsonNode.Parse(body)?["rawData"]?.GetValue<string>();
        if (raw is null) return [];
        var xml = XDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(raw)));

        var items = new List<SearchItem>();
        foreach (var docEl in xml.Descendants("doc"))
        {
            var url = docEl.Element("url")?.Value ?? "";
            var title = docEl.Element("title")?.Value ?? ""; // XElement.Value склеивает текст из <hlword>
            var passages = string.Join(" … ", docEl.Descendants("passage").Select(p => p.Value));
            if (string.IsNullOrEmpty(passages)) passages = docEl.Element("headline")?.Value ?? "";
            items.Add(new SearchItem(title, url, passages));
        }
        return items;
    }

    /// <summary>Полный текст статьи Википедии (title, url, text) или null.</summary>
    public async Task<(string Title, string Url, string Text)?> WikiArticleAsync(string query, int maxChars, CancellationToken ct)
    {
        // Сначала поиск (название статьи может отличаться: «Софийский собор (Великий Новгород)»).
        var searchUrl = $"https://ru.wikipedia.org/w/api.php?action=query&list=search&format=json&srlimit=1&srsearch={Uri.EscapeDataString(query)}";
        var title = JsonNode.Parse(await GetStringAsync(searchUrl, ct))?["query"]?["search"]?[0]?["title"]?.GetValue<string>();
        if (title is null) return null;
        var url = "https://ru.wikipedia.org/w/api.php?action=query&prop=extracts&explaintext=1&redirects=1&format=json&titles="
                  + Uri.EscapeDataString(title);
        var page = JsonNode.Parse(await GetStringAsync(url, ct))?["query"]?["pages"]?.AsObject().FirstOrDefault().Value;
        var text = page?["extract"]?.GetValue<string>();
        return string.IsNullOrWhiteSpace(text) ? null : (title, WikiUrl(title), Cut(text, maxChars));
    }

    /// <summary>Текст веб-страницы без разметки, до maxChars символов.</summary>
    public async Task<string> PageTextAsync(string url, int maxChars, CancellationToken ct)
    {
        var html = await GetStringAsync(url, ct);
        // КиберЛенинка: берём только текст статьи (без меню, рекламы и списка похожих статей).
        int body = html.IndexOf("itemprop=\"articleBody\"", StringComparison.Ordinal);
        if (body > 0) html = html[body..];
        return Cut(StripHtml(html), maxChars);
    }

    public bool HasTavily => !string.IsNullOrWhiteSpace(options.TavilyApiKey);

    /// <summary>
    /// Веб-поиск Tavily (сделан для LLM-агентов): сразу возвращает очищенный текст страниц.
    /// Бесплатный тариф — 1000 кредитов в месяц, обычный поиск — 1 кредит.
    /// </summary>
    public async Task<List<SearchItem>> TavilySearchAsync(string query, int maxResults, IEnumerable<string> excludeDomains, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.tavily.com/search");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.TavilyApiKey);
        req.Content = JsonContent.Create(new
        {
            query,
            search_depth = "basic",
            max_results = maxResults,
            include_raw_content = true,
            exclude_domains = excludeDomains.ToArray(),
        });
        using var resp = await http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"Tavily {(int)resp.StatusCode} {Cut(body, 200)}");
        var items = new List<SearchItem>();
        foreach (var r in JsonNode.Parse(body)?["results"]?.AsArray() ?? [])
        {
            var url = r?["url"]?.GetValue<string>() ?? "";
            var title = r?["title"]?.GetValue<string>() ?? url;
            var snippet = r?["content"]?.GetValue<string>() ?? "";
            var raw = r?["raw_content"]?.GetValue<string>();
            if (url.Length > 0) items.Add(new SearchItem(title, url, snippet, raw));
        }
        return items;
    }

    /// <summary>
    /// Поиск научных статей в КиберЛенинке — бесплатно и без ключа.
    /// Для исторического гида это лучше обычного веб-поиска: музейные, археологические, реставрационные работы.
    /// </summary>
    public async Task<List<SearchItem>> CyberLeninkaSearchAsync(string query, int size, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://cyberleninka.ru/api/search");
        req.Headers.UserAgent.ParseAdd(UserAgent);
        req.Content = JsonContent.Create(new { mode = "articles", q = query, size, from = 0 });
        using var resp = await http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
        var items = new List<SearchItem>();
        foreach (var a in json?["articles"]?.AsArray() ?? [])
        {
            var title = StripHtml(a?["name"]?.GetValue<string>() ?? "");
            var link = a?["link"]?.GetValue<string>() ?? "";
            var annotation = StripHtml(a?["annotation"]?.GetValue<string>() ?? "");
            if (link.Length > 0) items.Add(new SearchItem(title, "https://cyberleninka.ru" + link, annotation));
        }
        return items;
    }

    // --- Википедия (MediaWiki API) ---
    public async Task<string> WikiSearchAsync(string query, CancellationToken ct)
    {
        var url = $"https://ru.wikipedia.org/w/api.php?action=query&list=search&format=json&srlimit=6&srsearch={Uri.EscapeDataString(query)}";
        var json = JsonNode.Parse(await GetStringAsync(url, ct));
        var items = json?["query"]?["search"]?.AsArray();
        if (items is null || items.Count == 0) return "Ничего не найдено";
        var sb = new StringBuilder();
        foreach (var it in items)
        {
            var title = it?["title"]?.GetValue<string>();
            var snippet = StripHtml(it?["snippet"]?.GetValue<string>() ?? "");
            sb.AppendLine($"- {title}: {snippet}\n  {WikiUrl(title!)}");
        }
        return sb.ToString();
    }

    public async Task<string> WikiPageAsync(string title, CancellationToken ct)
    {
        var url = "https://ru.wikipedia.org/w/api.php?action=query&prop=extracts&explaintext=1&redirects=1&format=json&titles="
                  + Uri.EscapeDataString(title);
        var pages = JsonNode.Parse(await GetStringAsync(url, ct))?["query"]?["pages"]?.AsObject();
        var page = pages?.FirstOrDefault().Value;
        var text = page?["extract"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(text)) return $"Статья «{title}» не найдена";
        var realTitle = page!["title"]!.GetValue<string>();
        return $"Источник: {WikiUrl(realTitle)}\n{Cut(text, MaxChars)}";
    }

    public async Task<string> FetchUrlAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            return "Ошибка: нужен адрес http(s)";
        var html = await GetStringAsync(uri.ToString(), ct);
        return Cut(StripHtml(html), MaxChars);
    }

    private async Task<string> GetStringAsync(string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(UserAgent);
        using var resp = await http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct);
    }

    private static string WikiUrl(string title) => "https://ru.wikipedia.org/wiki/" + Uri.EscapeDataString(title.Replace(' ', '_'));

    private static string StripHtml(string html)
    {
        html = ScriptRe().Replace(html, " ");
        html = TagRe().Replace(html, " ");
        html = WebUtility.HtmlDecode(html);
        return SpaceRe().Replace(html, " ").Trim();
    }

    private static string Cut(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    private static JsonObject Str(string description) => new() { ["type"] = "string", ["description"] = description };

    private static JsonObject Tool(string name, string description, JsonObject props, string[] required) => new()
    {
        ["type"] = "function",
        ["function"] = new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["parameters"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = props,
                ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()),
            },
        },
    };

    [GeneratedRegex(@"<(script|style)[^>]*>.*?</\1>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ScriptRe();
    [GeneratedRegex("<[^>]+>")]
    private static partial Regex TagRe();
    [GeneratedRegex(@"\s+")]
    private static partial Regex SpaceRe();
}
