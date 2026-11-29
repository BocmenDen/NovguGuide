using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovguGuide.Guide;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Providers;

namespace NovguGuide.Server.V1;

/// <summary>
/// «Рядом» для ленты карты (A6): места в радиусе без мелочи, сначала значимые (Википедия/Wikidata, охрана, вид), с фото.
/// Только каталог и бесплатные открытые источники, без модели.
/// </summary>
public static class NearbyPlaces
{
    public const int DefaultRadius = 1000, MinRadius = 100, MaxRadius = 5000;

    static double Sig(CatalogItem c) => c.Significance ?? c.Popularity ?? 0.5;

    /// <summary>Бонус вида: ради чего идут (кремль, монастырь, храм, музей) выше скульптуры и сквера.</summary>
    static double KindBonus(string kind) => kind switch
    {
        "fortress" or "monastery" => 0.2, "temple" or "museum" => 0.15, "building" or "archaeology" => 0.1, "viewpoint" => 0.05, "monument" => 0, _ => -0.1,
    };

    /// <summary>
    /// Мелочь: скульптура, памятный знак или «просто место» без значимости (нет Википедии, Wikidata, охраны). Таблички, кресты и
    /// безымянное каталог отсеивает раньше.
    /// </summary>
    public static bool IsMinor(CatalogItem c)
    {
        var kind = V1Map.Kind(c.Object);
        return kind is "monument" or "place" && Sig(c) < 0.3;
    }

    /// <summary>Чем выше, тем раньше в ленте: значимость + вид − удалённость (вся ширина радиуса стоит 0,4).</summary>
    public static double Score(CatalogItem c, double meters, int radius) =>
        Sig(c) + KindBonus(V1Map.Kind(c.Object)) - 0.4 * meters / Math.Max(1, radius);

    /// <summary>Места в прямоугольнике карты (без мелочи): сначала значимые, при равенстве — ближе к центру области.</summary>
    public static List<CatalogItem> RankBox(IEnumerable<CatalogItem> items, double south, double west, double north, double east, int limit)
    {
        var center = new GeoPoint((south + north) / 2, (west + east) / 2);
        int half = (int)Math.Max(1, Geo.DistanceMeters(new GeoPoint(south, west), new GeoPoint(north, east)) / 2);
        return items
            .Where(c => c.Object.Location is { } l && l.Latitude >= south && l.Latitude <= north && l.Longitude >= west && l.Longitude <= east && !IsMinor(c))
            .Select(c => (c, d: Geo.DistanceMeters(center, c.Object.Location!)))
            .DistinctBy(x => x.c.Object.Id)
            .OrderByDescending(x => Score(x.c, x.d, half)).ThenBy(x => x.d).ThenBy(x => x.c.Object.Id, StringComparer.Ordinal)
            .Take(limit).Select(x => x.c).ToList();
    }

    public static List<CatalogItem> Rank(IEnumerable<CatalogItem> items, GeoPoint at, int radius, int limit) => items
        .Where(c => c.Object.Location is not null && !IsMinor(c))
        .Select(c => (c, d: Geo.DistanceMeters(at, c.Object.Location!)))
        .Where(x => x.d <= radius)
        .DistinctBy(x => x.c.Object.Id)
        .OrderByDescending(x => Score(x.c, x.d, radius)).ThenBy(x => x.d).ThenBy(x => x.c.Object.Id, StringComparer.Ordinal)
        .Take(limit).Select(x => x.c).ToList();
}

/// <summary>
/// Фото мест для ленты: P18 из Wikidata (pageimages на wikidata.org — пакетом до 50), иначе главное фото статьи Википедии.
/// Ответы помнятся в памяти и на диске (Catalog:CacheDir/place-photos.json), загрузка идёт в фоне: запрос ждёт не дольше
/// нескольких секунд, остальное догрузится к следующему. В mock — без сети.
/// </summary>
public sealed class PlacePhotos(HttpClient http, GuideOptions guide, ILogger<PlacePhotos> log)
{
    readonly ConcurrentDictionary<string, string> known = LoadDisk(guide);   // id → url ("" — фото нет)
    readonly ConcurrentDictionary<string, Task> inflight = new();
    static readonly SemaphoreSlim Gate = new(2, 2);
    static readonly SemaphoreSlim SaveGate = new(1, 1);

    static string? DiskFile(GuideOptions g) => string.IsNullOrWhiteSpace(g.Catalog.CacheDir) ? null : Path.Combine(g.Catalog.CacheDir, "place-photos.json");

    static ConcurrentDictionary<string, string> LoadDisk(GuideOptions g)
    {
        try
        {
            if (DiskFile(g) is { } f && File.Exists(f))
                return new(JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(f)) ?? []);
        }
        catch (Exception ex) when (ex is IOException or JsonException) { }
        return new();
    }

    public string? Known(string id) => known.TryGetValue(id, out var u) && u.Length > 0 ? u : null;

    /// <summary>Подставить фото тем, у кого его нет; ждать сеть не дольше <paramref name="waitSeconds"/>.</summary>
    public async Task FillAsync(IReadOnlyList<ObjectRef> places, double waitSeconds, CancellationToken ct)
    {
        foreach (var p in places) if (p.Thumbnail is null && Known(p.Id) is { } u) p.Thumbnail = u;
        if (guide.Mode == GuideMode.Mock) return;
        var todo = places.Where(p => p.Thumbnail is null && !known.ContainsKey(p.Id) && Refs(p) is { } r && (r.Qid ?? r.Title) is not null).ToList();
        if (todo.Count > 0)
        {
            var load = LoadAsync(todo);
            try { await load.WaitAsync(TimeSpan.FromSeconds(waitSeconds), ct); }
            catch (TimeoutException) { }
        }
        foreach (var p in places) if (p.Thumbnail is null && Known(p.Id) is { } u) p.Thumbnail = u;
    }

    /// <summary>
    /// Фото точкам ответа (подбор, маршрут, «Куда дальше»): из памяти (каталог города прогрет заранее), иначе — найти место
    /// в каталоге и догрузить; всё вместе — не дольше <paramref name="waitSeconds"/>, не успело — без фото, догрузится в фоне.
    /// </summary>
    public async Task FillPlacesAsync(IEnumerable<PlaceV1> places, IObjectCatalog catalog, double waitSeconds, CancellationToken ct)
    {
        var list = places.Where(p => p.Photo is null && p.Id.Length > 0).ToList();
        foreach (var p in list) if (Known(p.Id) is { } u) p.Photo = u;
        var miss = list.Where(p => p.Photo is null && !known.ContainsKey(p.Id)).DistinctBy(p => p.Id).ToList();
        if (miss.Count == 0 || guide.Mode == GuideMode.Mock) return;
        var started = DateTime.UtcNow;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(waitSeconds));
        var refs = new List<ObjectRef>();
        try
        {
            var found = await Task.WhenAll(miss.Select(async p =>
            {
                try { return await catalog.FindAsync(p.Id, cts.Token); }
                catch (Exception ex) when (ex is ProviderException or HttpRequestException or OperationCanceledException) { return null; }
            }));
            refs = found.OfType<CatalogItem>().Select(c => c.Object.Plain()).ToList();
            var left = waitSeconds - (DateTime.UtcNow - started).TotalSeconds;
            if (refs.Count > 0 && left > 0.2) await FillAsync(refs, left, cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        var byId = refs.Where(r => r.Thumbnail is not null).GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First().Thumbnail!);
        foreach (var p in list.Where(p => p.Photo is null))
            p.Photo = byId.GetValueOrDefault(p.Id) ?? Known(p.Id);
    }

    /// <summary>Прогрев: фото всех мест каталога (после загрузки каталога города), в фоне.</summary>
    public Task WarmAsync(IEnumerable<ObjectRef> places) =>
        guide.Mode == GuideMode.Mock ? Task.CompletedTask : LoadAsync(places.Where(p => p.Thumbnail is null && !known.ContainsKey(p.Id)).ToList());

    static (string? Qid, string? Title)? Refs(ObjectRef o)
    {
        var qid = o.SourceRefs.FirstOrDefault(r => Regex.IsMatch(r, @"^wikidata:Q\d+$"))?["wikidata:".Length..];
        var title = o.SourceRefs.FirstOrDefault(r => r.StartsWith("wikipedia:ru:"))?["wikipedia:ru:".Length..];
        return (qid, title);
    }

    Task LoadAsync(List<ObjectRef> places)
    {
        var fresh = places.Where(p => !inflight.ContainsKey(p.Id)).ToList();
        if (fresh.Count == 0) return Task.WhenAll(places.Select(p => inflight.TryGetValue(p.Id, out var t) ? t : Task.CompletedTask));
        var task = Task.Run(() => LoadNowAsync(fresh));
        foreach (var p in fresh) inflight[p.Id] = task;
        _ = task.ContinueWith(_ => { foreach (var p in fresh) inflight.TryRemove(p.Id, out var _t); }, TaskScheduler.Default);
        return task;
    }

    async Task LoadNowAsync(List<ObjectRef> places)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = cts.Token;
        try
        {
            foreach (var batch in places.Chunk(50))
            {
                var refs = batch.Select(p => (P: p, R: Refs(p)!.Value)).ToList();
                // 1) Wikidata P18 — pageimages на wikidata.org
                var byQid = refs.Where(x => x.R.Qid is not null).GroupBy(x => x.R.Qid!).ToDictionary(g => g.Key, g => g.Select(x => x.P.Id).ToList());
                var found = new Dictionary<string, string>();
                if (byQid.Count > 0)
                {
                    var root = await GetAsync($"https://www.wikidata.org/w/api.php?action=query&prop=pageimages&piprop=thumbnail&pithumbsize=480&pilimit=50&format=json&formatversion=2&titles={string.Join('|', byQid.Keys)}", ct);
                    foreach (var page in root?["query"]?["pages"] as JsonArray ?? [])
                        if (page?["title"]?.GetValue<string>() is { } q && page["thumbnail"]?["source"]?.GetValue<string>() is { } src && byQid.TryGetValue(q, out var ids))
                            foreach (var id in ids) found[id] = src;
                }
                // 2) главное фото статьи Википедии — у кого P18 нет
                var byTitle = refs.Where(x => !found.ContainsKey(x.P.Id) && x.R.Title is not null).GroupBy(x => x.R.Title!).ToDictionary(g => g.Key, g => g.Select(x => x.P.Id).ToList());
                if (byTitle.Count > 0)
                {
                    var root = await GetAsync($"https://ru.wikipedia.org/w/api.php?action=query&prop=pageimages&piprop=thumbnail&pithumbsize=480&pilimit=50&redirects=1&format=json&formatversion=2&titles={Uri.EscapeDataString(string.Join('|', byTitle.Keys))}", ct);
                    var renamed = new Dictionary<string, string>();
                    foreach (var n in (root?["query"]?["normalized"] as JsonArray ?? []).Concat(root?["query"]?["redirects"] as JsonArray ?? []))
                        if (n?["from"]?.GetValue<string>() is { } from && n["to"]?.GetValue<string>() is { } to) renamed[from] = to;
                    foreach (var (title, ids) in byTitle)
                    {
                        var name = title;
                        for (var i = 0; i < 3 && renamed.TryGetValue(name, out var next); i++) name = next;
                        var page = (root?["query"]?["pages"] as JsonArray ?? []).FirstOrDefault(p => p?["title"]?.GetValue<string>() == name);
                        if (page?["thumbnail"]?["source"]?.GetValue<string>() is { } src) foreach (var id in ids) found[id] = src;
                    }
                }
                foreach (var (p, _) in refs) known[p.Id] = found.GetValueOrDefault(p.Id, "");
            }
            await SaveAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or InvalidOperationException)
        {
            // фото — дополнение; не загрузилось — попробуем со следующим запросом
            log.LogInformation("Фото мест не загружены: {Error}", ex.GetType().Name);
        }
    }

    async Task<JsonNode?> GetAsync(string url, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            using var resp = await http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;
            return JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
        }
        finally { Gate.Release(); }
    }

    async Task SaveAsync()
    {
        if (DiskFile(guide) is not { } f) return;
        await SaveGate.WaitAsync();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(f)!);
            var tmp = f + ".tmp";
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(known.ToDictionary()));
            File.Move(tmp, f, overwrite: true);
        }
        catch (IOException) { }
        finally { SaveGate.Release(); }
    }
}
