using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovguGuide.Guide.Providers;
using NovguGuide.Guide.Providers.Real;
using NovguGuide.Guide.Services.Fast;

namespace NovguGuide.Guide.Services.Story;

/// <summary>
/// Этап источников (10-PIPELINE §2.2): Википедия + Tavily, запросы пишет LLM по названию, типу и интересам.
/// Кэш по ID объекта (не зависит от профиля, дополняется под новые интересы) и кэш страниц по URL (общий для всех объектов).
/// </summary>
public sealed class StorySources(HttpClient http, GuideOptions guide, StoryOptions options, StoryLlm llm)
{
    readonly TavilySource tavily = new(http, options.TavilyApiKey, Path.Combine(options.CacheDir, "tavily"));
    readonly WikipediaSource wikipedia = new(http, guide);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string SafeId(string id) => Regex.Replace(id, @"[^\w\-]+", "_");
    string ObjectDir(string id) => Path.Combine(options.CacheDir, "objects", SafeId(id));
    string PagePath(string url) => Path.Combine(options.CacheDir, "pages", Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(FragmentSelector.NormalizeUrl(url))))[..20].ToLowerInvariant() + ".json");

    public ObjectSourceCache? LoadCache(string id)
    {
        var path = Path.Combine(ObjectDir(id), "sources.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<ObjectSourceCache>(File.ReadAllText(path), Json) : null;
    }

    void SaveCache(ObjectSourceCache c)
    {
        Directory.CreateDirectory(ObjectDir(c.ObjectId));
        File.WriteAllText(Path.Combine(ObjectDir(c.ObjectId), "sources.json"), JsonSerializer.Serialize(c, Json));
    }

    public ObjectKnowledge? LoadKnowledge(string id)
    {
        var path = Path.Combine(ObjectDir(id), "knowledge.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<ObjectKnowledge>(File.ReadAllText(path), Json) : null;
    }

    public void SaveKnowledge(ObjectKnowledge k)
    {
        Directory.CreateDirectory(ObjectDir(k.ObjectId));
        File.WriteAllText(Path.Combine(ObjectDir(k.ObjectId), "knowledge.json"), JsonSerializer.Serialize(k, Json));
    }

    /// <summary>Сколько держать результат упавшего поиска (в том числе «нет источников»), мин: потом ищем заново.</summary>
    public static int TransientCacheMinutes { get; set; } = 10;

    /// <summary>
    /// Временные отметки, срок которых вышел, снимаются: интерес снова не покрыт. Кэш без единой страницы — «нет источников» —
    /// окончательным не считается: после того же срока ищем заново (старые кэши без отметок тоже).
    /// </summary>
    public static void ExpireTransient(ObjectSourceCache c, DateTimeOffset now)
    {
        foreach (var (key, until) in c.RetryAt.ToList())
            if (until <= now) { c.RetryAt.Remove(key); c.CoveredInterests.Remove(key); }
        if (c.Pages.Count == 0 && c.CoveredInterests.Count > 0 && c.UpdatedAt <= now.AddMinutes(-TransientCacheMinutes))
        {
            c.CoveredInterests.Clear();
            c.RetryAt.Clear();
        }
    }

    /// <summary>Отметить поиск под интересы: прошёл — окончательно; упал — временно, до now + TransientCacheMinutes.</summary>
    public static void MarkCovered(ObjectSourceCache c, IEnumerable<string> asked, bool failed, DateTimeOffset now)
    {
        foreach (var a in asked)
        {
            if (!c.CoveredInterests.Contains(a)) c.CoveredInterests.Add(a);
            if (failed) c.RetryAt[a] = now.AddMinutes(TransientCacheMinutes);
            else c.RetryAt.Remove(a);
        }
    }

    /// <summary>Отметки сбоя источников (их пишут SafeSearch, SafeWiki и extract) — по ним поиск считается упавшим.</summary>
    static bool IsSourceFailure(string w) => w.StartsWith("Tavily search:", StringComparison.Ordinal) || w.StartsWith("Tavily extract недоступен", StringComparison.Ordinal)
        || w.StartsWith("Википедия недоступна", StringComparison.Ordinal);

    /// <summary>Источники объекта под профиль: из кэша или с поиском недостающего (общий обзор и/или новые интересы).</summary>
    public async Task<ObjectSourceCache> EnsureAsync(StoryObject obj, StoryProfile p, Func<double> clock, StoryResult r, CancellationToken ct)
    {
        var cache = LoadCache(obj.Id) ?? new ObjectSourceCache { ObjectId = obj.Id };
        ExpireTransient(cache, DateTimeOffset.UtcNow);
        var warnedBefore = r.Warnings.Count;
        var needGeneral = !cache.CoveredInterests.Contains("");
        var newInterests = p.Interests.Where(i => !cache.CoveredInterests.Contains(i)).ToList();
        if (!needGeneral && newInterests.Count == 0) { r.SourcesFromCache = true; return cache; }

        var ours = FragmentSelector.OursPattern(obj.Name, obj.Aliases);
        // Википедия — сразу (только для холодного объекта), параллельно с вызовом LLM на запросы
        var wikiTask = needGeneral ? SafeWiki(obj, r, ct) : Task.FromResult<SourceDocument?>(null);
        var asked = (needGeneral ? new List<string> { "" } : []).Concat(newInterests).ToList();
        var queries = new List<string>();
        if (needGeneral) queries.Add($"{obj.Name} {obj.City} история");
        var t0 = clock();
        var llmQueries = await WriteQueries(obj, asked, cache.Queries.Concat(queries).ToList(), needGeneral ? 3 : Math.Min(3, 1 + newInterests.Count), clock, r, ct);
        r.Timings["queries"] = Math.Round(clock() - t0, 2);
        foreach (var q in llmQueries)
            if (!queries.Concat(cache.Queries).Any(x => FastText.Jaccard(x, q) >= 0.6)) queries.Add(q);
        r.Queries.AddRange(queries);

        await SearchAndRead(queries, ours, cache, r, clock, ct);
        // малоизвестное место: по обычным запросам ничего — шире (название + улица, прежние названия, название + город), один раз
        if (needGeneral && cache.Pages.Count == 0 && await wikiTask is null && !r.Warnings.Skip(warnedBefore).Any(IsSourceFailure))
        {
            var broad = BroadQueries(obj).Where(q => !queries.Concat(cache.Queries).Any(x => FastText.Jaccard(x, q) >= 0.8)).ToList();
            if (broad.Count > 0)
            {
                queries.AddRange(broad);
                r.Queries.AddRange(broad);
                await SearchAndRead(broad, ours, cache, r, clock, ct);
            }
        }
        if (await wikiTask is { } wiki && cache.Pages.All(x => !x.IsWikipedia))
        {
            var windows = FragmentSelector.Windows(wiki.Text);
            if (windows.Count > 0)
                cache.Pages.Insert(0, new CachedPage { Url = wiki.Source.Url, Title = wiki.Source.Title + " — Википедия", Query = "wikipedia", SearchScore = 0.8, IsWikipedia = true, FetchedAt = DateTimeOffset.UtcNow, Windows = windows });
        }
        // запросы запоминаем только после удачного поиска — иначе повтор отсеял бы их как «уже искали»
        var failed = r.Warnings.Skip(warnedBefore).Any(IsSourceFailure);
        if (!failed) cache.Queries.AddRange(queries);
        MarkCovered(cache, asked, failed, DateTimeOffset.UtcNow);
        cache.UpdatedAt = DateTimeOffset.UtcNow;
        SaveCache(cache);
        return cache;
    }

    /// <summary>Поиск по запросам и чтение найденных страниц в кэш источников объекта (страницы — из общего кэша по URL или одним extract).</summary>
    async Task SearchAndRead(List<string> queries, System.Text.RegularExpressions.Regex ours, ObjectSourceCache cache, StoryResult r, Func<double> clock, CancellationToken ct)
    {
        var searches = await Task.WhenAll(queries.Select(q => SafeSearch(q, r, ct)));
        r.Timings["search"] = Math.Round(clock(), 2);
        var hits = searches.SelectMany(s => s).ToList();
        var known = cache.Pages.Select(x => FragmentSelector.NormalizeUrl(x.Url)).ToHashSet();
        var top = FastCardService.PickForExtract(hits.Where(h => !known.Contains(FragmentSelector.NormalizeUrl(h.Url))).ToList(), queries, ours, options.ExtractPages);

        // страницы: из кэша по URL, недостающие — одним extract
        var pages = new List<(Fast.FastPage Page, string Raw)>();
        var missing = new List<TavilyHit>();
        foreach (var t in top)
        {
            if (File.Exists(PagePath(t.Url))) pages.Add((new Fast.FastPage(t.Url, t.Title, t.Query, t.Score, []), File.ReadAllText(PagePath(t.Url))));
            else missing.Add(t);
        }
        if (missing.Count > 0)
        {
            try
            {
                var ex = await tavily.ExtractAsync(missing.Select(m => m.Url).ToList(), ct, timeoutSeconds: 15);
                if (!ex.Cached) r.TavilyCredits += (missing.Count + 4) / 5;
                foreach (var m in missing)
                {
                    var raw = ex.Value.FirstOrDefault(x => FragmentSelector.NormalizeUrl(x.Url) == FragmentSelector.NormalizeUrl(m.Url))?.RawContent ?? "";
                    if (raw.Length == 0) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(PagePath(m.Url))!);
                    File.WriteAllText(PagePath(m.Url), raw);
                    pages.Add((new Fast.FastPage(m.Url, m.Title, m.Query, m.Score, []), raw));
                }
            }
            catch (ProviderException ex) { r.Warnings.Add($"Tavily extract недоступен ({ex.Code})."); }
        }
        r.Timings["extract"] = Math.Round(clock(), 2);

        foreach (var (page, raw) in pages)
        {
            var windows = FragmentSelector.Windows(raw);
            var aboutUs = ours.IsMatch(page.Title.ToLowerInvariant());
            var keep = windows.Where(w => aboutUs || ours.IsMatch(w.ToLowerInvariant())).Take(30).ToList();
            if (keep.Count == 0) continue;
            cache.Pages.Add(new CachedPage { Url = page.Url, Title = page.Title, Query = page.Query, SearchScore = page.SearchScore, FetchedAt = DateTimeOffset.UtcNow, Windows = keep });
        }
    }

    /// <summary>
    /// Широкие запросы для места, о котором обычный поиск ничего не дал: название + улица + город, прежние и другие названия + город,
    /// название + город. Только по данным объекта (без привязки к конкретным местам); не больше трёх.
    /// </summary>
    public static List<string> BroadQueries(StoryObject obj)
    {
        var city = obj.City;
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(obj.Hint)) list.Add($"{obj.Name} {obj.Hint} {city}");
        foreach (var a in obj.Aliases.Where(a => a.Split(' ').Length >= 1 && !string.Equals(a, obj.Name, StringComparison.OrdinalIgnoreCase)).Take(2))
            list.Add($"{a} {city}");
        list.Add($"{obj.Name} {city}");
        return list.Select(q => System.Text.RegularExpressions.Regex.Replace(q, @"\s+", " ").Trim()).Where(q => q.Split(' ').Length >= 2).Distinct().Take(3).ToList();
    }

    async Task<SourceDocument?> SafeWiki(StoryObject obj, StoryResult r, CancellationToken ct)
    {
        try { return (await wikipedia.FindAsync(obj.ToRef(), "ru", ct)).FirstOrDefault(); }
        catch (ProviderException ex) { r.Warnings.Add($"Википедия недоступна ({ex.Code})."); return null; }
    }

    async Task<List<TavilyHit>> SafeSearch(string q, StoryResult r, CancellationToken ct)
    {
        try
        {
            var res = await tavily.SearchAsync(q, 6, ct, timeoutSeconds: 12);
            if (!res.Cached) r.TavilyCredits++;
            return res.Value;
        }
        catch (ProviderException ex) { r.Warnings.Add($"Tavily search: {ex.Code}."); return []; }
    }

    async Task<List<string>> WriteQueries(StoryObject obj, List<string> interests, List<string> done, int count, Func<double> clock, StoryResult r, CancellationToken ct)
    {
        try
        {
            var call = await llm.JsonAsync(options.FastModel, options.QueryReasoning, StoryPrompts.QuerySystem, StoryPrompts.QueryUser(obj, interests, done, count),
                StoryPrompts.QuerySchema(), "queries", 400, 0.2, clock, ct);
            r.LlmCalls += call.Attempts;
            var arr = (JsonNode.Parse(CardJson.StripFence(call.Text)) as JsonObject)?["queries"] as JsonArray ?? [];
            return arr.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? Regex.Replace(Regex.Replace(s, @"[""«»“”]", " "), @"\s+", " ").Trim() : "")
                .Where(q => q.Split(' ').Length is >= 2 and <= 12).Take(count).ToList();
        }
        catch (Exception ex) when (ex is ProviderException or JsonException)
        {
            r.Warnings.Add("Модель не составила запросы в поиск — взяты стандартные.");
            return interests.Where(i => i != "").Select(i => $"{obj.Name} {obj.City} {StoryPrompts.InterestText.GetValueOrDefault(i, i).Split(':')[0]}").ToList();
        }
    }

    static readonly Dictionary<string, string> LexiconOf = new()
    {
        ["icons"] = "icons", ["frescoes"] = "icons", ["religion"] = "icons",
        ["architecture"] = "architecture", ["architecture_details"] = "architecture", ["curiosities"] = "architecture",
        ["creation"] = "history", ["war"] = "history", ["restoration"] = "history", ["city"] = "history", ["daily_life"] = "history", ["crafts"] = "history",
        ["people"] = "people", ["legends"] = "legends", ["museum"] = "history",
    };

    /// <summary>Фрагменты под профиль из кэша источников объекта (отбор кодом, нумерация [n] с 1).</summary>
    public static List<StoryFragment> SelectFragments(StoryObject obj, ObjectSourceCache cache, StoryProfile p, StoryOptions options)
    {
        var ours = FragmentSelector.OursPattern(obj.Name, obj.Aliases);
        var interests = p.Interests.Select(i => LexiconOf.GetValueOrDefault(i)).Where(i => i is not null).Select(i => i!).Distinct().ToList();
        var scale = p.Depth switch { "short" => 0.7, "detailed" => 1.4, _ => 1.0 };
        var pages = cache.Pages.Select(x =>
        {
            var w = x.IsWikipedia
                ? [x.Windows[0], .. x.Windows.Skip(1).OrderByDescending(c => FragmentSelector.InterestScore(c, interests.Count > 0 ? interests : ["history", "architecture"])).Take((int)Math.Round(6 * scale))]
                : x.Windows.Where(c => ours.IsMatch(c.ToLowerInvariant()) || FragmentSelector.InterestScore(c, interests) > 0.3).ToList();
            return new Fast.FastPage(x.Url, x.Title, x.Query, x.SearchScore, w, x.IsWikipedia, x.IsWikipedia ? x.Windows : null);
        }).Where(x => x.Chunks.Count > 0).ToList();
        var (picked, _) = FragmentSelector.Select(pages, ours, interests, p.Legends != "none", (int)Math.Round(options.MaxFragments * Math.Min(scale, 1.2)),
            (int)Math.Round(options.FragmentChars * scale), cover: ["history", "architecture", "icons"]);
        return picked.Select(f => new StoryFragment(f.N, f.Url, f.Title, f.Text)).ToList();
    }
}
