using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;
using NovguGuide.Guide.Contracts;
using NovguGuide.Guide.Llm;

namespace NovguGuide.Guide.Providers.Real;

/// <summary>
/// Каталог по OpenStreetMap (бесплатно, без ключа): «рядом» — Overpass API, поиск по названию — Nominatim,
/// объект по ID (<c>osm:node/1</c>, <c>osm:way/2</c>, <c>osm:relation/3</c>) — Overpass. Данных о популярности
/// в OSM нет. Соблюдайте правила публичных инстансов (User-Agent, ≤1 запроса/с к Nominatim) или поднимите свой.
/// Данные © участники OpenStreetMap, ODbL.
/// </summary>
public sealed partial class OsmCatalog(HttpClient http, GuideOptions options, IMemoryCache cache) : IObjectCatalog
{
    public string Name => "osm";
    public bool HasPopularity => false;
    static readonly SemaphoreSlim NominatimGate = new(1, 1);
    static DateTime _lastNominatim = DateTime.MinValue;

    public async Task<IReadOnlyList<CatalogItem>> NearbyAsync(GeoPoint center, int radiusMeters, int limit, CancellationToken ct)
    {
        // Город целиком (≈ 330 объектов в 25 км) загружается один раз и дальше отвечает из памяти за миллисекунды:
        // иначе каждый маршрут ждёт Overpass 30–500 с. Запрос вне города или сбой загрузки — по-старому, запросом вокруг точки.
        if (options.Catalog.CityRadiusMeters > 0
            // Центр внутри города и круг не больше каталога: края круга за городом теряются — за 25 км это пригороды без значимых мест,
            // а запрос по точке стоит 30–500 с (сценарий F: вариант на машине от Юрьева).
            && Geo.DistanceMeters(City, center) <= options.Catalog.CityRadiusMeters / 2
            && radiusMeters <= options.Catalog.CityRadiusMeters
            && await CityAsync(ct) is { } city)
            return Filter(OpenAirFallback(city), center, radiusMeters, limit);

        string around = $"around:{radiusMeters},{HttpJson.Num(center.Latitude)},{HttpJson.Num(center.Longitude)}";
        // Большой радиус (велосипед, машина) — только значимые объекты: под охраной, с Википедией, достопримечательности.
        var query = radiusMeters <= 3000
            ? $$"""
            [out:json][timeout:{{options.Catalog.TimeoutSeconds}}];
            (
              nwr({{around}})["name"]["historic"]["memorial"!="plaque"];
              nwr({{around}})["name"]["tourism"~"^(attraction|museum|artwork|viewpoint|gallery)$"];
              nwr({{around}})["name"]["place"="square"];
              way({{around}})["name"]["man_made"="bridge"];
              nwr({{around}})["name"]["amenity"="place_of_worship"];
              nwr({{around}})["name"]["heritage"];
            );
            out center tags 400;
            """
            : $$"""
            [out:json][timeout:{{options.Catalog.TimeoutSeconds}}];
            (
              nwr({{around}})["name"]["heritage"];
              nwr({{around}})["name"]["wikidata"]["historic"];
              nwr({{around}})["name"]["wikidata"]["amenity"="place_of_worship"];
              nwr({{around}})["name"]["tourism"~"^(attraction|museum|viewpoint)$"];
              nwr({{around}})["name"]["place"="square"];
            );
            out center tags 600;
            """;
        var key = $"osm-near:{Math.Round(center.Latitude, 4)}:{Math.Round(center.Longitude, 4)}:{radiusMeters}";
        if (!cache.TryGetValue(key, out List<CatalogItem>? items) || items is null)
        {
            items = await OverpassAsync(query, ct);
            var complexes = await ComplexesAsync(around, ct);
            if (complexes is not null)
            {
                items = items.Select(i => i.Object.Location is { } p && complexes.FirstOrDefault(c => c.Contains(p)) is { } c ? i with { Complex = c.Name } : i).ToList();
                cache.Set(key, items, TimeSpan.FromHours(1));
                var known = cache.GetOrCreate(KnownComplexesKey, _ => new List<ComplexArea>())!;
                lock (known) known.AddRange(complexes.Where(c => known.All(k => k.Id != c.Id)));
            }
            // Контуры не загрузились — без кеша в памяти: следующий запрос попробует снова.
            else RequestDiagnostics.Note("Контуры комплексов (кремль, монастыри) недоступны — объекты комплексов идут отдельными остановками.");
        }
        return Filter(OpenAirFallback(items), center, radiusMeters, limit);
    }

    static List<CatalogItem> Filter(IEnumerable<CatalogItem> items, GeoPoint center, int radiusMeters, int limit) => items
        .Where(i => i.Object.Location is not null)
        .Select(i => (i, d: Geo.DistanceMeters(center, i.Object.Location!)))
        .Where(x => x.d <= radiusMeters)
        .OrderBy(x => x.d).Take(limit).Select(x => x.i).ToList();

    GeoPoint City => new(options.Routing.CenterLatitude, options.Routing.CenterLongitude);
    const string CityKey = "osm-city";
    static readonly SemaphoreSlim CityGate = new(1, 1);

    /// <summary>
    /// Каталог города: подробный запрос (как для прогулки) и контуры комплексов в радиусе CityRadiusMeters.
    /// Один на процесс, в памяти на сутки, на диске — через CacheDir. Сбой — null (следующий запрос попробует снова).
    /// </summary>
    public async Task<List<CatalogItem>?> CityAsync(CancellationToken ct)
    {
        if (cache.TryGetValue(CityKey, out List<CatalogItem>? hit) && hit is not null) return hit;
        await CityGate.WaitAsync(ct);
        try
        {
            if (cache.TryGetValue(CityKey, out hit) && hit is not null) return hit;
            int t = options.Catalog.CityTimeoutSeconds;
            string around = $"around:{options.Catalog.CityRadiusMeters},{HttpJson.Num(City.Latitude)},{HttpJson.Num(City.Longitude)}";
            var query = $$"""
                [out:json][timeout:{{t}}];
                (
                  nwr({{around}})["name"]["historic"]["memorial"!="plaque"];
                  nwr({{around}})["name"]["tourism"~"^(attraction|museum|artwork|viewpoint|gallery)$"];
                  nwr({{around}})["name"]["place"="square"];
                  way({{around}})["name"]["man_made"="bridge"];
                  nwr({{around}})["name"]["amenity"="place_of_worship"];
                  nwr({{around}})["name"]["heritage"];
                );
                out center tags 3000;
                """;
            List<CatalogItem> items;
            try { items = await OverpassAsync(query, ct, t); }
            catch (ProviderException ex) { RequestDiagnostics.Note("Каталог города не загрузился, ищем вокруг точки: " + ex.Message); return null; }
            var complexes = await ComplexesAsync(around, ct, t);
            if (complexes is null)
            {
                RequestDiagnostics.Note("Контуры комплексов города не загрузились — каталог города не кешируется.");
                return null;
            }
            items = items.Select(i => i.Object.Location is { } p && complexes.FirstOrDefault(c => c.Contains(p)) is { } c ? i with { Complex = c.Name } : i).ToList();
            var known = cache.GetOrCreate(KnownComplexesKey, _ => new List<ComplexArea>())!;
            lock (known) known.AddRange(complexes.Where(c => known.All(k => k.Id != c.Id)));
            cache.Set(KnownComplexesKey + ":city", true, TimeSpan.FromHours(24));
            cache.Set(CityKey, items, TimeSpan.FromHours(24));
            return items;
        }
        finally { CityGate.Release(); }
    }

    public async Task<CatalogItem?> FindAsync(string id, CancellationToken ct)
    {
        if (cache.TryGetValue("osm:" + id, out CatalogItem? hit) && hit is not null) return hit;
        var m = System.Text.RegularExpressions.Regex.Match(id, @"^osm:(node|way|relation)/(\d{1,15})$");
        if (!m.Success) return null;
        var items = await OverpassAsync($"[out:json][timeout:{options.Catalog.TimeoutSeconds}];{m.Groups[1].Value}({m.Groups[2].Value});out center tags;", ct);
        return items.FirstOrDefault();
    }

    public async Task<IReadOnlyList<CatalogItem>> SearchAsync(string query, GeoPoint? near, string? city, int limit, CancellationToken ct)
    {
        var q = string.IsNullOrWhiteSpace(city) ? query : $"{query}, {city}";
        var url = $"{options.Catalog.NominatimUrl.TrimEnd('/')}/search?format=jsonv2&addressdetails=0&extratags=1&namedetails=1&accept-language=ru&limit={Math.Clamp(limit, 1, 40)}&q={HttpJson.Q(q)}";
        if (near is not null)
        {
            double d = 0.25;
            url += $"&viewbox={HttpJson.Num(near.Longitude - d)},{HttpJson.Num(near.Latitude + d)},{HttpJson.Num(near.Longitude + d)},{HttpJson.Num(near.Latitude - d)}";
        }

        JsonNode root;
        await NominatimGate.WaitAsync(ct);
        try
        {
            var wait = _lastNominatim.AddSeconds(1.1) - DateTime.UtcNow; // политика Nominatim: не чаще 1 запроса/с
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
            root = await HttpJson.GetAsync(http, "nominatim", url, options.Catalog.TimeoutSeconds, ct);
        }
        finally { _lastNominatim = DateTime.UtcNow; NominatimGate.Release(); }

        var result = new List<CatalogItem>();
        foreach (var r in root.AsArray())
        {
            var type = r?["osm_type"]?.GetValue<string>();
            var osmId = r?["osm_id"]?.GetValue<long>();
            if (type is null || osmId is null) continue;
            var tags = new Dictionary<string, string>();
            foreach (var src in new[] { r!["extratags"], r["namedetails"] })
                if (src is JsonObject o)
                    foreach (var kv in o) if (kv.Value is JsonValue v && v.TryGetValue<string>(out var s)) tags.TryAdd(kv.Key, s);
            tags.TryAdd("name", r["name"]?.GetValue<string>() ?? "");
            var cls = r["category"]?.GetValue<string>();
            var typ = r["type"]?.GetValue<string>();
            if (cls is not null && typ is not null) tags.TryAdd(cls, typ);
            var loc = new GeoPoint(double.Parse(r["lat"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture),
                                   double.Parse(r["lon"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
            if (ToItem(type, osmId.Value, tags, loc) is { } item) result.Add(Remember(item));
        }
        return result;
    }

    /// <summary>Территория-комплекс: название и контур (внешние кольца).</summary>
    sealed record ComplexArea(string Id, string Name, List<List<(double Lat, double Lon)>> Rings)
    {
        public bool Contains(GeoPoint p) => Rings.Any(r => Inside(r, p.Latitude, p.Longitude));

        static bool Inside(List<(double Lat, double Lon)> ring, double lat, double lon)
        {
            bool inside = false;
            for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
                if ((ring[i].Lat > lat) != (ring[j].Lat > lat) &&
                    lon < (ring[j].Lon - ring[i].Lon) * (lat - ring[i].Lat) / (ring[j].Lat - ring[i].Lat) + ring[i].Lon)
                    inside = !inside;
            return inside;
        }
    }

    /// <summary>
    /// Комплексы рядом: кремли, крепости, монастыри, музеи под открытым небом — контуры из OSM (<c>out geom</c>).
    /// Объекты внутри одного контура маршрут ведёт одной остановкой с подпунктами.
    /// </summary>
    async Task<List<ComplexArea>?> ComplexesAsync(string around, CancellationToken ct, int? timeout = null)
    {
        int t = timeout ?? options.Catalog.TimeoutSeconds;
        // Два запроса: обязательный (кремли, крепости, монастыри — лёгкий) и необязательный (музеи под открытым небом —
        // тяжелее, при сбое пропускается). Перегруженный Overpass лёгкий запрос выдерживает чаще.
        var core = $$"""
            [out:json][timeout:{{t}}];
            (
              way({{around}})["name"]["historic"~"^(citadel|castle|fort|kremlin|monastery|manor)$"];
              relation({{around}})["name"]["historic"~"^(citadel|castle|fort|kremlin|monastery|manor)$"];
              way({{around}})["name"]["amenity"="monastery"];
              relation({{around}})["name"]["amenity"="monastery"];
            );
            out geom 100;
            """;
        var museums = $$"""
            [out:json][timeout:{{t}}];
            (
              way({{around}})["name"]["tourism"="museum"][!"building"];
              relation({{around}})["name"]["tourism"="museum"][!"building"];
            );
            out geom 50;
            """;
        JsonNode root;
        try { root = await SendOverpassAsync(core, ct, timeout); }
        catch (ProviderException) { return null; } // без комплексов маршрут всё равно строится
        var list = Parse(root);
        try { list.AddRange(Parse(await SendOverpassAsync(museums, ct, timeout)).Where(m => list.All(c => c.Id != m.Id))); }
        catch (ProviderException) { RequestDiagnostics.Note("Контуры музеев под открытым небом недоступны — их объекты идут отдельными остановками."); }
        return list;

        static List<ComplexArea> Parse(JsonNode root)
        {
            var list = new List<ComplexArea>();
            foreach (var e in root["elements"]?.AsArray() ?? [])
            {
                var name = e!["tags"]?["name:ru"]?.GetValue<string>() ?? e["tags"]?["name"]?.GetValue<string>();
                if (name is null) continue;
                var rings = new List<List<(double, double)>>();
                if (e["geometry"] is JsonArray g && g.Count >= 4)
                    rings.Add(g.Select(p => (p!["lat"]!.GetValue<double>(), p["lon"]!.GetValue<double>())).ToList());
                foreach (var m in e["members"]?.AsArray() ?? [])
                    if (m?["role"]?.GetValue<string>() is "outer" or "" && m["geometry"] is JsonArray mg && mg.Count >= 4)
                        rings.Add(mg.Select(p => (p!["lat"]!.GetValue<double>(), p["lon"]!.GetValue<double>())).ToList());
                if (rings.Count > 0) list.Add(new ComplexArea($"osm:{e["type"]!.GetValue<string>()}/{e["id"]!.GetValue<long>()}", name, rings));
            }
            return list;
        }
    }

    /// <summary>Контуры комплексов, уже загруженные для поиска рядом (запасной способ понять, где старт).</summary>
    const string KnownComplexesKey = "osm-complexes-known";

    /// <summary>
    /// Территории (way/relation с названием), внутри которых стоит точка: Overpass is_in плюс уже загруженные контуры
    /// комплексов. Если is_in недоступен, хватает контуров — старт в кремле не станет остановкой «Кремль».
    /// </summary>
    public async Task<IReadOnlySet<string>> ContainingAsync(GeoPoint point, CancellationToken ct)
    {
        var key = $"osm-in:{Math.Round(point.Latitude, 4)}:{Math.Round(point.Longitude, 4)}";
        if (cache.TryGetValue(key, out HashSet<string>? hit) && hit is not null) return hit;
        HashSet<string> known;
        var areas = cache.GetOrCreate(KnownComplexesKey, _ => new List<ComplexArea>())!;
        lock (areas) known = areas.Where(c => c.Contains(point)).Select(c => c.Id).ToHashSet();
        if (cache.TryGetValue(KnownComplexesKey + ":city", out bool cityLoaded) && cityLoaded) return known;
        var query = $"[out:json][timeout:{options.Catalog.TimeoutSeconds}];is_in({HttpJson.Num(point.Latitude)},{HttpJson.Num(point.Longitude)})->.a;(way(pivot.a)[\"name\"];relation(pivot.a)[\"name\"];);out ids tags;";
        JsonNode root;
        try { root = await SendOverpassAsync(query, ct); }
        catch (ProviderException) when (known.Count > 0) { return known; }
        var ids = new HashSet<string>(known);
        foreach (var e in root["elements"]?.AsArray() ?? [])
        {
            var tags = e!["tags"] as JsonObject;
            // Город, район, улица — не «комплекс»: берём только объекты наследия и достопримечательности.
            if (tags is null || new[] { "admin_level", "boundary", "place", "highway", "landuse", "natural", "water", "waterway" }.Any(tags.ContainsKey)) continue;
            ids.Add($"osm:{e["type"]!.GetValue<string>()}/{e["id"]!.GetValue<long>()}");
        }
        cache.Set(key, ids, TimeSpan.FromHours(6));
        return ids;
    }

    /// <summary>Запрос к Overpass с повтором на зеркалах: публичные инстансы часто отвечают 502/504 под нагрузкой.</summary>
    private async Task<JsonNode> SendOverpassAsync(string query, CancellationToken ct, int? timeout = null)
    {
        string? file = null;
        if (!string.IsNullOrWhiteSpace(options.Catalog.CacheDir))
        {
            Directory.CreateDirectory(options.Catalog.CacheDir);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(query)))[..16];
            file = Path.Combine(options.Catalog.CacheDir, $"overpass-{hash}.json");
            if (File.Exists(file)) return JsonNode.Parse(await File.ReadAllTextAsync(file, ct))!;
        }
        var root = await SendOverpassUncachedAsync(query, ct, timeout);
        if (file is not null && root["remark"] is null) await File.WriteAllTextAsync(file, root.ToJsonString(), ct);
        return root;
    }

    private async Task<JsonNode> SendOverpassUncachedAsync(string query, CancellationToken ct, int? timeout = null)
    {
        var urls = new[] { options.Catalog.OverpassUrl }.Concat(options.Catalog.OverpassMirrors).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct().ToList();
        ProviderException? last = null;
        // Два круга по серверам: «at capacity» обычно проходит за секунды.
        foreach (var url in urls.Concat(urls.Take(1)))
        {
            if (last is not null && url == urls[0]) await Task.Delay(TimeSpan.FromSeconds(options.Catalog.OverpassRetryDelaySeconds), ct);
            try
            {
                return await HttpJson.SendAsync(http, "overpass", () => new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new FormUrlEncodedContent([new("data", query)]),
                }, (timeout ?? options.Catalog.TimeoutSeconds) + 5, ct);
            }
            catch (ProviderException ex) when (ex.Code is "provider_unavailable" or "provider_timeout" or "provider_rate_limited") { last = ex; }
        }
        throw last ?? ProviderException.Unavailable("overpass", "Overpass недоступен.");
    }

    private async Task<List<CatalogItem>> OverpassAsync(string query, CancellationToken ct, int? timeout = null)
    {
        var root = await SendOverpassAsync(query, ct, timeout);
        if (root["remark"]?.GetValue<string>() is { } remark && remark.Contains("runtime error", StringComparison.OrdinalIgnoreCase))
            throw ProviderException.Unavailable("overpass", "Overpass не выполнил запрос (перегрузка или таймаут).");
        var list = new List<CatalogItem>();
        foreach (var e in root["elements"]?.AsArray() ?? [])
        {
            var type = e!["type"]!.GetValue<string>();
            var id = e["id"]!.GetValue<long>();
            var tags = (e["tags"] as JsonObject)?.ToDictionary(kv => kv.Key, kv => kv.Value?.GetValue<string>() ?? "") ?? [];
            var lat = e["lat"] ?? e["center"]?["lat"];
            var lon = e["lon"] ?? e["center"]?["lon"];
            GeoPoint? loc = lat is null || lon is null ? null : new GeoPoint(lat.GetValue<double>(), lon.GetValue<double>());
            if (ToItem(type, id, tags, loc) is { } item)
            {
                if (type != "node" && Tag(tags, "tourism") == "museum" && Tag(tags, "building") is null) AreaMuseums[item.Object.Id] = 0;
                list.Add(Remember(item));
            }
        }
        // Один объект часто размечен дважды (здание + точка): оставляем запись с большим числом тегов (первую).
        return list.DistinctBy(i => (TextNorm.Normalize(i.Object.Name), i.Object.Location is null ? "" : $"{Math.Round(i.Object.Location.Latitude, 3)}:{Math.Round(i.Object.Location.Longitude, 3)}")).ToList();
    }

    /// <summary>Музеи-территории (tourism=museum без building, не точка): Витославлицы и т. п.</summary>
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> AreaMuseums = new();
    public const double OpenAirRadiusMeters = 600; // Витославлицы ≈ 33 га: мельница на краю — в 450–500 м от центра

    /// <summary>
    /// Запасной вариант, когда контур музея под открытым небом не загрузился (тяжёлый запрос Overpass часто падает):
    /// объекты в 600 м от центра музея-территории — подпункты этого музея, а не отдельные остановки.
    /// </summary>
    internal static List<CatalogItem> OpenAirFallback(List<CatalogItem> items)
    {
        var museums = items.Where(i => AreaMuseums.ContainsKey(i.Object.Id) && i.Object.Location is not null).ToList();
        if (museums.Count == 0) return items;
        return items.Select(i =>
        {
            if (i.Complex is not null || i.Object.Location is null) return i;
            var m = museums.FirstOrDefault(m => (m.Complex is null || m.Complex == m.Object.Name) && Geo.DistanceMeters(m.Object.Location!, i.Object.Location) <= OpenAirRadiusMeters);
            return m is null ? i : i with { Complex = m.Complex ?? m.Object.Name };
        }).ToList();
    }

    private CatalogItem Remember(CatalogItem item)
    {
        cache.Set("osm:" + item.Object.Id, item, TimeSpan.FromHours(6));
        return item;
    }

    /// <summary>Мелкие объекты, к которым не строят экскурсию: таблички, придорожные кресты, межевые камни, могилы.</summary>
    static bool IsMinor(Dictionary<string, string> t) =>
        Tag(t, "memorial") is "plaque" or "stolperstein" or "blue_plaque"
        || Tag(t, "historic") is "wayside_cross" or "wayside_shrine" or "boundary_stone" or "milestone" or "tomb" or "grave" or "memorial_plaque"
        // Населённый пункт или граница (у узла города бывает heritage=1 — это не точка маршрута).
        || Tag(t, "place") is not null && Tag(t, "historic") is null or "yes" && Tag(t, "tourism") is null // «Коромыслово» — урочище, смотреть нечего
        || Tag(t, "boundary") is not null || Tag(t, "admin_level") is not null
        // Посвящение человеку без Википедии («Кочетову В. А.») — мемориальная доска или надгробие, не остановка.
        || Tag(t, "historic") == "memorial" && Tag(t, "wikidata") is null && Tag(t, "wikipedia") is null
           && System.Text.RegularExpressions.Regex.IsMatch(Tag(t, "name") ?? "", @"[А-ЯЁ]\.\s?[А-ЯЁ]\.\s*$")
        // Безымянный по сути мемориал («Погибшим в…», «Жертвам…», братская могила) без охраны и Википедии — место памяти,
        // а не остановка экскурсии (сценарий G: три таких у Колмова).
        || Tag(t, "historic") == "memorial" && Tag(t, "wikidata") is null && Tag(t, "wikipedia") is null && Tag(t, "heritage") is null
           && System.Text.RegularExpressions.Regex.IsMatch(Tag(t, "name") ?? "", @"^(Погибш|Павш|Жертв|Воин|Братск|Участник|Ликвидатор)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
        // Современный молитвенный дом неправославной общины без охраны — не памятник (у Деревяницы).
        || Tag(t, "amenity") == "place_of_worship" && Tag(t, "heritage") is null && Tag(t, "wikidata") is null && Tag(t, "historic") is null
           && Tag(t, "denomination") is "baptist" or "protestant" or "evangelical" or "pentecostal" or "adventist" or "jehovahs_witness" or "evangelical_christians_baptists" or "new_apostolic";

    /// <summary>Значимость 0..1 по тегам OSM: охрана (heritage=2 — федеральная), Википедия, достопримечательность.</summary>
    public static double Significance(Dictionary<string, string> t)
    {
        double s = 0.2;
        if (Tag(t, "wikipedia") is not null) s += 0.3;
        if (Tag(t, "wikidata") is not null) s += 0.25; // у загородных памятников (Нередица, Липна) часто нет heritage/wikipedia в OSM
        s += Tag(t, "heritage") switch { "1" or "2" => 0.3, "3" or "4" => 0.15, null => 0, _ => 0.1 };
        if (Tag(t, "tourism") is "attraction" or "museum") s += 0.1;
        if (Tag(t, "historic") is "monastery" or "castle" or "citywalls" or "fort" or "church") s += 0.05;
        if (Tag(t, "tourism") == "artwork" && Tag(t, "wikidata") is null) s -= 0.1;
        return Math.Clamp(Math.Round(s, 2), 0.05, 1);
    }

    static CatalogItem? ToItem(string type, long id, Dictionary<string, string> tags, GeoPoint? loc)
    {
        var name = Tag(tags, "name:ru") ?? Tag(tags, "name");
        if (string.IsNullOrWhiteSpace(name) || IsMinor(tags)) return null;
        var aliases = new[] { "name", "name:en", "alt_name", "old_name", "official_name", "short_name" }
            .Select(k => Tag(tags, k)).OfType<string>()
            .SelectMany(v => v.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Where(a => a != name).Distinct().ToList();
        var refs = new List<string> { $"https://www.openstreetmap.org/{type}/{id}" };
        if (Tag(tags, "wikidata") is { } wd) refs.Add("wikidata:" + wd);
        if (Tag(tags, "wikipedia") is { } wp) refs.Add("wikipedia:" + wp);
        var street = Tag(tags, "addr:street");
        NovguGuide.Guide.Services.PlaceNames.Register($"osm:{type}/{id}", name, Tag(tags, "name:en"), Tag(tags, "wikidata"));
        return new CatalogItem(new ObjectRef
        {
            Id = $"osm:{type}/{id}",
            Name = name,
            Aliases = aliases,
            Categories = Categories(tags),
            Location = loc,
            Address = street is null ? null : $"{street}{(Tag(tags, "addr:housenumber") is { } h ? ", " + h : "")}",
            SourceRefs = refs,
            OpeningHours = Tag(tags, "opening_hours"),
            OpeningHoursChecked = Tag(tags, "check_date:opening_hours") ?? Tag(tags, "check_date"),
            Website = Tag(tags, "website") ?? Tag(tags, "contact:website") ?? Tag(tags, "url"),
            Thumbnail = CommonsImage(tags),
            KindHint = KindHint(tags),
            Heritage = int.TryParse(Tag(tags, "heritage"), out var her) ? her : null,
            Built = Tag(tags, "start_date"),
        }, Significance: Significance(tags), StepFree: Tag(tags, "wheelchair") switch { "yes" or "limited" or "designated" => true, "no" => false, _ => null });
    }

    /// <summary>fortress — кремль, крепость, замок; monastery — монастырь; building — башня, звонница, ворота (даже с часовней или музеем внутри).</summary>
    public static string? KindHint(Dictionary<string, string> t)
    {
        if (Tag(t, "historic") is "citadel" or "castle" or "fort" or "kremlin" || Tag(t, "castle_type") is "fortress" or "kremlin" or "defensive") return "fortress";
        if (Tag(t, "amenity") == "monastery" || Tag(t, "historic") == "monastery" || Tag(t, "building") == "monastery") return "monastery";
        if (Tag(t, "man_made") == "tower" || Tag(t, "tower:type") is not null || Tag(t, "building") is "tower" or "bell_tower" or "gatehouse"
            || Tag(t, "historic") is "tower" or "city_gate" || Tag(t, "barrier") == "city_gate") return "building";
        return null;
    }

    /// <summary>Фото из тегов OSM: wikimedia_commons=File:… или image на Commons → миниатюра 480 px; чужие сайты не берём.</summary>
    public static string? CommonsImage(Dictionary<string, string> t)
    {
        string? file = null;
        if (Tag(t, "wikimedia_commons") is { } wc && wc.StartsWith("File:", StringComparison.OrdinalIgnoreCase)) file = wc[5..];
        else if (Tag(t, "image") is { } img)
        {
            var m = System.Text.RegularExpressions.Regex.Match(img, @"^(?:File:|https?://commons\.wikimedia\.org/wiki/File:)(.+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success) file = Uri.UnescapeDataString(m.Groups[1].Value);
        }
        return file is null ? null : CommonsThumb(file);
    }

    public static string CommonsThumb(string file, int width = 480) =>
        $"https://commons.wikimedia.org/wiki/Special:FilePath/{Uri.EscapeDataString(file.Trim().Replace(' ', '_'))}?width={width}";

    [System.Text.RegularExpressions.GeneratedRegex(@"набережн|embankment", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex Embankment();

    static string? Tag(Dictionary<string, string> t, string k) => t.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;

    public static List<ObjectCategory> Categories(Dictionary<string, string> t)
    {
        var c = new List<ObjectCategory>();
        string? historic = Tag(t, "historic"), tourism = Tag(t, "tourism"), building = Tag(t, "building");
        if (Tag(t, "amenity") == "place_of_worship" || building is "church" or "cathedral" or "chapel" or "monastery" || historic is "church" or "monastery")
            c.Add(ObjectCategory.Temple);
        if (historic is "monument" or "memorial" or "statue" || tourism == "artwork") c.Add(ObjectCategory.Monument);
        if (tourism is "museum" or "gallery") c.Add(ObjectCategory.Museum);
        if (historic is "archaeological_site") c.Add(ObjectCategory.Archaeology);
        if (historic is "building" or "castle" or "fort" or "manor" or "city_gate" or "citywalls" or "tower" || Tag(t, "heritage") is not null)
            c.Add(ObjectCategory.HistoricBuilding);
        if (building is not null && building != "yes" || Tag(t, "architect") is not null) c.Add(ObjectCategory.Architecture);
        if (Tag(t, "leisure") is "park" || Tag(t, "place") is "square") c.Add(ObjectCategory.PublicSpace);
        // смотровые, мосты и набережные — места с видом (для интереса «виды и фото»)
        if (tourism == "viewpoint" || Tag(t, "man_made") == "bridge" || Tag(t, "highway") is not null && Tag(t, "name") is { } street && Embankment().IsMatch(street))
            c.Add(ObjectCategory.Viewpoint);
        if (c.Count == 0) c.Add(ObjectCategory.Other);
        return c.Distinct().ToList();
    }
}
