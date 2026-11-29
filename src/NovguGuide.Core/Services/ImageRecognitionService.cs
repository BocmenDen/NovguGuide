using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using NovguGuide.Core.Models;

namespace NovguGuide.Core.Services;

/// <summary>Одна найденная страница, на которой есть похожая картинка.</summary>
public sealed class ImageHit
{
    [JsonPropertyName("pageTitle")] public string? PageTitle { get; set; }
    [JsonPropertyName("pageUrl")] public string? PageUrl { get; set; }
    [JsonPropertyName("passage")] public string? Passage { get; set; }
    [JsonPropertyName("host")] public string? Host { get; set; }
    [JsonPropertyName("url")] public string? Url { get; set; }
}

public sealed record Candidate(Landmark Landmark, double Score, double? DistanceKm);

public sealed class RecognitionResult
{
    public List<ImageHit> Hits { get; init; } = [];
    public List<Candidate> Candidates { get; init; } = [];

    /// <summary>Лучший кандидат из справочника или null — тогда решает LLM по заголовкам.</summary>
    public Candidate? Best => Candidates.FirstOrDefault();

    /// <summary>Краткая сводка для промпта LLM.</summary>
    public string ToPromptText(int maxHits = 12)
    {
        var lines = new List<string>();
        if (Best is not null)
            lines.Add($"Предварительное распознавание: «{Best.Landmark.Name}» (оценка {Best.Score:F1}" +
                      (Best.DistanceKm is { } d ? $", {d:F2} км от пользователя)" : ")"));
        lines.Add("Заголовки страниц с похожими фотографиями:");
        foreach (var h in Hits.Take(maxHits))
            lines.Add($"- {h.PageTitle} ({h.Host}) {Trim(h.Passage, 160)}");
        return string.Join('\n', lines);
    }

    private static string Trim(string? s, int n) => s is null ? "" : s.Length <= n ? s : s[..n] + "…";
}

/// <summary>
/// Распознавание объекта по фото через Yandex Search API: поиск по изображению.
/// Сам сервис не говорит «это Софийский собор» — он возвращает страницы с похожими картинками.
/// Название выводим из их заголовков и текстов, GPS используем как фильтр.
/// </summary>
public sealed class ImageRecognitionService(HttpClient http, GuideOptions options)
{
    private const string Endpoint = "https://searchapi.api.cloud.yandex.net/v2/image/search_by_image";

    /// <summary>Объекты дальше этого расстояния от пользователя отбрасываются (если GPS есть).</summary>
    public double MaxDistanceKm { get; set; } = 3.0;

    /// <summary>
    /// Папка для кэша ответов поиска по картинке (по SHA-256 фото). Поиск платный (~0,9 ₽ за запрос),
    /// поэтому при повторных прогонах того же фото (тесты, отладка экрана) в Яндекс не ходим. null — без кэша.
    /// </summary>
    public string? CacheDirectory { get; set; }

    /// <summary>Сообщения о работе кэша (для журнала).</summary>
    public event Action<string>? Log;

    public async Task<RecognitionResult> RecognizeAsync(byte[] imageBytes, GeoPoint? location, CancellationToken ct = default)
    {
        var hits = await SearchByImageCachedAsync(imageBytes, ct);
        return new RecognitionResult { Hits = hits, Candidates = Rank(hits, location) };
    }

    /// <summary>Распознавание без запроса к Яндексу: объект уже известен (тесты LLM и экрана).</summary>
    public static RecognitionResult FromKnownName(string name, GeoPoint? location)
    {
        var lm = Landmarks.All.FirstOrDefault(l =>
                     l.Name.Contains(name, StringComparison.OrdinalIgnoreCase) ||
                     l.Aliases.Any(a => name.Contains(a, StringComparison.OrdinalIgnoreCase)))
                 ?? new Landmark(name, location ?? new GeoPoint(58.5215, 31.2757), [name.ToLowerInvariant()]);
        return new RecognitionResult
        {
            Hits = [new ImageHit { PageTitle = lm.Name, Host = "задано вручную" }],
            Candidates = [new Candidate(lm, 99, location?.DistanceKm(lm.Location))],
        };
    }

    private async Task<List<ImageHit>> SearchByImageCachedAsync(byte[] imageBytes, CancellationToken ct)
    {
        if (CacheDirectory is null) return await SearchByImageAsync(imageBytes, ct);

        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(imageBytes))[..16];
        var path = Path.Combine(CacheDirectory, $"search_by_image_{hash}.json");
        if (File.Exists(path))
        {
            Log?.Invoke("Распознавание взято из кэша (без запроса к Яндексу).");
            return JsonSerializer.Deserialize<List<ImageHit>>(await File.ReadAllTextAsync(path, ct)) ?? [];
        }

        var hits = await SearchByImageAsync(imageBytes, ct);
        Directory.CreateDirectory(CacheDirectory);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(hits), ct);
        return hits;
    }

    public async Task<List<ImageHit>> SearchByImageAsync(byte[] imageBytes, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Api-Key", options.YandexApiKey);
        req.Content = JsonContent.Create(new
        {
            folderId = options.YandexFolderId,
            data = Convert.ToBase64String(imageBytes),
        });

        using var resp = await http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"search_by_image: {(int)resp.StatusCode} {body}");

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("images", out var images)) return [];
        return images.Deserialize<List<ImageHit>>() ?? [];
    }

    /// <summary>
    /// Ранжирование: совпадение псевдонима в заголовке = 2 балла, в тексте = 1, умножаем на вес объекта.
    /// Чем выше страница в выдаче, тем больше её вклад.
    /// </summary>
    public List<Candidate> Rank(IReadOnlyList<ImageHit> hits, GeoPoint? location)
    {
        var result = new List<Candidate>();
        foreach (var lm in Landmarks.All)
        {
            double score = 0;
            for (int i = 0; i < hits.Count; i++)
            {
                var title = (hits[i].PageTitle ?? "").ToLowerInvariant();
                var passage = (hits[i].Passage ?? "").ToLowerInvariant();
                double rankFactor = 1.0 / (1 + i * 0.1);
                if (lm.Aliases.Any(title.Contains)) score += 2 * rankFactor;
                else if (lm.Aliases.Any(passage.Contains)) score += 1 * rankFactor;
            }
            score *= lm.Weight;
            if (score <= 0) continue;

            double? dist = location is null ? null : location.DistanceKm(lm.Location);
            if (dist > MaxDistanceKm) continue; // далёкий вариант — отсеиваем
            result.Add(new Candidate(lm, score, dist));
        }
        return result.OrderByDescending(c => c.Score).ToList();
    }
}
