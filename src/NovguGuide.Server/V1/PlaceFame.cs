using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovguGuide.Guide;
using NovguGuide.Guide.Contracts;

namespace NovguGuide.Server.V1;

/// <summary>
/// Известность мест для подбора и маршрута: число языковых статей Википедии (sitelinks Wikidata). Загружается пакетами
/// по 50 после загрузки каталога города, помнится в памяти и на диске (Catalog:CacheDir/place-fame.json), в
/// <see cref="Guide.Services.PlaceValue"/> подставляется через <see cref="Guide.Services.PlaceValue.SitelinksLookup"/>.
/// Не знаем — значимость по тегам каталога. В mock — без сети.
/// </summary>
public sealed class PlaceFame(HttpClient http, GuideOptions guide, ILogger<PlaceFame> log)
{
    readonly ConcurrentDictionary<string, string> labels = LoadLabels(guide);   // Qid -> label en
    readonly ConcurrentDictionary<string, string> titles = LoadMap(guide, "place-titles.json");   // Qid -> заголовок статьи ruwiki
    readonly ConcurrentDictionary<string, int> views = LoadViews(guide);   // Qid -> просмотров статьи в месяц (среднее за 12 мес.), -1 — статьи нет
    readonly ConcurrentDictionary<string, int> known = Load(guide);   // Qid → число статей

    static string? LabelsFile(GuideOptions g) => string.IsNullOrWhiteSpace(g.Catalog.CacheDir) ? null : Path.Combine(g.Catalog.CacheDir, "place-labels-en.json");

    static ConcurrentDictionary<string, string> LoadLabels(GuideOptions g)
    {
        try
        {
            if (LabelsFile(g) is { } f && File.Exists(f))
                return new(JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(f)) ?? []);
        }
        catch (Exception ex) when (ex is IOException or JsonException) { }
        return new();
    }

    static ConcurrentDictionary<string, string> LoadMap(GuideOptions g, string name)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(g.Catalog.CacheDir) && Path.Combine(g.Catalog.CacheDir, name) is var f && File.Exists(f))
                return new(JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(f)) ?? []);
        }
        catch (Exception ex) when (ex is IOException or JsonException) { }
        return new();
    }

    static ConcurrentDictionary<string, int> LoadViews(GuideOptions g)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(g.Catalog.CacheDir) && Path.Combine(g.Catalog.CacheDir, "place-views.json") is var f && File.Exists(f))
                return new(JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(f)) ?? []);
        }
        catch (Exception ex) when (ex is IOException or JsonException) { }
        return new();
    }

    /// <summary>Просмотров статьи Википедии в месяц (среднее за год) или null: не загружено, нет статьи.</summary>
    public int? Views(ObjectRef o) => Qid(o) is { } q && views.TryGetValue(q, out var v) && v >= 0 ? v : null;

    /// <summary>Английская подпись Wikidata по Q-ID или null.</summary>
    public string? Label(string qid) => labels.TryGetValue(qid, out var l) && l.Length > 0 ? l : null;

    static string? DiskFile(GuideOptions g) => string.IsNullOrWhiteSpace(g.Catalog.CacheDir) ? null : Path.Combine(g.Catalog.CacheDir, "place-fame.json");

    static ConcurrentDictionary<string, int> Load(GuideOptions g)
    {
        try
        {
            if (DiskFile(g) is { } f && File.Exists(f))
                return new(JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(f)) ?? []);
        }
        catch (Exception ex) when (ex is IOException or JsonException) { }
        return new();
    }

    public static string? Qid(ObjectRef o) => o.SourceRefs.FirstOrDefault(r => Regex.IsMatch(r, @"^wikidata:Q\d+$"))?["wikidata:".Length..];

    /// <summary>Число статей или null (не загружено, нет Wikidata).</summary>
    public int? Sitelinks(ObjectRef o) => o.Sitelinks ?? (Qid(o) is { } q && known.TryGetValue(q, out var n) ? n : null);

    /// <summary>Загрузить известность мест, которых ещё не знаем (после загрузки каталога города), в фоне.</summary>
    public async Task WarmAsync(IEnumerable<ObjectRef> places)
    {
        if (guide.Mode == GuideMode.Mock) return;
        var todo = places.Select(Qid).OfType<string>().Distinct().Where(q => !known.ContainsKey(q) || !labels.ContainsKey(q) || !titles.ContainsKey(q)).ToList();
        var all = places.Select(Qid).OfType<string>().Distinct().ToList();
        if (todo.Count == 0 && all.All(q => views.ContainsKey(q) || !titles.ContainsKey(q))) return;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            foreach (var batch in todo.Chunk(50))
            {
                var url = $"https://www.wikidata.org/w/api.php?action=wbgetentities&props=sitelinks|labels&languages=en&format=json&ids={string.Join('|', batch)}";
                using var resp = await http.GetAsync(url, cts.Token);
                if (!resp.IsSuccessStatusCode) { log.LogInformation("Известность мест: Wikidata ответила {Status}", (int)resp.StatusCode); break; }
                var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
                foreach (var q in batch)
                {
                    var links = root?["entities"]?[q]?["sitelinks"] as JsonObject;
                    labels[q] = root?["entities"]?[q]?["labels"]?["en"]?["value"]?.GetValue<string>() ?? "";
                    titles[q] = links?["ruwiki"]?["title"]?.GetValue<string>() ?? "";
                    // только Википедии на языках (ruwiki, enwiki…), без Commons, Викицитатника и служебных
                    known[q] = links?.Count(kv => Regex.IsMatch(kv.Key, "^[a-z_]+wiki$") && kv.Key is not ("commonswiki" or "specieswiki" or "metawiki" or "mediawikiwiki" or "wikidatawiki" or "sourceswiki" or "outreachwiki" or "incubatorwiki")) ?? 0;
                }
                await Task.Delay(500, cts.Token);   // Wikimedia просит не частить
            }
            // просмотры статей: по одному запросу на статью (REST API Википедии, без пакетов), медленно и в фоне
            var year = DateTime.UtcNow.AddMonths(-1);
            string from = year.AddMonths(-11).ToString("yyyyMM") + "0100", to = year.ToString("yyyyMM") + "0100";
            foreach (var q in all.Where(q => !views.ContainsKey(q)))
            {
                if (titles.GetValueOrDefault(q) is not { Length: > 0 } title) { if (titles.ContainsKey(q)) views[q] = -1; continue; }
                var url = $"https://wikimedia.org/api/rest_v1/metrics/pageviews/per-article/ru.wikipedia/all-access/user/{Uri.EscapeDataString(title.Replace(' ', '_'))}/monthly/{from}/{to}";
                using var resp = await http.GetAsync(url, cts.Token);
                if ((int)resp.StatusCode == 404) { views[q] = -1; continue; }
                if (!resp.IsSuccessStatusCode) { log.LogInformation("Просмотры статей: ответ {Status}", (int)resp.StatusCode); break; }
                var items = JsonNode.Parse(await resp.Content.ReadAsStringAsync(cts.Token))?["items"] as JsonArray;
                views[q] = items is { Count: > 0 } ? (int)Math.Round(items.Average(i => i?["views"]?.GetValue<double>() ?? 0)) : -1;
                await Task.Delay(150, cts.Token);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            log.LogInformation("Известность мест не загружена: {Error}", ex.GetType().Name);
        }
        Save();
    }

    void Save()
    {
        if (DiskFile(guide) is not { } f) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            File.WriteAllText(f + ".tmp", JsonSerializer.Serialize(known.ToDictionary()));
            File.Move(f + ".tmp", f, overwrite: true);
            if (!string.IsNullOrWhiteSpace(guide.Catalog.CacheDir))
            {
                File.WriteAllText(Path.Combine(guide.Catalog.CacheDir, "place-titles.json.tmp"), JsonSerializer.Serialize(titles.ToDictionary()));
                File.Move(Path.Combine(guide.Catalog.CacheDir, "place-titles.json.tmp"), Path.Combine(guide.Catalog.CacheDir, "place-titles.json"), overwrite: true);
                File.WriteAllText(Path.Combine(guide.Catalog.CacheDir, "place-views.json.tmp"), JsonSerializer.Serialize(views.ToDictionary()));
                File.Move(Path.Combine(guide.Catalog.CacheDir, "place-views.json.tmp"), Path.Combine(guide.Catalog.CacheDir, "place-views.json"), overwrite: true);
            }
            if (LabelsFile(guide) is { } lf)
            {
                File.WriteAllText(lf + ".tmp", JsonSerializer.Serialize(labels.ToDictionary()));
                File.Move(lf + ".tmp", lf, overwrite: true);
            }
        }
        catch (IOException) { }
    }
}
