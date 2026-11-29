using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovguGuide.Guide.Contracts;
using NovguGuide.Sdk.Yandex;

namespace NovguGuide.Guide.Providers.Real;

/// <summary>
/// Википедия (бесплатно): статья по ссылке из каталога (тег OSM <c>wikipedia</c>) или по поиску названия,
/// если заголовок найденной статьи действительно совпадает с названием объекта. Текст — plain extract (CC BY-SA).
/// </summary>
public sealed class WikipediaSource(HttpClient http, GuideOptions options) : ISourceProvider
{
    public string Name => "wikipedia";
    public bool IsPaid => false;

    public async Task<IReadOnlyList<SourceDocument>> FindAsync(ObjectRef obj, string language, CancellationToken ct)
    {
        var lang = LangOf(language);
        string? title = null;
        var tagged = obj.SourceRefs.FirstOrDefault(r => r.StartsWith("wikipedia:", StringComparison.Ordinal));
        if (tagged is not null)
        {
            var parts = tagged["wikipedia:".Length..].Split(':', 2);
            if (parts.Length == 2) { lang = parts[0]; title = parts[1]; }
        }
        var api = $"https://{lang}.wikipedia.org/w/api.php";
        if (title is null)
        {
            var q = $"{api}?action=query&list=search&srlimit=3&format=json&formatversion=2&srsearch={HttpJson.Q(obj.Name + " Новгород")}";
            var s = await HttpJson.GetAsync(http, Name, q, options.Sources.TimeoutSeconds, ct);
            title = s["query"]?["search"]?.AsArray()
                .Select(x => x!["title"]!.GetValue<string>())
                .FirstOrDefault(t => new[] { obj.Name }.Concat(obj.Aliases).Any(n => TextNorm.MatchScore(n, t) >= 0.6));
            if (title is null) return [];
        }

        var url = $"{api}?action=query&prop=extracts|info&inprop=url&explaintext=1&exsectionformat=plain&redirects=1&format=json&formatversion=2&titles={HttpJson.Q(title)}";
        var root = await HttpJson.GetAsync(http, Name, url, options.Sources.TimeoutSeconds, ct);
        var page = root["query"]?["pages"]?.AsArray().FirstOrDefault();
        var text = page?["extract"]?.GetValue<string>();
        var pageUrl = page?["fullurl"]?.GetValue<string>();
        if (page?["missing"] is not null || string.IsNullOrWhiteSpace(text) || pageUrl is null) return [];
        return
        [
            new SourceDocument(new Source
            {
                Url = pageUrl, Title = page!["title"]!.GetValue<string>(), Publisher = $"Википедия ({lang}), CC BY-SA 4.0",
                RetrievedAt = DateTimeOffset.UtcNow,
            }, Regex.Replace(text, @"\n{3,}", "\n\n"), Tier: 2),
        ];
    }

    internal static string LangOf(string bcp47) => bcp47.Split('-')[0].ToLowerInvariant() is { Length: >= 2 and <= 3 } l ? l : "ru";
}

/// <summary>
/// Викиданные (бесплатно, CC0): структурированная справка по Q-ID из каталога — описание, дата создания (P571),
/// объект культурного наследия (P1435). Без Q-ID ничего не возвращает (ID не угадываем).
/// </summary>
public sealed class WikidataSource(HttpClient http, GuideOptions options) : ISourceProvider
{
    public string Name => "wikidata";
    public bool IsPaid => false;

    public async Task<IReadOnlyList<SourceDocument>> FindAsync(ObjectRef obj, string language, CancellationToken ct)
    {
        var qid = obj.SourceRefs.Where(r => r.StartsWith("wikidata:", StringComparison.Ordinal)).Select(r => r["wikidata:".Length..])
            .FirstOrDefault(q => Regex.IsMatch(q, @"^Q\d{1,12}$"));
        if (qid is null) return [];
        var lang = WikipediaSource.LangOf(language);
        var root = await HttpJson.GetAsync(http, Name, $"https://www.wikidata.org/wiki/Special:EntityData/{qid}.json", options.Sources.TimeoutSeconds, ct);
        var e = root["entities"]?[qid];
        if (e is null) return [];
        string? Label(string field) => e[field]?[lang]?["value"]?.GetValue<string>() ?? e[field]?["en"]?["value"]?.GetValue<string>();
        var label = Label("labels") ?? obj.Name;
        var lines = new List<string>();
        if (Label("descriptions") is { } d) lines.Add($"{label} — {d}.");
        foreach (var claim in e["claims"]?["P571"]?.AsArray() ?? [])
            if (claim?["mainsnak"]?["datavalue"]?["value"]?["time"]?.GetValue<string>() is { } t && Regex.Match(t, @"^([+-]\d{1,4})") is { Success: true } m)
            {
                var precision = claim["mainsnak"]!["datavalue"]!["value"]!["precision"]?.GetValue<int>() ?? 9;
                int year = int.Parse(m.Groups[1].Value);
                lines.Add(precision <= 7 ? $"Дата создания (Викиданные): {(year + 99) / 100} век." : $"Дата создания (Викиданные): {year} год.");
            }
        if (e["claims"]?["P1435"] is JsonArray heritage && heritage.Count > 0) lines.Add("В Викиданных отмечен статус объекта культурного наследия.");
        if (e["aliases"]?[lang] is JsonArray al && al.Count > 0)
            lines.Add("Другие названия: " + string.Join("; ", al.Select(a => a!["value"]!.GetValue<string>()).Take(5)) + ".");
        var text = string.Join(" ", lines);
        if (text.Length < 40) return [];
        return
        [
            new SourceDocument(new Source
            {
                Url = $"https://www.wikidata.org/wiki/{qid}", Title = $"{label} — Викиданные", Publisher = "Викиданные (CC0)",
                RetrievedAt = DateTimeOffset.UtcNow,
            }, text, Tier: 2),
        ];
    }
}

/// <summary>
/// Yandex Search API, веб-поиск (ПЛАТНО, ≈915 ₽/1000 запросов): фрагменты страниц выдачи как источники.
/// Вызывается только при Guide:Yandex:AllowPaidRequests=true и UseWebSearch=true. URL — только из выдачи.
/// </summary>
public sealed class YandexWebSource(YandexSearchClient client) : ISourceProvider
{
    public string Name => "yandex-web";
    public bool IsPaid => true;

    public async Task<IReadOnlyList<SourceDocument>> FindAsync(ObjectRef obj, string language, CancellationToken ct)
    {
        IReadOnlyList<WebSearchHit> hits;
        try { hits = await client.WebSearchAsync($"{obj.Name} Великий Новгород история", 8, ct); }
        catch (YandexSearchException ex) { throw YandexErrors.Map(Name, ex); }
        catch (HttpRequestException ex) { throw ProviderException.Unavailable(Name, "Yandex Search API недоступен (сеть).", ex); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested) { throw ProviderException.Timeout(Name, "Yandex Search API не ответил вовремя.", ex); }
        return hits.Where(h => !string.IsNullOrWhiteSpace(h.Url))
            .Select(h => new SourceDocument(new Source
            {
                Url = h.Url, Title = h.Title, Publisher = Uri.TryCreate(h.Url, UriKind.Absolute, out var u) ? u.Host : null, RetrievedAt = DateTimeOffset.UtcNow,
            }, h.Passage)).ToList();
    }
}

/// <summary>Yandex Search API, поиск по изображению (ПЛАТНО). Фото уже очищено от EXIF и уменьшено.</summary>
public sealed class YandexVisualSearch(YandexSearchClient client) : IVisualSearchProvider
{
    public string Name => "yandex-image";
    public bool IsPaid => true;

    public async Task<IReadOnlyList<VisualHit>> SearchAsync(byte[] jpeg, CancellationToken ct)
    {
        try
        {
            var hits = await client.SearchByImageAsync(jpeg, ct);
            return hits.Select(h => new VisualHit(Name, h.PageTitle, h.PageUrl, h.Passage)).ToList();
        }
        catch (YandexSearchException ex) { throw YandexErrors.Map(Name, ex); }
        catch (HttpRequestException ex) { throw ProviderException.Unavailable(Name, "Yandex Search API недоступен (сеть).", ex); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested) { throw ProviderException.Timeout(Name, "Yandex Search API не ответил вовремя.", ex); }
    }
}

internal static class YandexErrors
{
    /// <summary>Тело ответа Яндекса не пробрасываем (в нём могут быть идентификаторы каталога).</summary>
    public static ProviderException Map(string provider, YandexSearchException ex) => ex.StatusCode switch
    {
        429 => ProviderException.RateLimited(provider, "Yandex Search API: превышена квота запросов.", ex),
        401 or 403 => ProviderException.NotConfigured(provider, "Yandex Search API отклонил ключ или каталог (проверьте Guide:Yandex)."),
        >= 500 => ProviderException.Unavailable(provider, $"Yandex Search API вернул {ex.StatusCode}.", ex),
        _ => ProviderException.BadResponse(provider, $"Yandex Search API вернул {ex.StatusCode}.", ex),
    };
}
