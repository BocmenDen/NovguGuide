using System.Text.Json;
using System.Text.Json.Serialization;
using NovguGuide.Core.Models;

namespace NovguGuide.Core.Services;

/// <summary>Снимок из архива PastVu (https://pastvu.com) — фото с координатами и годом съёмки.</summary>
public sealed class HistoricalPhoto
{
    [JsonPropertyName("cid")] public long Cid { get; set; }
    [JsonPropertyName("file")] public string File { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("year")] public int? Year { get; set; }
    [JsonPropertyName("year2")] public int? Year2 { get; set; }
    [JsonPropertyName("geo")] public double[]? Geo { get; set; }

    [JsonIgnore] public double? DistanceKm { get; set; }
    [JsonIgnore] public string ImageUrl => "https://pastvu.com/_p/d/" + File;
    [JsonIgnore] public string PageUrl => "https://pastvu.com/p/" + Cid;
    [JsonIgnore] public string YearText => Year2 is { } y2 && y2 != Year ? $"{Year}–{y2}" : $"{Year}";
}

/// <summary>
/// Архив исторических фото PastVu: открытый API без ключа (неофициальный, без гарантий —
/// запрашиваем бережно). Права на снимки у авторов: показываем с сайта PastVu со ссылкой, не копируем.
/// </summary>
public sealed class PastVuService(HttpClient http)
{
    private const string UserAgent = "NovguGuideDemo/0.1 (https://www.novsu.ru; educational prototype)";

    public async Task<List<HistoricalPhoto>> GetNearestAsync(GeoPoint point, int limit = 40, CancellationToken ct = default)
    {
        var p = JsonSerializer.Serialize(new { geo = new[] { point.Latitude, point.Longitude }, limit });
        var url = "https://pastvu.com/api2?method=photo.giveNearestPhotos&params=" + Uri.EscapeDataString(p);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd(UserAgent);
        using var resp = await http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var photos = doc.RootElement.GetProperty("result").GetProperty("photos").Deserialize<List<HistoricalPhoto>>() ?? [];
        foreach (var ph in photos)
            if (ph.Geo is [var lat, var lon]) ph.DistanceKm = point.DistanceKm(new GeoPoint(lat, lon));
        return photos;
    }

    /// <summary>
    /// Отбор кандидатов для модели: сначала снимки, в названии которых есть объект,
    /// затем — разнообразие по десятилетиям (одно лучшее фото на десятилетие).
    /// </summary>
    public static List<HistoricalPhoto> SelectCandidates(IReadOnlyList<HistoricalPhoto> photos, Landmark? landmark, int max = 12)
    {
        double Score(HistoricalPhoto p)
        {
            var t = p.Title.ToLowerInvariant();
            double s = landmark is not null && landmark.Aliases.Any(a => t.Contains(a.Split(' ')[0])) ? 2 : 0;
            return s - (p.DistanceKm ?? 0.5); // ближе — лучше
        }

        var ranked = photos.Where(p => p.Year is not null && !string.IsNullOrEmpty(p.File))
                           .OrderByDescending(Score).ToList();
        var result = ranked.GroupBy(p => p.Year!.Value / 10).Select(g => g.First()).ToList(); // по десятилетиям
        result.AddRange(ranked.Except(result).Take(Math.Max(0, max - result.Count)));
        return result.Take(max).OrderBy(p => p.Year).ToList();
    }
}
