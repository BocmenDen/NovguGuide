using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NovguGuide.Guide.Contracts;

namespace NovguGuide.Guide.Providers.Real;

/// <summary>
/// PastVu (бесплатно): ретро-фотографии с привязкой к месту и году. Метод <c>photo.giveNearestPhotos</c>
/// (<c>geo</c>, <c>limit</c>). Ошибки приходят с HTTP 200 и полем <c>code</c> — проверяем. Снимок берётся,
/// только если подпись совпадает с названием объекта (рядом много чужих снимков). Лицензии у снимков разные
/// и в ответе API не передаются — в карточке указана атрибуция и ссылка на страницу снимка.
/// </summary>
public sealed class PastVuImages(HttpClient http, GuideOptions options) : IHistoricalImageProvider
{
    public string Name => "pastvu";

    public async Task<IReadOnlyList<ImageAsset>> FindAsync(ObjectRef obj, int? yearFrom, int? yearTo, int limit, CancellationToken ct)
    {
        if (obj.Location is null) return [];
        var p = new JsonObject
        {
            ["geo"] = new JsonArray(Math.Round(obj.Location.Latitude, 6), Math.Round(obj.Location.Longitude, 6)),
            ["limit"] = 30,
        };
        var url = $"{options.Images.PastVuUrl.TrimEnd('/')}?method=photo.giveNearestPhotos&params={HttpJson.Q(p.ToJsonString())}";
        var root = await HttpJson.GetAsync(http, Name, url, options.Images.TimeoutSeconds, ct);
        if (root["code"] is not null || root["error"] is not null)
            throw ProviderException.BadResponse(Name, $"PastVu вернул ошибку {root["code"]?.ToString() ?? "error"}.");

        var names = new[] { obj.Name }.Concat(obj.Aliases).ToList();
        var list = new List<ImageAsset>();
        foreach (var ph in root["result"]?["photos"]?.AsArray() ?? [])
        {
            var title = ph?["title"]?.GetValue<string>() ?? "";
            var file = ph?["file"]?.GetValue<string>();
            var cid = ph?["cid"]?.GetValue<long>();
            if (file is null || cid is null || !names.Any(n => TextNorm.Normalize(title).Contains(TextNorm.Normalize(n), StringComparison.Ordinal))) continue;
            // year/year2 — интервал датировки снимка; y — подпись (например «1900-1910»).
            int? y1 = ph!["year"]?.GetValue<int>(), y2 = ph["year2"]?.GetValue<int>() ?? y1;
            if (y1 is null && ph["y"]?.GetValue<string>() is { } ys && Regex.Match(ys, @"\d{4}") is { Success: true } m) y1 = y2 = int.Parse(m.Value);
            if (yearFrom is not null && (y2 ?? int.MaxValue) < yearFrom) continue;
            if (yearTo is not null && (y1 ?? int.MinValue) > yearTo) continue;
            list.Add(new ImageAsset
            {
                Status = ImageStatus.Available,
                Kind = ImageKind.Archival,
                Url = $"https://pastvu.com/_p/d/{file}",
                PageUrl = $"https://pastvu.com/p/{cid}",
                Caption = y1 is null ? title : $"{title} ({(y1 == y2 ? y1.ToString() : $"{y1}–{y2}")})",
                YearFrom = y1, YearTo = y2,
                Attribution = $"PastVu, снимок №{cid}",
                License = null,
                Warnings = ["Условия использования снимка — на его странице PastVu; при публикации укажите источник."],
                // Точка и направление съёмки — для «тогда/сейчас» в галерее карточки.
                ShotFrom = ph["geo"] is JsonArray g && g.Count == 2 ? new GeoPoint(g[0]!.GetValue<double>(), g[1]!.GetValue<double>()) : null,
                ShotDirection = ph["dir"]?.GetValue<string>() is { Length: > 0 and <= 2 } dir ? dir : null,
            });
            if (list.Count >= limit) break;
        }
        return list;
    }
}

/// <summary>
/// Wikimedia Commons (бесплатно): файлы рядом с объектом (geosearch) с подходящим названием; год — из
/// DateTimeOriginal, лицензия и автор — из extmetadata. Снимки до 1992 г. помечаются как архивные.
/// </summary>
public sealed class CommonsImages(HttpClient http, GuideOptions options) : IHistoricalImageProvider
{
    public string Name => "wikimedia-commons";
    const int ArchivalBefore = 1992;

    public async Task<IReadOnlyList<ImageAsset>> FindAsync(ObjectRef obj, int? yearFrom, int? yearTo, int limit, CancellationToken ct)
    {
        if (obj.Location is null) return [];
        var url = "https://commons.wikimedia.org/w/api.php?action=query&format=json&formatversion=2&generator=geosearch&ggsnamespace=6&ggsradius=300&ggslimit=50" +
                  $"&ggscoord={HttpJson.Num(Math.Round(obj.Location.Latitude, 5))}|{HttpJson.Num(Math.Round(obj.Location.Longitude, 5))}" +
                  "&prop=imageinfo&iiprop=url|extmetadata&iiurlwidth=1280&iiextmetadatafilter=DateTimeOriginal|LicenseShortName|Artist|ImageDescription|ObjectName";
        var root = await HttpJson.GetAsync(http, Name, url, options.Images.TimeoutSeconds, ct);
        var names = new[] { obj.Name }.Concat(obj.Aliases).Select(TextNorm.Normalize).Where(n => n.Length >= 4).ToList();
        var list = new List<ImageAsset>();
        foreach (var page in root["query"]?["pages"]?.AsArray() ?? [])
        {
            var info = page?["imageinfo"]?[0];
            if (info is null) continue;
            var meta = info["extmetadata"];
            string? M(string k) => meta?[k]?["value"]?.GetValue<string>() is { } v ? StripHtml(v) : null;
            var title = page!["title"]!.GetValue<string>().Replace("File:", "");
            var text = TextNorm.Normalize($"{title} {M("ObjectName")} {M("ImageDescription")}");
            if (!names.Any(n => text.Contains(n, StringComparison.Ordinal))) continue;
            int? year = M("DateTimeOriginal") is { } dt && Regex.Match(dt, @"\b(1[89]\d\d|20\d\d)\b") is { Success: true } ym ? int.Parse(ym.Value) : null;
            if (yearFrom is not null && (year is null || year < yearFrom)) continue;
            if (yearTo is not null && (year is null || year > yearTo)) continue;
            list.Add(new ImageAsset
            {
                Status = ImageStatus.Available,
                Kind = year is < ArchivalBefore ? ImageKind.Archival : ImageKind.Modern,
                Url = info["thumburl"]?.GetValue<string>() ?? info["url"]?.GetValue<string>(),
                PageUrl = info["descriptionurl"]?.GetValue<string>(),
                Caption = TextNorm.Truncate(M("ImageDescription") is { Length: > 0 } d ? d : Path.GetFileNameWithoutExtension(title), 200),
                YearFrom = year, YearTo = year,
                Attribution = M("Artist") is { Length: > 0 } a ? $"{TextNorm.Truncate(a, 120)} / Wikimedia Commons" : "Wikimedia Commons",
                License = M("LicenseShortName"),
            });
        }
        return list.OrderBy(i => i.YearFrom ?? int.MaxValue).Take(limit).ToList();
    }

    static string StripHtml(string s) => Regex.Replace(Regex.Replace(s, "<[^>]+>", " "), @"\s+", " ").Trim();
}

/// <summary>
/// OSRM, пешеходный профиль (бесплатный публичный инстанс FOSSGIS; для нагрузки — свой сервер).
/// Возвращает расстояния/время по участкам и геометрию GeoJSON. NoRoute → null.
/// </summary>
public sealed class OsrmRouting(HttpClient http, GuideOptions options) : IRoutingProvider
{
    public string Name => "osrm";

    public Task<WalkingRoute?> WalkAsync(IReadOnlyList<GeoPoint> points, CancellationToken ct) => RouteAsync(points, Transport.Walk, ct);

    (string Base, string Profile) Server(Transport mode) => mode switch
    {
        Transport.Bike => (options.Routing.OsrmBikeUrl, "bike"),
        Transport.Car => (options.Routing.OsrmCarUrl, "driving"),
        _ => (options.Routing.OsrmBaseUrl, "foot"),
    };

    static string Coords(IEnumerable<GeoPoint> points) => string.Join(";", points.Select(p => $"{HttpJson.Num(Math.Round(p.Longitude, 6))},{HttpJson.Num(Math.Round(p.Latitude, 6))}"));

    /// <summary>OSRM table: время (с) и расстояние (м) между всеми парами точек. Недостижимая пара — +∞.</summary>
    public async Task<Services.TravelMatrix?> TableAsync(IReadOnlyList<GeoPoint> points, Transport mode, CancellationToken ct)
    {
        if (points.Count < 2 || points.Count > 60) return null;
        var (baseUrl, profile) = Server(mode);
        var url = $"{baseUrl.TrimEnd('/')}/table/v1/{profile}/{Coords(points)}?annotations=duration,distance";
        var root = await HttpJson.GetAsync(http, Name, url, options.Routing.TimeoutSeconds, ct);
        if (root["code"]?.GetValue<string>() != "Ok") throw ProviderException.BadResponse(Name, $"OSRM table вернул код {root["code"]?.GetValue<string>() ?? "?"}.");
        int n = points.Count;
        var sec = new double[n, n];
        var met = new double[n, n];
        var durations = root["durations"]?.AsArray();
        var distances = root["distances"]?.AsArray();
        if (durations is null || durations.Count != n) throw ProviderException.BadResponse(Name, "OSRM table: неполный ответ.");
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            {
                sec[i, j] = durations[i]?[j]?.GetValue<double>() ?? double.PositiveInfinity;
                met[i, j] = distances?[i]?[j]?.GetValue<double>() ?? Geo.DistanceMeters(points[i], points[j]) * Geo.DetourFactor;
            }
        return new Services.TravelMatrix(sec, met, FromRoutingService: true);
    }

    public async Task<WalkingRoute?> RouteAsync(IReadOnlyList<GeoPoint> points, Transport mode, CancellationToken ct)
    {
        if (points.Count < 2 || points.Count > 25) return null;
        var (baseUrl, profile) = Server(mode);
        var url = $"{baseUrl.TrimEnd('/')}/route/v1/{profile}/{Coords(points)}?overview=full&geometries=geojson&steps=false";
        var root = await HttpJson.GetAsync(http, Name, url, options.Routing.TimeoutSeconds, ct);
        var code = root["code"]?.GetValue<string>();
        if (code is "NoRoute" or "NoSegment") return null;
        if (code != "Ok") throw ProviderException.BadResponse(Name, $"OSRM вернул код {code ?? "?"}.");
        var route = root["routes"]?[0];
        var legs = route?["legs"]?.AsArray().Select(l => new RouteLeg(l!["distance"]!.GetValue<double>(), l["duration"]!.GetValue<double>())).ToList();
        var line = route?["geometry"]?["coordinates"]?.AsArray().Select(c => new[] { c![0]!.GetValue<double>(), c[1]!.GetValue<double>() }).ToList();
        if (legs is null || line is null || legs.Count != points.Count - 1) throw ProviderException.BadResponse(Name, "OSRM: неполный ответ.");
        return new WalkingRoute(legs, new GeoJsonLineString { Coordinates = line });
    }
}
